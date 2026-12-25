using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.AssetPipeline.Text;
using LocalExile.Client.AssetPipeline.Vfx;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

[CollectionDefinition("Console.Error", DisableParallelization = true)]
public sealed class ConsoleWriterCollection { }

[Collection("Console.Error")]
public sealed class Lece160AssetPipelineTests
{
    #region Dat64 Silent Data-Loss Fixes, $lookup, ArrayOps & Multi-Stat StatDescriptions

    [Fact]
    public void Dat64TablePatcher_SupportsAllScalarWidthsArrayWidthsAndIsIntervalDeepClone()
    {
        // Build a synthetic table exercising every formerly-missing type:
        // +0: Id (string, 8B)
        // +8: ValI8 (i8, 1B), +9: ValU8 (u8, 1B), +10: ValI64 (i64, 8B), +18: ValU64 (u64, 8B), +26: ValF64 (f64, 8B)
        // +34: RangeI32 (i32 IsInterval = 8B), +42: RangeF32 (f32 IsInterval = 8B), +50: RangeStr (string IsInterval = 16B)
        // +66: BoolArr (bool[], 16B), +82: I16Arr (i16[], 16B), +98: U16Arr (u16[], 16B), +114: U32Arr (u32[], 16B)
        // +130: ForeignArr (foreignrow[], 16B) => total stride = 146B
        var schema = new Dat64TableSchema("SyntheticWide", 3,
        [
            new() { Index = 0, Name = "Id", Type = Dat64ColumnType.String, Offset = 0, Size = 8, ElementSize = 8, IsUnique = true },
            new() { Index = 1, Name = "ValI8", Type = Dat64ColumnType.I8, Offset = 8, Size = 1, ElementSize = 1 },
            new() { Index = 2, Name = "ValU8", Type = Dat64ColumnType.U8, Offset = 9, Size = 1, ElementSize = 1 },
            new() { Index = 3, Name = "ValI64", Type = Dat64ColumnType.I64, Offset = 10, Size = 8, ElementSize = 8 },
            new() { Index = 4, Name = "ValU64", Type = Dat64ColumnType.U64, Offset = 18, Size = 8, ElementSize = 8 },
            new() { Index = 5, Name = "ValF64", Type = Dat64ColumnType.F64, Offset = 26, Size = 8, ElementSize = 8 },
            new() { Index = 6, Name = "RangeI32", Type = Dat64ColumnType.I32, IsInterval = true, Offset = 34, Size = 8, ElementSize = 4 },
            new() { Index = 7, Name = "RangeF32", Type = Dat64ColumnType.F32, IsInterval = true, Offset = 42, Size = 8, ElementSize = 4 },
            new() { Index = 8, Name = "RangeStr", Type = Dat64ColumnType.String, IsInterval = true, Offset = 50, Size = 16, ElementSize = 8 },
            new() { Index = 9, Name = "BoolArr", Type = Dat64ColumnType.Bool, IsArray = true, Offset = 66, Size = 16, ElementSize = 1 },
            new() { Index = 10, Name = "I16Arr", Type = Dat64ColumnType.I16, IsArray = true, Offset = 82, Size = 16, ElementSize = 2 },
            new() { Index = 11, Name = "U16Arr", Type = Dat64ColumnType.U16, IsArray = true, Offset = 98, Size = 16, ElementSize = 2 },
            new() { Index = 12, Name = "U32Arr", Type = Dat64ColumnType.U32, IsArray = true, Offset = 114, Size = 16, ElementSize = 4 },
            new() { Index = 13, Name = "ForeignArr", Type = Dat64ColumnType.ForeignRow, IsArray = true, Offset = 130, Size = 16, ElementSize = 16 },
        ]);

        Assert.Equal(146, schema.RowStride);

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var baseTable = new Dat64Table(0, schema.RowStride, [], emptyVar);
        var patcher = new Dat64TablePatcher(baseTable);

        byte[] r0 = patcher.CreateBlankRow(schema);
        patcher.SetString(r0, 0, "RowZero");
        Dat64TablePatcher.WriteSByte(r0, 8, -42);
        Dat64TablePatcher.WriteByte(r0, 9, 250);
        Dat64TablePatcher.WriteInt64(r0, 10, -9_000_000_000_000L);
        Dat64TablePatcher.WriteUInt64(r0, 18, 12_000_000_000_000UL);
        Dat64TablePatcher.WriteDouble(r0, 26, 3.14159265358979);
        Dat64TablePatcher.WriteInt32(r0, 34, 15);
        Dat64TablePatcher.WriteInt32(r0, 38, 95);
        Dat64TablePatcher.WriteSingle(r0, 42, 1.25f);
        Dat64TablePatcher.WriteSingle(r0, 46, 4.75f);
        patcher.SetString(r0, 50, "MinLabel");
        patcher.SetString(r0, 58, "MaxLabel");
        patcher.SetBoolArray(r0, 66, [true, false, true]);
        patcher.SetInt16Array(r0, 82, [-300, 0, 300]);
        patcher.SetUInt16Array(r0, 98, [10, 65000]);
        patcher.SetUInt32Array(r0, 114, [100u, 3_000_000_000u]);
        patcher.SetForeignRowArray(r0, 130, [7UL, 11UL]);
        patcher.AppendRow(r0);

        // Deep clone row 0 -> row 1 and verify EVERY column preserved with ZERO variable-section aliasing!
        byte[] r1 = patcher.CloneRowDeep(0, schema);
        patcher.SetString(r1, 0, "RowOne");
        patcher.AppendRow(r1);

        Dat64Table roundTripped = Dat64Table.Parse(patcher.BuildAndVerify().Serialize());
        Assert.Equal(2, roundTripped.RowCount);

        for (int r = 0; r < 2; r++)
        {
            Assert.Equal((sbyte)-42, roundTripped.ReadSByte(r, 8));
            Assert.Equal((byte)250, roundTripped.ReadByte(r, 9));
            Assert.Equal(-9_000_000_000_000L, roundTripped.ReadInt64(r, 10));
            Assert.Equal(12_000_000_000_000UL, roundTripped.ReadUInt64(r, 18));
            Assert.Equal(3.14159265358979, roundTripped.ReadDouble(r, 26), precision: 12);
            Assert.Equal((15, 95), roundTripped.ReadInt32Interval(r, 34));
            Assert.Equal((1.25f, 4.75f), roundTripped.ReadSingleInterval(r, 42));
            Assert.Equal("MinLabel", roundTripped.ReadString(r, 50));
            Assert.Equal("MaxLabel", roundTripped.ReadString(r, 58));
            Assert.Equal([true, false, true], roundTripped.ReadBoolArray(r, 66));
            Assert.Equal([-300, 0, 300], roundTripped.ReadInt16Array(r, 82));
            Assert.Equal([10, 65000], roundTripped.ReadUInt16Array(r, 98));
            Assert.Equal([100u, 3_000_000_000u], roundTripped.ReadUInt32Array(r, 114));
            Assert.Equal([7UL, 11UL], roundTripped.ReadForeignRowArray(r, 130));
        }

        // Strict zero-aliasing invariant: cloned row's array offsets must differ from stock row's!
        foreach (int arrayColOffset in new[] { 66, 82, 98, 114, 130 })
        {
            ulong off0 = roundTripped.ReadUInt64(0, arrayColOffset + 8);
            ulong off1 = roundTripped.ReadUInt64(1, arrayColOffset + 8);
            Assert.NotEqual(off0, off1);
        }
    }

    [Fact]
    public void DatPatchMerger_ResolvesLookupSyntaxArrayOpsIntervalsAndMultiStatDescriptions()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();

        // Build minimal synthetic stock tables: ItemClasses, Tags, SoundEffects, BaseItemTypes, Mods, Stats
        var stock = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ItemClasses"] = BuildSimpleIdTable(schema.GetRequiredTable("ItemClasses"), ["LifeFlask", "StackableCurrency", "Ring"]),
            ["Tags"] = BuildSimpleIdTable(schema.GetRequiredTable("Tags"), ["default", "currency", "custom_keep", "custom_drop"]),
            ["SoundEffects"] = BuildSimpleIdTable(schema.GetRequiredTable("SoundEffects"), ["Click", "OrbDrop"]),
            ["Stats"] = BuildStockStats23362(schema.GetRequiredTable("Stats")),
            ["BaseItemTypes"] = BuildBaseItemTypesTable(schema.GetRequiredTable("BaseItemTypes")),
            ["Mods"] = BuildModsTable(schema.GetRequiredTable("Mods")),
        };

        using var source = new InMemorySource(stock);

        // Mod uses $lookup:TableName:RowId, arrayOps (appendItems/removeItems/setIndex), and multi-stat StatDescriptions!
        DatPatchDocument patch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "lookup-demo",
          "allocateDeadStat": [
            {
              "key": "frost_min",
              "isPublic": true,
              "semantics": 1
            },
            {
              "key": "frost_max",
              "isPublic": true,
              "semantics": 1
            }
          ],
          "statDescriptions": [
            {
              "outputPath": "Metadata/StatDescriptions/league/lookup-demo.txt",
              "stats": [
                "$ref:Stats:frost_min",
                "$ref:Stats:frost_max"
              ],
              "description": {
                "variants": [
                  {
                    "condition": "# #",
                    "text": "Adds {0} to {1} Cold Damage to Attacks"
                  }
                ]
              }
            }
          ],
          "tables": {
            "Tags": {
              "append": [
                {
                  "key": "new_tag",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "lece_mod_tag"
                  }
                }
              ]
            },
            "BaseItemTypes": {
              "append": [
                {
                  "key": "frost_orb",
                  "cloneFromId": "Metadata/Items/Currency/StockOrb",
                  "fields": {
                    "Id": "Metadata/Items/Currency/Mods/lookup-demo/FrostOrb",
                    "Name": "Frost Orb",
                    "ItemClassesKey": "$lookup:ItemClasses:StackableCurrency",
                    "TagsKeys": {
                      "removeItems": [ "$lookup:Tags:custom_drop" ],
                      "appendItems": [ "$ref:Tags:new_tag" ]
                    }
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(source, [patch], schema);

        // Verify Tags (one of the 9 newly appendable tables!) appended cleanly
        Dat64Table mergedTags = Dat64Table.Parse(result.MergedTables["Tags"]);
        Assert.Equal(5, mergedTags.RowCount);
        Assert.Equal("lece_mod_tag", mergedTags.ReadString(4, 0));

        // Verify $lookup:ItemClasses:StackableCurrency resolved to row 1 and arrayOps removed row 3 + appended row 4!
        Dat64Table mergedBit = Dat64Table.Parse(result.MergedTables["BaseItemTypes"]);
        Dat64TableSchema bitSchema = schema.GetRequiredTable("BaseItemTypes");
        Assert.Equal(2, mergedBit.RowCount);
        Assert.Equal(1UL, mergedBit.ReadForeignRow(1, ResolveCol(bitSchema, "ItemClassesKey").Offset));

        int tagsColOff = ResolveCol(bitSchema, "TagsKeys").Offset;
        ulong[] stockTags = mergedBit.ReadForeignRowArray(0, tagsColOff);
        ulong[] appendedTags = mergedBit.ReadForeignRowArray(1, tagsColOff);
        Assert.Equal([1UL, 3UL], stockTags);       // stock untouched
        Assert.Equal([1UL, 4UL], appendedTags);    // 3 removed, new_tag (4) appended!
        Assert.NotEqual(
            mergedBit.ReadUInt64(0, tagsColOff + 8),
            mergedBit.ReadUInt64(1, tagsColOff + 8)); // zero variable-section aliasing!

        // Verify multi-stat StatDescriptions overlay generated with UTF-16LE BOM + CRLF and "\t2 <s1> <s2>"!
        Assert.True(result.GeneratedOverlays.TryGetValue("Metadata/StatDescriptions/league/lookup-demo.txt", out byte[]? descBytes));
        Assert.True(descBytes!.Length >= 2 && descBytes[0] == 0xFF && descBytes[1] == 0xFE);
        string descText = Encoding.Unicode.GetString(descBytes[2..]);
        Assert.Contains("\r\n", descText, StringComparison.Ordinal);
        Assert.Contains("description\r\n\t2 old_do_not_use_slot_99 old_do_not_use_slot_101\r\n", descText, StringComparison.Ordinal);
        Assert.Contains("# # \"Adds {0} to {1} Cold Damage to Attacks\"", descText, StringComparison.Ordinal);
    }

    [Fact]
    public void DatPatchMerger_RejectsUnknownLookupRowIdAndMismatchedReferenceTable()
    {
        Dat64SchemaRegistry schema = Dat64SchemaRegistry.LoadDefault329();
        var stock = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["ItemClasses"] = BuildSimpleIdTable(schema.GetRequiredTable("ItemClasses"), ["LifeFlask", "StackableCurrency"]),
            ["Tags"] = BuildSimpleIdTable(schema.GetRequiredTable("Tags"), ["default"]),
            ["BaseItemTypes"] = BuildBaseItemTypesTable(schema.GetRequiredTable("BaseItemTypes")),
        };

        using var source = new InMemorySource(stock);

        DatPatchDocument missingIdPatch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "bad-lookup",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "x",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Mods/bad/X",
                    "ItemClassesKey": "$lookup:ItemClasses:NonExistentClass"
                  }
                }
              ]
            }
          }
        }
        """);

        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [missingIdPatch], schema));

        DatPatchDocument wrongTablePatch = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "wrong-table",
          "tables": {
            "BaseItemTypes": {
              "append": [
                {
                  "key": "x",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "Metadata/Items/Mods/bad/X",
                    "ItemClassesKey": "$lookup:Tags:default"
                  }
                }
              ]
            }
          }
        }
        """);

        Assert.Throws<InvalidOperationException>(() => DatPatchMerger.Merge(source, [wrongTablePatch], schema));
    }

    #endregion

    #region SpriteSheetMerger & TextAssetPatcher

    [Fact]
    public void SpriteSheetMerger_MergesMultiModSpritesWithStrictNoBomUtf16LeCrlfAndDetectsCollisions()
    {
        Encoding utf16NoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        byte[] stockBytes = utf16NoBom.GetBytes(
            "\"Art/2DArt/UIImages/Common/StockA\" \"Art/Textures/Interface/2D/2DArt/UIImages/Common/1.dds\" 1 2 64 64\r\n");

        var modA = new ModSpriteSheetPatch("mod-alpha",
        [
            new SpriteSheetEntry("Art/2DArt/UIImages/Mods/mod-alpha/IconA", "Art/Textures/Mods/mod-alpha/atlas.dds", 1, 1, 64, 64),
        ]);
        var modB = new ModSpriteSheetPatch("mod-beta",
        [
            new SpriteSheetEntry("Art/2DArt/UIImages/Mods/mod-beta/IconB", "Art/Textures/Mods/mod-beta/atlas.dds", 65, 1, 128, 64),
        ]);

        // Order-independent deterministic merge!
        SpriteSheetMergeResult ab = SpriteSheetMerger.Merge(stockBytes, [modA, modB]);
        SpriteSheetMergeResult ba = SpriteSheetMerger.Merge(stockBytes, [modB, modA]);
        Assert.Equal(ab.EncodedBytes, ba.EncodedBytes);
        Assert.Equal(1, ab.StockEntryCount);
        Assert.Equal(2, ab.AddedEntryCount);
        Assert.Equal(3, ab.Entries.Count);

        // Strict No-BOM UTF-16LE CRLF verification!
        Assert.False(ab.EncodedBytes[0] == 0xFF && ab.EncodedBytes[1] == 0xFE);
        string decoded = utf16NoBom.GetString(ab.EncodedBytes);
        Assert.Contains("\r\n", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", decoded.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("\"Art/2DArt/UIImages/Mods/mod-alpha/IconA\"", decoded, StringComparison.Ordinal);
        Assert.Contains("\"Art/2DArt/UIImages/Mods/mod-beta/IconB\"", decoded, StringComparison.Ordinal);

        // Duplicate sprite collision across mods MUST throw!
        var modDup = new ModSpriteSheetPatch("mod-gamma",
        [
            new SpriteSheetEntry("Art/2DArt/UIImages/Mods/mod-alpha/IconA", "Art/Textures/Mods/mod-gamma/atlas.dds", 1, 1, 32, 32),
        ]);
        Assert.Throws<InvalidOperationException>(() => SpriteSheetMerger.Merge(stockBytes, [modA, modDup]));

        // Stock file with forbidden UTF-16LE BOM MUST fail strict No-BOM validation!
        byte[] badBom = [0xFF, 0xFE, .. stockBytes];
        Assert.Throws<InvalidDataException>(() => SpriteSheetMerger.ValidateEncodingNoBomCrlf(badBom));
    }

    [Fact]
    public void TextAssetPatcher_AppliesStructuralPatchesToUiOtAoAndEnforcesBalanceAndEncoding()
    {
        byte[] stockOt = PoeMeshHelpers.WriteUtf16LeWithBom(
            "version 3\r\nextends \"Metadata/Items/Item\"\r\n\r\nPositioned\r\n{\r\n\tscale = 100\r\n}\r\n");

        TextAssetPatchDocument patch = TextAssetPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "ot-tweak",
          "targetPath": "Metadata/Items/Mods/ot-tweak/Sample.ot",
          "operations": [
            {
              "kind": "MergeBlock",
              "anchor": "Positioned",
              "content": "\tblock_light = true"
            },
            {
              "kind": "InsertAfter",
              "anchor": "extends \"Metadata/Items/Item\"",
              "content": "\r\n// Patched by ot-tweak"
            }
          ]
        }
        """);

        TextAssetPatchResult result = TextAssetPatcher.Apply("Metadata/Items/Mods/ot-tweak/Sample.ot", stockOt, [patch]);
        byte[] patched = result.EncodedBytes;

        // .ot MUST remain strict UTF-16LE BOM + CRLF!
        Assert.True(result.HasBom);
        Assert.Equal(0xFF, patched[0]);
        Assert.Equal(0xFE, patched[1]);
        string text = Encoding.Unicode.GetString(patched[2..]);
        Assert.Contains("// Patched by ot-tweak", text, StringComparison.Ordinal);
        Assert.Contains("scale = 100", text, StringComparison.Ordinal);
        Assert.Contains("block_light = true", text, StringComparison.Ordinal);

        // Unbalanced brace insertion MUST fail validation!
        var badDoc = new TextAssetPatchDocument
        {
            ModId = "bad",
            TargetPath = "Metadata/Items/Mods/ot-tweak/Sample.ot",
            Operations = [new TextPatchOperation { Kind = TextPatchOperationKind.InsertAfter, Anchor = "Positioned", Content = "{" }],
        };
        Assert.Throws<InvalidDataException>(() =>
            TextAssetPatcher.Apply("Metadata/Items/Mods/ot-tweak/Sample.ot", stockOt, [badDoc]));

        // Finding #2: Path-traversal / rooted virtual paths MUST be rejected!
        Assert.Throws<InvalidDataException>(() => TextAssetPatcher.Apply("../escape.ot", stockOt, [patch]));
        Assert.Throws<InvalidDataException>(() => TextAssetPatcher.Apply("/etc/passwd", stockOt, [patch]));
        Assert.Throws<InvalidDataException>(() => TextAssetPatcher.Apply("C:/evil.ot", stockOt, [patch]));

        // Finding #6: Braces and quotes inside // line comments MUST NOT confuse brace block finder or balance validator!
        byte[] commentedOt = PoeMeshHelpers.WriteUtf16LeWithBom(
            "version 3\r\nextends \"Metadata/Items/Item\"\r\n// comment with unmatched { and \" quote\r\nPositioned // trailing { comment\r\n{\r\n\t// inner } and \" comment\r\n\tscale = 100\r\n}\r\n");
        TextAssetPatchResult commentedRes = TextAssetPatcher.Apply("Metadata/Items/Mods/ot-tweak/Commented.ot", commentedOt, [patch]);
        Assert.Contains("block_light = true", commentedRes.DecodedText, StringComparison.Ordinal);
        Assert.Contains("// Patched by ot-tweak", commentedRes.DecodedText, StringComparison.Ordinal);
    }

    [Fact]
    public void DatPatchMerger_ArrayOpsHandlesIsArrayAndIsIntervalPairsWithoutCorruption()
    {
        // Finding #5: arrayOps on an IsArray && IsInterval column (e.g. i32[2][]) must preserve 2-atom [min, max] pairs!
        var tableSchema = new Dat64TableSchema("Tags", 3,
        [
            new() { Index = 0, Name = "Id", Type = Dat64ColumnType.String, Offset = 0, Size = 8, ElementSize = 8, IsUnique = true },
            new() { Index = 1, Name = "Ranges", Type = Dat64ColumnType.I32, IsArray = true, IsInterval = true, Offset = 8, Size = 16, ElementSize = 4 },
        ]);
        var registry = new Dat64SchemaRegistry(new Dictionary<string, Dat64TableSchema>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tags"] = tableSchema,
        });

        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, tableSchema.RowStride, [], emptyVar));
        byte[] stockRow = patcher.CreateBlankRow(tableSchema);
        patcher.SetString(stockRow, 0, "base_tag");
        byte[] initPairs = new byte[16]; // 2 pairs: [1, 5], [10, 20]
        BinaryPrimitives.WriteInt32LittleEndian(initPairs.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(initPairs.AsSpan(4, 4), 5);
        BinaryPrimitives.WriteInt32LittleEndian(initPairs.AsSpan(8, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(initPairs.AsSpan(12, 4), 20);
        patcher.SetRawArray(stockRow, 8, initPairs, 2UL);
        patcher.AppendRow(stockRow);

        using var source = new InMemorySource(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Tags"] = patcher.BuildAndVerify().Serialize(),
        });

        DatPatchDocument doc = DatPatchDocument.Parse("""
        {
          "schemaVersion": 1,
          "modId": "interval-arr-mod",
          "tables": {
            "Tags": {
              "append": [
                {
                  "key": "patched_tag",
                  "cloneFromRow": 0,
                  "fields": {
                    "Id": "patched_tag",
                    "Ranges": {
                      "removeItems": [ [1, 5] ],
                      "setIndex": { "0": [11, 22] },
                      "appendItems": [ [30, 40] ]
                    }
                  }
                }
              ]
            }
          }
        }
        """);

        DatPatchMergeResult result = DatPatchMerger.Merge(source, [doc], registry);
        Dat64Table merged = Dat64Table.Parse(result.MergedTables["Tags"]);
        Assert.Equal(2, merged.RowCount);

        // Verify cloned+patched row has 2 pairs: [11, 22] and [30, 40] (each 8 bytes = 16 bytes total)
        var verifyPatcher = new Dat64TablePatcher(merged);
        (ulong cnt, byte[] raw) = verifyPatcher.ReadRawArrayFromRow(merged.GetRowSpan(1), 8, 8);
        Assert.Equal(2UL, cnt);
        Assert.Equal(11, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(0, 4)));
        Assert.Equal(22, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(4, 4)));
        Assert.Equal(30, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(8, 4)));
        Assert.Equal(40, BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(12, 4)));
    }

    [Fact]
    public async Task GgpkReader_ThreadSafeSharedLockBetweenRawAndEmbeddedBundles_AndRejectsBogusNameLen()
    {
        // Finding #4: Concurrent raw + embedded Bundles2 reads on one GgpkReader must share a single lock (zero stream race).
        byte[] rawPayload = Encoding.UTF8.GetBytes("RawDirectFilePayload-1234567890");
        byte[] bundledPayload = Encoding.UTF8.GetBytes("BundledViaEmbeddedIndex-ABCDEFGH");
        byte[] bundle0 = WrapOodleUncompressedBundle(bundledPayload);
        byte[] indexBin = BuildSyntheticBundles2Index(
            bundleNames: ["b0"],
            bundleUncompSizes: [(uint)bundledPayload.Length],
            files: [("Data/Embedded.datc64", 0, 0, (uint)bundledPayload.Length)]);

        byte[] ggpkBytes = BuildSyntheticGgpk(
        [
            ("Data/Direct.txt", rawPayload),
            ("Bundles2/_.index.bin", indexBin),
            ("Bundles2/b0.bundle.bin", bundle0),
        ]);

        using var ms = new MemoryStream(ggpkBytes, writable: false);
        using GgpkReader ggpk = GgpkReader.OpenStream(ms, ownsStream: false, mountEmbeddedBundles: true, bundleCacheBudgetBytes: 0);
        Assert.True(ggpk.HasEmbeddedBundles);

        Task[] tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (int iter = 0; iter < 50; iter++)
            {
                if ((i + iter) % 2 == 0)
                {
                    Assert.Equal(rawPayload, ggpk.ReadRawFile("Data/Direct.txt"));
                }
                else
                {
                    Assert.Equal(bundledPayload, ggpk.ReadFile("Data/Embedded.datc64"));
                }
            }
        })).ToArray();
        await Task.WhenAll(tasks);

        // Corrupt PDIR with bogus huge nameLen (0x3FFFFFFF) MUST throw InvalidDataException before allocating gigabytes!
        byte[] corruptGgpk = new byte[128];
        BinaryPrimitives.WriteUInt32LittleEndian(corruptGgpk.AsSpan(0, 4), 32u);
        "GGPK"u8.CopyTo(corruptGgpk.AsSpan(4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(corruptGgpk.AsSpan(8, 4), 2u);
        BinaryPrimitives.WriteUInt64LittleEndian(corruptGgpk.AsSpan(12, 8), 32UL);
        // PDIR at 32 with recLen=64 but nameLen=0x3FFFFFFF
        BinaryPrimitives.WriteUInt32LittleEndian(corruptGgpk.AsSpan(32, 4), 64u);
        "PDIR"u8.CopyTo(corruptGgpk.AsSpan(36, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(corruptGgpk.AsSpan(40, 4), 0x3FFFFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(corruptGgpk.AsSpan(44, 4), 0u);

        using var corruptMs = new MemoryStream(corruptGgpk, writable: false);
        Assert.Throws<InvalidDataException>(() => GgpkReader.OpenStream(corruptMs, ownsStream: false, mountEmbeddedBundles: false));
    }

    #endregion

    #region GgpkReader & Bundles2Reader LRU Cache + Path Enumeration

    [Fact]
    public void GgpkReader_ParsesSyntheticGgpkWithNestedDirsAndFreeRecords()
    {
        byte[] ggpkBytes = BuildSyntheticGgpk(
        [
            ("Data/Tags.datc64", [1, 2, 3, 4, 5]),
            ("Metadata/UI/Sample.ui", Encoding.UTF8.GetBytes("hello-ui")),
            ("Art/Textures/Test.dds", [0x44, 0x44, 0x53, 0x20]),
        ]);

        using var ms = new MemoryStream(ggpkBytes, writable: false);
        using GgpkReader ggpk = GgpkReader.OpenStream(ms, ownsStream: false, mountEmbeddedBundles: false);

        Assert.Equal(2u, ggpk.Version);
        Assert.Equal(3, ggpk.RawFileCount);
        Assert.True(ggpk.DirectoryCount >= 5); // root, Data, Metadata, Metadata/UI, Art, Art/Textures
        Assert.True(ggpk.FileExists("Data/Tags.datc64"));
        Assert.True(ggpk.FileExists("data\\tags.datc64")); // case- and slash-insensitive
        Assert.False(ggpk.FileExists("Data/DoesNotExist.datc64"));

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, ggpk.ReadFile("Data/Tags.datc64"));
        Assert.Equal("hello-ui", Encoding.UTF8.GetString(ggpk.ReadFile("Metadata/UI/Sample.ui")));

        IReadOnlyList<string> all = ggpk.ListPaths();
        Assert.Equal(3, all.Count);
        IReadOnlyList<string> metaOnly = ggpk.ListPaths("Metadata/");
        Assert.Equal(["Metadata/UI/Sample.ui"], metaOnly);
    }

    [Fact]
    public void Bundles2Reader_EnumeratesPathsFromIndexPathTableAndTracksLruBundleCache()
    {
        // Build a valid uncompressed-stored-block Bundles2 index + 2 bundles (0xCC 0x06 stored Oodle framing)
        // so we can test Bundles2Reader.OpenFromLoader, ListPaths(prefix), and LRU eviction in pure C#!
        byte[] fileA = Encoding.UTF8.GetBytes("AlphaPayload123456");
        byte[] fileB = Encoding.UTF8.GetBytes("BetaPayload9876543210");
        byte[] bundle0 = WrapOodleUncompressedBundle(fileA);
        byte[] bundle1 = WrapOodleUncompressedBundle(fileB);
        byte[] indexBin = BuildSyntheticBundles2Index(
            bundleNames: ["b0", "b1"],
            bundleUncompSizes: [(uint)fileA.Length, (uint)fileB.Length],
            files:
            [
                ("Data/Alpha.datc64", 0, 0, (uint)fileA.Length),
                ("Metadata/Beta.ot", 1, 0, (uint)fileB.Length),
            ]);

        var bundleStore = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["Bundles2/b0.bundle.bin"] = bundle0,
            ["Bundles2/b1.bundle.bin"] = bundle1,
        };

        // Set tiny LRU budget so only 1 bundle fits at a time -> forces deterministic LRU eviction!
        long oneBundleBudget = Math.Max(bundle0.Length, bundle1.Length) + 1;
        using Bundles2Reader reader = Bundles2Reader.OpenFromLoader(
            indexBin,
            p => bundleStore.TryGetValue(p, out byte[]? b) ? b : null,
            bundleCacheBudgetBytes: oneBundleBudget);

        // Verify ListPaths(prefix) decoded the _.index.bin path table accurately!
        IReadOnlyList<string> allPaths = reader.ListPaths();
        Assert.Equal(["Data/Alpha.datc64", "Metadata/Beta.ot"], allPaths);
        Assert.Equal(["Data/Alpha.datc64"], reader.ListPaths("Data/"));
        Assert.Equal(["Metadata/Beta.ot"], reader.ListPaths("metadata/"));

        // Read A -> disk read #1, then read A again -> cache hit #1!
        Assert.Equal(fileA, reader.ReadFile("Data/Alpha.datc64"));
        Assert.Equal(1, reader.BundleDiskReads);
        Assert.Equal(0, reader.BundleCacheHits);

        Assert.Equal(fileA, reader.ReadFile("Data/Alpha.datc64"));
        Assert.Equal(1, reader.BundleDiskReads);
        Assert.Equal(1, reader.BundleCacheHits);

        // Read B -> evicts A due to budget, disk read #2!
        Assert.Equal(fileB, reader.ReadFile("Metadata/Beta.ot"));
        Assert.Equal(2, reader.BundleDiskReads);
        Assert.Equal(1, reader.CachedBundleCount);

        reader.ClearCache();
        Assert.Equal(0, reader.CachedBundleCount);
        Assert.Equal(0, reader.CachedBundleBytes);
    }

    #endregion

    #region Pure-C# Image Decoders (PNG, BMP, TGA, DDS) & BC4/BC5/BC7 + sRGB Encoders

    [Fact]
    public void PureImageCodec_DecodesPngBmpAndTgaWithoutExternalImageMagick()
    {
        // Build a 12x8 test image with varied RGBA pixels (including partial transparency)
        var original = CreateTestGradientImage(12, 8);

        // 1. PNG encode -> decode round-trip via RgbaImage.DecodeBytes (pure C#, zero magick!)
        byte[] png = PureImageCodec.EncodePng(original);
        Assert.Equal(ImageContainerFormat.Png, PureImageCodec.DetectFormat(png));
        RgbaImage fromPng = RgbaImage.DecodeBytes(png, ".png");
        Assert.Equal(original.Width, fromPng.Width);
        Assert.Equal(original.Height, fromPng.Height);
        Assert.Equal(original.Pixels, fromPng.Pixels);

        // 2. PNG indexed (colorType=3 with PLTE + tRNS) + Paeth filter decode
        byte[] indexedPng = BuildSyntheticIndexedPng();
        RgbaImage fromIndexed = PureImageCodec.DecodePng(indexedPng);
        Assert.Equal(2, fromIndexed.Width);
        Assert.Equal(1, fromIndexed.Height);
        Assert.Equal(new byte[] { 255, 0, 0, 128, 0, 255, 0, 255 }, fromIndexed.Pixels);

        // 3. BMP 32-bit BGRA (top-down) & 24-bit BGR (bottom-up)
        byte[] bmp32 = BuildSyntheticBmp32TopDown(original);
        Assert.Equal(ImageContainerFormat.Bmp, PureImageCodec.DetectFormat(bmp32));
        RgbaImage fromBmp = RgbaImage.DecodeBytes(bmp32, ".bmp");
        Assert.Equal(original.Pixels, fromBmp.Pixels);

        // 4. TGA uncompressed 32-bit + RLE 32-bit
        byte[] tgaRaw = BuildSyntheticTga32(original, rle: false);
        byte[] tgaRle = BuildSyntheticTga32(original, rle: true);
        Assert.Equal(original.Pixels, RgbaImage.DecodeBytes(tgaRaw, ".tga").Pixels);
        Assert.Equal(original.Pixels, RgbaImage.DecodeBytes(tgaRle, ".tga").Pixels);
    }

    [Theory]
    [InlineData(PoeDdsFormat.Rgba8, 28u, 21u)]
    [InlineData(PoeDdsFormat.Rgba8Srgb, 29u, 21u)]
    [InlineData(PoeDdsFormat.Bc1, 71u, 205u)]
    [InlineData(PoeDdsFormat.Bc1Srgb, 72u, 205u)]
    [InlineData(PoeDdsFormat.Bc3, 77u, 207u)]
    [InlineData(PoeDdsFormat.Bc3Srgb, 78u, 207u)]
    [InlineData(PoeDdsFormat.Bc4, 80u, 208u)]
    [InlineData(PoeDdsFormat.Bc5, 83u, 210u)]
    [InlineData(PoeDdsFormat.Bc7, 98u, 213u)]
    [InlineData(PoeDdsFormat.Bc7Srgb, 99u, 213u)]
    public void DdsTextureConverter_EncodesValidatesAndRoundTripDecodesAllFormatsIncludingBc4Bc5Bc7AndSrgb(
        PoeDdsFormat format,
        uint expectedDxgi,
        uint expectedPoeFmt)
    {
        RgbaImage src = CreateTestGradientImage(16, 16);
        DdsOutput dds = DdsTextureConverter.ConvertFromRgba(src, format, generateMipmaps: true);

        DdsValidationInfo info = DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        Assert.Equal(16, info.Width);
        Assert.Equal(16, info.Height);
        Assert.Equal(5, info.MipCount); // 16 -> 8 -> 4 -> 2 -> 1
        Assert.Equal(expectedDxgi, info.DxgiFormat);
        Assert.Equal(expectedPoeFmt, info.PoeHeaderFormat);

        // Decode back via built-in pure-C# DDS decoder (zero magick!)
        RgbaImage decoded = PureImageCodec.DecodeDds(dds.DdsBytes, mipIndex: 0);
        Assert.Equal(16, decoded.Width);
        Assert.Equal(16, decoded.Height);

        // Verify channel fidelity according to codec semantics
        double maxErr = 0;
        for (int i = 0; i < src.Pixels.Length; i += 4)
        {
            if (format is PoeDdsFormat.Rgba8 or PoeDdsFormat.Rgba8Srgb)
            {
                Assert.Equal(src.Pixels[i], decoded.Pixels[i]);
                Assert.Equal(src.Pixels[i + 1], decoded.Pixels[i + 1]);
                Assert.Equal(src.Pixels[i + 2], decoded.Pixels[i + 2]);
                Assert.Equal(src.Pixels[i + 3], decoded.Pixels[i + 3]);
            }
            else if (format == PoeDdsFormat.Bc4)
            {
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i] - decoded.Pixels[i]));
                Assert.Equal(decoded.Pixels[i], decoded.Pixels[i + 1]);
                Assert.Equal(decoded.Pixels[i], decoded.Pixels[i + 2]);
            }
            else if (format == PoeDdsFormat.Bc5)
            {
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i] - decoded.Pixels[i]));
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i + 1] - decoded.Pixels[i + 1]));
                Assert.True(decoded.Pixels[i + 2] >= 127); // reconstructed positive tangent-space Z
            }
            else if (format is PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb)
            {
                // BC7 Mode 6 preserves full RGBA (including alpha) with very low quantization error!
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i] - decoded.Pixels[i]));
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i + 1] - decoded.Pixels[i + 1]));
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i + 2] - decoded.Pixels[i + 2]));
                maxErr = Math.Max(maxErr, Math.Abs(src.Pixels[i + 3] - decoded.Pixels[i + 3]));
            }
        }

        if (format is PoeDdsFormat.Bc4 or PoeDdsFormat.Bc5)
        {
            Assert.True(maxErr <= 12, $"BC4/BC5 max channel error too large: {maxErr}");
        }
        else if (format is PoeDdsFormat.Bc7 or PoeDdsFormat.Bc7Srgb)
        {
            // On an orthogonal 2D X/Y gradient (R varies horizontally, G vertically), 1-subset Mode 6 has
            // a theoretical geometric projection floor of ~26; verify near-optimal fidelity (<= 32)
            // and verify <= 4 max error on a 1D RGBA gradient!
            Assert.True(maxErr <= 32, $"BC7 Mode 6 max 2D RGBA error too large: {maxErr}");

            byte[] linearGrad = new byte[16 * 4 * 4];
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 16; x++)
                {
                    int idx = ((y * 16) + x) * 4;
                    byte v = (byte)(x * 17);
                    linearGrad[idx] = v;
                    linearGrad[idx + 1] = (byte)(255 - v);
                    linearGrad[idx + 2] = (byte)(v / 2);
                    linearGrad[idx + 3] = (byte)(128 + (v / 2));
                }
            }

            DdsOutput linDds = DdsTextureConverter.ConvertFromRgba(new RgbaImage(16, 4, linearGrad), format, generateMipmaps: false);
            RgbaImage linDec = PureImageCodec.DecodeDds(linDds.DdsBytes, mipIndex: 0);
            int linMaxErr = 0;
            for (int i = 0; i < linearGrad.Length; i++)
            {
                linMaxErr = Math.Max(linMaxErr, Math.Abs(linearGrad[i] - linDec.Pixels[i]));
            }

            Assert.True(linMaxErr <= 4, $"BC7 Mode 6 max 1D RGBA gradient error too large: {linMaxErr}");
        }
    }

    #endregion

    #region PBR GlbParser + BuildMatJson, VFX Asset Parser & FMOD Bank Inspector

    [Fact]
    public void GlbParserAndBuildMatJson_ExtractFullPbrChannelsAndAlphaCutoffInsteadOfDummyFlatNormals()
    {
        byte[] glb = BuildSyntheticPbrGlb();
        GlbScene scene = GlbParser.Parse(glb);

        GlbMaterial mat = Assert.Single(scene.Materials);
        Assert.Equal("MASK", mat.AlphaMode);
        Assert.Equal(0.35f, mat.AlphaCutoff, precision: 3);
        Assert.Equal(0, mat.BaseColorImageIndex);
        Assert.Equal(1, mat.NormalImageIndex);
        Assert.Equal(0.75f, mat.NormalScale, precision: 3);
        Assert.Equal(2, mat.MetallicRoughnessImageIndex);
        Assert.Equal(0.8f, mat.MetallicFactor, precision: 3);
        Assert.Equal(0.4f, mat.RoughnessFactor, precision: 3);
        Assert.Equal(3, mat.OcclusionImageIndex);
        Assert.Equal(0.6f, mat.OcclusionStrength, precision: 3);
        Assert.Equal(4, mat.EmissiveImageIndex);
        Assert.Equal(new Vector3(0.9f, 0.2f, 0.1f), mat.EmissiveFactor);

        // Convert to FMT and verify emitted .mat uses material-specific PBR paths + ForceAlphaTestWithShadow + AlphaCutoff!
        PoeFmtAssetBundle bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions
        {
            ArtBasePath = "Art/Models/Mods/PbrTest",
            ModelBaseName = "relic",
        });

        string matPath = Assert.Single(bundle.MaterialPaths);
        byte[] matBytes = bundle.Files[matPath];
        Assert.False(matBytes[0] == 0xFF && matBytes[1] == 0xFE); // BOM-less UTF-16LE!
        string matJson = Encoding.Unicode.GetString(matBytes);

        using JsonDocument doc = JsonDocument.Parse(matJson);
        Assert.Equal("AlphaTest", doc.RootElement.GetProperty("defaultgraph").GetProperty("overriden_blend_mode").GetString());
        Assert.Equal(0.35, doc.RootElement.GetProperty("defaultgraph").GetProperty("alpha_cutoff").GetDouble(), precision: 2);
        Assert.Contains("ForceAlphaTestWithShadow.fxgraph", matJson, StringComparison.Ordinal);
        Assert.Contains("relic_pbr_mat_normal.dds", matJson, StringComparison.Ordinal);
        Assert.DoesNotContain("_flat_normal.dds", matJson, StringComparison.Ordinal);
        Assert.Contains("MetallicRoughness_TEX", matJson, StringComparison.Ordinal);
        Assert.Contains("Occlusion_TEX", matJson, StringComparison.Ordinal);
        JsonElement glow = Assert.Single(doc.RootElement.GetProperty("graphinstances").EnumerateArray(),
            g => g.GetProperty("parent").GetString() == "Metadata/Materials/GlowAdd.fxgraph").GetProperty("custom_parameters");
        Assert.Equal("Glow_MULT1", glow[0].GetProperty("name").GetString());
        Assert.Equal(0.9, glow[0].GetProperty("parameters")[0].GetProperty("value").GetDouble(), precision: 3);
        Assert.Equal("Glow_TEX", glow[1].GetProperty("name").GetString());
        Assert.EndsWith("relic_pbr_mat_emissive.dds", glow[1].GetProperty("parameters")[0].GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Emissive_TEX", matJson, StringComparison.Ordinal);
        Assert.Contains("AlphaCutoff", matJson, StringComparison.Ordinal);

        string blendJson = Encoding.Unicode.GetString(PoeMeshHelpers.BuildMatJson(
            new PoePbrMaterialSpec("Art/a.dds", "Art/n.dds", AlphaMode: "BLEND", EmissivePath: "Art/e.dds", EmissiveFactor: Vector3.One)));
        Assert.DoesNotContain("GlowAdd", blendJson, StringComparison.Ordinal);
        Assert.DoesNotContain("Art/e.dds", blendJson, StringComparison.Ordinal);

        // Also test RgbaImage.PackNormalRoughnessAo channel packing
        RgbaImage normalImg = RgbaImage.CreateSolid(4, 4, 200, 100, 255, 255);
        RgbaImage mrImg = RgbaImage.CreateSolid(4, 4, 0, 128, 255, 255); // roughness=G=128
        RgbaImage aoImg = RgbaImage.CreateSolid(4, 4, 200, 200, 200, 255); // AO=R=200
        RgbaImage packed = RgbaImage.PackNormalRoughnessAo(normalImg, mrImg, aoImg, roughnessFactor: 1f, normalScale: 1f, occlusionStrength: 1f);
        Assert.Equal(200, packed.Pixels[0]); // Normal X
        Assert.Equal(100, packed.Pixels[1]); // Normal Y
        Assert.Equal(200, packed.Pixels[2]); // AO
        Assert.Equal(128, packed.Pixels[3]); // Roughness
    }

    [Fact]
    public void ConvertGlbFmt_TexturesFlag_WritesEveryTextureTheMatNames()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb());
            string plainOut = Path.Combine(tempDir, "plain");
            string texOut = Path.Combine(tempDir, "tex");

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", plainOut, "--name", "relic", "--art-base", "Art/Models/Mods/relic/"]));
            Assert.Empty(Directory.GetFiles(plainOut, "*.dds", SearchOption.AllDirectories));

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", texOut, "--name", "relic", "--textures", "--meta-base", "Metadata/Props/Mods/relic/"]));
            PoeFmtAssetBundle bundle = GlbToFmtConverter.Convert(GlbParser.Parse(BuildSyntheticPbrGlb()), new PoeFmtMeshOptions
            {
                ArtBasePath = "Art/Models/Mods/relic",
                MetadataBasePath = "Metadata/Props/Mods/relic",
                ModelBaseName = "relic",
                ObjectBaseName = "relic",
            });
            PoeMaterialTextureBinding b = Assert.Single(bundle.MaterialBindings!);
            string[] named = [b.AlbedoPath, b.NormalPath, b.MetallicRoughnessPath!, b.OcclusionPath!, b.EmissivePath!];
            string mat = Assert.Single(Directory.GetFiles(texOut, "*.mat", SearchOption.AllDirectories));
            using JsonDocument material = JsonDocument.Parse(File.ReadAllText(mat, Encoding.Unicode));
            var actual = material.RootElement.GetProperty("textures").EnumerateArray()
                .Select(t => t.GetProperty("filename").GetString()).Order(StringComparer.Ordinal);
            Assert.Equal(named.Order(StringComparer.Ordinal), actual);
            Assert.EndsWith("_rgba.dds", b.AlbedoPath, StringComparison.Ordinal); // MASK material keeps alpha
            uint[] dxgi = [28, 28, 28, 80, 71]; // RGBA8 albedo (alpha), RGBA8 packed normal, RGBA8 MR, BC4 AO, BC1 emissive
            for (int i = 0; i < named.Length; i++)
            {
                string dds = Path.Combine(texOut, named[i].Replace('/', Path.DirectorySeparatorChar));
                Assert.True(File.Exists(dds), named[i]);
                Assert.Equal(dxgi[i], DdsTextureConverter.Validate(File.ReadAllBytes(dds), File.ReadAllBytes(dds + ".header")).DxgiFormat);
            }

            Assert.Equal(named.Length, Directory.GetFiles(texOut, "*.dds", SearchOption.AllDirectories).Length);
            Assert.False(File.Exists(Path.Combine(texOut, bundle.FlatNormalTexturePath.Replace('/', Path.DirectorySeparatorChar))));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static PoeMaterialTextureBinding Binding(
        string matPath, string albedo, string normal, int? baseColor = null, int? normalImage = null, string? mr = null, int? mrImage = null) =>
        new(matPath, albedo, normal, mr, null, null,
            BaseColorImageIndex: baseColor, NormalImageIndex: normalImage, MetallicRoughnessImageIndex: mrImage, OcclusionImageIndex: null,
            EmissiveImageIndex: null, "OPAQUE", 0.5f, 1f, 1f, 1f, 1f, Vector3.Zero);

    [Fact]
    public void GlbTextureWriter_ImageLessMaterial_GetsFlatNormalAndReportsMissingAlbedo()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding binding = Binding("Art/m/plain.mat", "Art/m/plain_dxt1.dds", "Art/m/flat-normal.dds");

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, [binding, binding], "Art/m/flat-normal.dds");

        Assert.Equal(["Art/m/flat-normal.dds"], r.Files.Select(f => f.Key));
        Assert.Equal(["Art/m/plain_dxt1.dds"], r.Missing);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public void GlbTextureWriter_OutOfRangeImageIndex_IsMissingNotAnError(int index)
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(
            scene, [Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: index)], "Art/m/flat-normal.dds");

        Assert.Equal(["Art/m/a_dxt1.dds"], r.Missing);
    }

    [Fact]
    public void GlbTextureWriter_ConflictingMaterialAndTextureAliases_Throw()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding first = Binding("Art/m/body.mat", "Art/m/body_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);
        PoeMaterialTextureBinding second = Binding("Art/m/body.mat", "Art/m/body_rgba.dds", "Art/m/body_normal.dds", baseColor: 0, normalImage: 1, mr: "Art/m/body_mr.dds", mrImage: 2);

        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [first, second], "Art/m/flat-normal.dds"));
        var alias = first with { MaterialPath = "other.mat", AlbedoPath = @"art\m\BODY_dxt1.dds", BaseColorImageIndex = 1 };
        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [first, alias], "Art/m/flat-normal.dds"));
    }

    [Fact]
    public void GlbTextureWriter_BindingWithImagesOnFlatNormalPath_Throws()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", normalImage: 1);

        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds"));
    }

    [Fact]
    public void ConvertGlbFmt_MaterialNamedFlat_KeepsItsOwnNormal()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("Flat", null, null));
        PoeFmtAssetBundle bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions
        {
            ArtBasePath = "Art/Models/Mods/relic",
            ModelBaseName = "relic",
        });
        PoeMaterialTextureBinding b = Assert.Single(bundle.MaterialBindings!);
        Assert.NotEqual(bundle.FlatNormalTexturePath, b.NormalPath, StringComparer.OrdinalIgnoreCase);

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, bundle.MaterialBindings!, bundle.FlatNormalTexturePath);
        Assert.Contains(r.Files, f => f.Key == b.NormalPath);
        Assert.DoesNotContain(r.Files, f => f.Key == bundle.FlatNormalTexturePath);
    }

    public static TheoryData<int, string?, byte[]?, string> BadImageCases()
    {
        byte[] huge = PureImageCodec.EncodePng(RgbaImage.CreateSolid(GlbTextureWriter.MaxImageDimension + 1, 1, 1, 2, 3, 255));
        // A 2x2 PNG whose IHDR claims 60000x60000: refused from the header, before any pixel buffer is allocated.
        byte[] liar = PureImageCodec.EncodePng(RgbaImage.CreateSolid(2, 2, 1, 2, 3, 255));
        BinaryPrimitives.WriteInt32BigEndian(liar.AsSpan(16, 4), 60000);
        BinaryPrimitives.WriteInt32BigEndian(liar.AsSpan(20, 4), 60000);
        return new TheoryData<int, string?, byte[]?, string>
        {
            { 4, null, [0x00, 0x01, 0x02, 0x03], "do not match" }, // garbage emissive, after the albedo converted
            { 0, null, "push graphic-context\nviewbox 0 0 1 1\npop graphic-context\n"u8.ToArray(), "do not match" }, // MVG as PNG
            { 0, null, huge, "too large" },
            { 0, null, liar, "too large" },
            { 0, null, PngWithSecondIhdr(46000, 64), "first and only header chunk" },
            // Signature + IHDR length/type + 1x1, cut before the bit depth.
            { 0, null, liar[..24], "no readable size" },
        };
    }

    [Theory]
    [MemberData(nameof(BadImageCases))]
    public void ConvertGlbFmt_TexturesFlag_BadImage_FailsAndWritesNothing(int slot, string? mime, byte[]? data, string message)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            var images = new byte[]?[5];
            var mimes = new string?[5];
            images[slot] = data;
            mimes[slot] = mime;

            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb("pbr_mat", images, mimes));
            string outDir = Path.Combine(tempDir, "out");
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));

            Assert.Contains(message, err.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any(), "nothing may be written on failure");
        }
        finally
        {
            Console.SetError(oldErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ConvertGlbFmt_ArtBaseOutsideOut_FailsAndWritesNothing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb());
            string outDir = Path.Combine(tempDir, "out");

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--art-base", "../escape", "--textures"]));

            Assert.False(Directory.Exists(Path.Combine(tempDir, "escape")));
            Assert.False(Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertGlbSmd_TexturesFlag_WritesTheTexturesNamedByMaterials(bool withTexture)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            byte[] glb = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false, withTexture);
            string glbPath = Path.Combine(tempDir, "rig.glb");
            File.WriteAllBytes(glbPath, glb);
            string outDir = Path.Combine(tempDir, "out");

            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig", "--meta-base", "Metadata/Models/Mods/rig/"]));
            Assert.Empty(Directory.GetFiles(outDir, "*.dds", SearchOption.AllDirectories));
            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig", "--textures", "--art-base", "Art/Models/Mods/rig/"]));

            PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(GlbParser.Parse(glb), new PoeSmdMeshOptions
            {
                ArtBasePath = "Art/Models/Mods/rig",
                MetadataBasePath = "Metadata/Models/Mods/rig",
                ModelBaseName = "rig",
                ObjectBaseName = "rig",
            });
            string flat = Path.Combine(outDir, bundle.FlatNormalTexturePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(28u, DdsTextureConverter.Validate(File.ReadAllBytes(flat), File.ReadAllBytes(flat + ".header")).DxgiFormat);
            Assert.Equal(withTexture ? 2 : 1, Directory.GetFiles(outDir, "*.dds", SearchOption.AllDirectories).Length);
            if (withTexture)
            {
                string mat = Assert.Single(Directory.GetFiles(outDir, "*.mat", SearchOption.AllDirectories));
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(mat, Encoding.Unicode));
                string name = doc.RootElement.GetProperty("textures").EnumerateArray()
                    .Select(t => t.GetProperty("filename").GetString()!).Single(n => n.EndsWith("_dxt1.dds", StringComparison.Ordinal));
                string full = Path.Combine(outDir, name);
                Assert.Equal(71u, DdsTextureConverter.Validate(File.ReadAllBytes(full), File.ReadAllBytes(full + ".header")).DxgiFormat);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ConvertGlbFmt_TexturesFlag_WriteFailure_LeavesThePreviousOutput()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb());
            string outDir = Path.Combine(tempDir, "out");
            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));

            // Second run with other images, where one .dds path is now a folder: the write fails part-way.
            string[] dds = Directory.GetFiles(outDir, "*.dds", SearchOption.AllDirectories);
            string blocked = dds.OrderBy(p => p, StringComparer.Ordinal).Last();
            File.Delete(blocked);
            Directory.CreateDirectory(blocked);
            Dictionary<string, byte[]> before = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
            byte[] red = PureImageCodec.EncodePng(RgbaImage.CreateSolid(4, 4, 255, 0, 0, 255));
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb("pbr_mat", [red, red, red, red, red], null));
            Console.SetError(new StringWriter());

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));

            Dictionary<string, byte[]> after = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
            Assert.Equal(before.Keys.Order(), after.Keys.Order());
            Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));
            Assert.Empty(Directory.GetDirectories(outDir, ".lece-staging-*"));
        }
        finally
        {
            Console.SetError(oldErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("Art/a\nb.dds")]
    [InlineData("Art/a\rb.dds")]
    [InlineData("Art/a\tb.dds")]
    public void ResolveVirtualPath_RejectsManifestDelimiters(string path)
    {
        Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(Path.GetTempPath(), path));
    }

    [Fact]
    public void ConvertGlbFmt_LinkBelowOutputCannotRedirectWrites_AndRootAliasSharesLock()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        string target = Directory.CreateDirectory(Path.Combine(temp, "target")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(temp, "out")).FullName;
        string link = Path.Combine(output, "Art");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{link}\" \"{target}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })!;
                proc.WaitForExit();
                Assert.Equal(0, proc.ExitCode);
            }
            else
            {
                Directory.CreateSymbolicLink(link, target);
            }

            Assert.Equal(Program.StageLockPath(target), Program.StageLockPath(link));
            Assert.Equal(Program.StageLockPath(Path.Combine(target, "new")), Program.StageLockPath(Path.Combine(link, "new")));
            var error = Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(output, "Art/model.dds"));
            Assert.Contains("resolves outside", error.Message, StringComparison.Ordinal);
            string input = Path.Combine(temp, "model.glb");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb());
            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", output, "--textures"]));
            Assert.Empty(Directory.GetFileSystemEntries(target));
            Assert.False(Directory.Exists(Path.Combine(output, "Metadata")));
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }
            Directory.Delete(temp, recursive: true);
        }
    }

    [SymlinkFact]
    public void WriteVirtualPair_FileSymlinkBelowOutputCannotRedirectWrites()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        string target = Directory.CreateDirectory(Path.Combine(temp, "target")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(temp, "out")).FullName;
        try
        {
            string outside = Path.Combine(target, "other.header");
            File.WriteAllBytes(outside, [42]);
            File.CreateSymbolicLink(Path.Combine(output, "model.dds.header"), outside);
            var pair = DdsTextureConverter.ConvertFromRgba(RgbaImage.CreateSolid(1, 1, 0, 0, 0, 255), PoeDdsFormat.Rgba8);
            Assert.Throws<InvalidDataException>(() => Program.WriteVirtualPair(output, "model.dds", pair));
            Assert.False(File.Exists(Path.Combine(output, "model.dds")));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(outside));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private sealed class SymlinkFactAttribute : FactAttribute
    {
        private static readonly string? SkipReason = Probe();

        public SymlinkFactAttribute()
        {
            if (SkipReason is not null)
            {
                Skip = SkipReason;
            }
        }

        private static string? Probe()
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            string dir = Directory.CreateTempSubdirectory("lece-symlink-probe-").FullName;
            try
            {
                string target = Path.Combine(dir, "t");
                File.WriteAllBytes(target, []);
                File.CreateSymbolicLink(Path.Combine(dir, "l"), target);
                return null;
            }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070522))
            {
                return "Windows file symlink privilege (SeCreateSymbolicLinkPrivilege / Developer Mode) is unavailable.";
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void ResolveVirtualPath_FilesystemRootAndCaseRules()
    {
        string root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal(Path.Combine(root, "Art", "x.dds"), Program.ResolveVirtualPath(root, "Art/x.dds"));

        string outDir = Path.Combine(Path.GetTempPath(), "out");
        Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(outDir, "../x.dds"));
        Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(outDir, "../outer/x.dds"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(outDir, "x.dds"), Program.ResolveVirtualPath(outDir, "../OUT/x.dds"), ignoreCase: true);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(outDir, "../OUT/x.dds"));
        }
    }

    [Fact]
    public void PureImageCodec_PngWhoseDataInflatesPastItsSize_Throws()
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] payload) => PureImageCodec.WritePngChunk(ms, Encoding.ASCII.GetBytes(type), payload);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), 16);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), 16);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk("IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(new byte[16 << 20]); // 16 MB of zeros for a 16x16 image
            }

            Chunk("IDAT", z.ToArray());
        }

        Chunk("IEND", []);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.Decode(ms.ToArray(), ".png"));
        Assert.Contains("inflates past", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlbTextureWriter_AlphaModeDecidesTheAlbedoFormat()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_albedo.dds", "Art/m/flat-normal.dds", baseColor: 0) with { AlphaMode = "MASK" };

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds");

        DdsOutput albedo = r.Files.Single(f => f.Key == "Art/m/a_albedo.dds").Value;
        Assert.Equal(28u, DdsTextureConverter.Validate(albedo.DdsBytes, albedo.HeaderBytes).DxgiFormat);
    }

    [Fact]
    public void GlbTextureWriter_NonFiniteOrHugeFactors_PackLikeClampedOnes()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding sane = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/a_normal.dds", normalImage: 1, mrImage: 2) with { OcclusionImageIndex = 3 };
        PoeMaterialTextureBinding wild = sane with { NormalScale = float.PositiveInfinity, RoughnessFactor = 1e30f, OcclusionStrength = float.NaN };

        byte[] Packed(PoeMaterialTextureBinding b) =>
            GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds").Files.Single(f => f.Key == "Art/m/a_normal.dds").Value.DdsBytes;

        Assert.Equal(Packed(sane), Packed(wild));
        Assert.NotEqual(Packed(sane)[150], Packed(sane with { OcclusionStrength = 0 })[150]);
    }

    [Fact]
    public void GlbTextureWriter_PixelBudget_IsEnforcedBeforeDecoding()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(
            () => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds", maxTotalPixels: 3));
        Assert.Contains("pixels in total", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>A valid 16x16 IHDR, then a second IHDR claiming <paramref name="secondSize"/> square, then
    /// <paramref name="zerosMb"/> MB of deflated zeros.</summary>
    private static byte[] PngWithSecondIhdr(int secondSize, int zerosMb)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] payload) => PureImageCodec.WritePngChunk(ms, Encoding.ASCII.GetBytes(type), payload);

        byte[] Ihdr(int size)
        {
            byte[] h = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(0), size);
            BinaryPrimitives.WriteInt32BigEndian(h.AsSpan(4), size);
            h[8] = 8;
            h[9] = 6;
            return h;
        }

        Chunk("IHDR", Ihdr(16));
        Chunk("IHDR", Ihdr(secondSize));
        using (var z = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                byte[] block = new byte[1 << 20];
                for (int i = 0; i < zerosMb; i++)
                {
                    zlib.Write(block);
                }
            }

            Chunk("IDAT", z.ToArray());
        }

        Chunk("IEND", []);
        return ms.ToArray();
    }

    [Fact]
    public void PureImageCodec_PngWithSecondIhdr_ThrowsBeforeInflating()
    {
        byte[] png = PngWithSecondIhdr(46000, 64);
        long before = GC.GetAllocatedBytesForCurrentThread();

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.Decode(png, ".png"));

        Assert.Contains("first and only header chunk", ex.Message, StringComparison.Ordinal);
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 4 << 20, "nothing may be inflated");
    }

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData("image/webp")]
    [InlineData("image/ktx2")]
    [InlineData("image/svg+xml")]
    public void ConvertGlbFmt_TexturesFlag_NonPngImage_IsAWarningAndMissing(string mime)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            // Bytes that would be harmful if sniffed: they must never reach a decoder.
            byte[] mvg = "push graphic-context\nviewbox 0 0 1 1\npop graphic-context\n"u8.ToArray();
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb("pbr_mat", [mvg, null, null, null, null], [mime, null, null, null, null]));
            string outDir = Path.Combine(tempDir, "out");
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));

            Assert.Contains("PNG only", err.ToString(), StringComparison.Ordinal);
            Assert.Contains("no usable embedded image", err.ToString(), StringComparison.Ordinal);
            Assert.Equal(4, Directory.GetFiles(outDir, "*.dds", SearchOption.AllDirectories).Length);
        }
        finally
        {
            Console.SetError(oldErr);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void GlbTextureWriter_PixelBudget_CountsPackResizesAndOutputs()
    {
        byte[] small = PureImageCodec.EncodePng(RgbaImage.CreateSolid(4, 4, 128, 128, 255, 255));
        byte[] large = PureImageCodec.EncodePng(RgbaImage.CreateSolid(64, 64, 255, 255, 255, 255));
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("pbr_mat", [small, large, null, null, null], null));
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/a_normal.dds", normalImage: 0) with { OcclusionImageIndex = 1 };
        // Two 64px mip chains of 5461 pixels, plus header allowance.
        const long need = 16 + 4096 + (2 * 4096) + (2 * 5461) + 2048;

        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds", maxTotalPixels: need - 1));
        Assert.Contains(GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds", maxTotalPixels: need).Files, f => f.Key == "Art/m/a_normal.dds");
    }

    [Fact]
    public void GlbTextureWriter_PathMissingForOneMaterial_IsBuiltForALaterOne()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding first = Binding("Art/m/a.mat", "Art/m/shared_dxt1.dds", "Art/m/flat-normal.dds");
        PoeMaterialTextureBinding second = Binding("Art/m/b.mat", "Art/m/shared_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, [first, second], "Art/m/flat-normal.dds");

        Assert.Contains(r.Files, f => f.Key == "Art/m/shared_dxt1.dds");
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void ConvertGlbFmt_TexturesFlag_ReadOnlyExistingFile_PreservesPermissionsAndLeavesNoStage()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb());
            string outDir = Path.Combine(tempDir, "out");
            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));
            string target = Directory.GetFiles(outDir, "*.dds", SearchOption.AllDirectories).Order(StringComparer.Ordinal).First();
            byte[] old = File.ReadAllBytes(target);
            File.SetAttributes(target, FileAttributes.ReadOnly);
            byte[] red = PureImageCodec.EncodePng(RgbaImage.CreateSolid(4, 4, 255, 0, 0, 255));
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb("pbr_mat", [red, red, red, red, red], null));

            int result = Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]);
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(2, result);
                Assert.Equal(old, File.ReadAllBytes(target));
                Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly));
            }
            else
            {
                Assert.Equal(0, result);
                Assert.NotEqual(old, File.ReadAllBytes(target));
            }

            Assert.Empty(Directory.GetDirectories(outDir, ".lece-staging-*"));
        }
        finally
        {
            foreach (string f in Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConvertGlbSmd_TexturesFlag_WarnsAboutAStaleUnderscoreFlatNormal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "rig.glb");
            File.WriteAllBytes(glbPath, Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false));
            string outDir = Path.Combine(tempDir, "out");
            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig", "--textures"]));
            string flat = Directory.GetFiles(outDir, "*_flat-normal.dds", SearchOption.AllDirectories).Single();
            File.WriteAllBytes(flat.Replace("_flat-normal.dds", "_flat_normal.dds", StringComparison.Ordinal), [0]);
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig", "--textures"]));

            Assert.Contains("_flat_normal.dds' is from an older conversion", err.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ConvertGlbSmd_WithoutTextures_StillWarnsAboutAStaleUnderscoreFlatNormal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "rig.glb");
            File.WriteAllBytes(glbPath, Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false));
            string outDir = Path.Combine(tempDir, "out");
            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig"]));
            string mat = Directory.GetFiles(outDir, "*.mat", SearchOption.AllDirectories).First();
            string old = Path.Combine(Path.GetDirectoryName(mat)!, "rig_flat_normal.dds");
            File.WriteAllBytes(old, [0]);
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", outDir, "--name", "rig"]));

            Assert.Contains("rig_flat_normal.dds' is from an older conversion", err.ToString(), StringComparison.Ordinal);
            Assert.Contains("rig_flat-normal.dds", err.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteAllOrNothing_FailureInTheMovePhase_PutsBackTheFilesItReplaced()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string a = Path.Combine(tempDir, "a.bin");
            File.WriteAllBytes(a, [1, 2, 3]);
            string blocker = Path.Combine(tempDir, "blocker");
            File.WriteAllBytes(blocker, [9]);
            // The second target's parent is a regular file, so creating its folder fails after a.bin was swapped.
            string b = Path.Combine(blocker, "b.bin");

            Assert.ThrowsAny<IOException>(() => Program.WriteAllOrNothing(tempDir, [(a, [7, 7]), (b, [8])]));

            Assert.Equal([1, 2, 3], File.ReadAllBytes(a));
            Assert.Equal([9], File.ReadAllBytes(blocker));
            Assert.Empty(Directory.GetDirectories(tempDir, ".lece-staging-*"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteAllOrNothing_StagingManifest_MapsEachBackupToItsPath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var writes = new ManifestSpy(tempDir, [(Path.Combine(tempDir, "Art", "a.dds"), [1]), (Path.Combine(tempDir, "b.dds"), [2])]);

            Program.WriteAllOrNothing(tempDir, writes);

            Assert.Equal([$"old-0\t{Path.Combine("Art", "a.dds")}", "old-1\tb.dds"], Assert.IsType<string[]>(writes.Manifest));
            Assert.Empty(Directory.GetDirectories(tempDir, ".lece-staging-*"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteAllOrNothing_InaccessibleLockIsNotReportedAsContention()
    {
        string output = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Program.StageLockPath(output);
        Directory.CreateDirectory(path);
        try
        {
            var error = Assert.Throws<UnauthorizedAccessException>(() => Program.WriteAllOrNothing(output, []));
            Assert.Contains(path, error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally
        {
            Directory.Delete(path);
        }
    }

    [Fact]
    public void WriteAllOrNothing_WhileAnotherRunHoldsTheFolder_FailsAndWritesNothing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string lockPath = Program.StageLockPath(tempDir);
            Assert.False(lockPath.StartsWith(tempDir, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(lockPath, Program.StageLockPath(tempDir + Path.DirectorySeparatorChar));
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Assert.Throws<IOException>(() => Program.WriteAllOrNothing(tempDir, [(Path.Combine(tempDir, "a.dds"), [1])]));
                Assert.Contains("Another conversion", ex.Message, StringComparison.Ordinal);
            }

            Assert.Empty(Directory.GetFileSystemEntries(tempDir));

            // Once it is released the write goes through; the lock file is never in the output, and stays in temp
            // (deleting it on close would let two later runs lock two different files on Linux).
            Program.WriteAllOrNothing(tempDir, [(Path.Combine(tempDir, "a.dds"), [1])]);
            Assert.Equal([Path.Combine(tempDir, "a.dds")], Directory.GetFileSystemEntries(tempDir));
            Assert.True(File.Exists(lockPath));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    // Reads the staging manifest the moment the move phase asks for a target, as a killed run would leave it.
    private sealed class ManifestSpy(string root, (string Full, byte[] Data)[] items) : IReadOnlyList<(string Full, byte[] Data)>
    {
        public string[]? Manifest { get; private set; }

        public int Count => items.Length;

        public (string Full, byte[] Data) this[int index]
        {
            get
            {
                string? m = Directory.GetDirectories(root, ".lece-staging-*")
                    .Select(d => Path.Combine(d, Program.StageManifestName)).FirstOrDefault(File.Exists);
                if (m is not null && Manifest is null)
                {
                    Manifest = File.ReadAllLines(m);
                }

                return items[index];
            }
        }

        public IEnumerator<(string Full, byte[] Data)> GetEnumerator() => ((IEnumerable<(string Full, byte[] Data)>)items).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void GlbTextureWriter_PackOfVeryDifferentShapes_IsRefusedBeforeResizing()
    {
        byte[] wide = PureImageCodec.EncodePng(RgbaImage.CreateSolid(8192, 1, 128, 128, 255, 255));
        byte[] tall = PureImageCodec.EncodePng(RgbaImage.CreateSolid(1, 8192, 255, 255, 255, 255));
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("pbr_mat", [wide, tall, null, null, null], null));
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/a_normal.dds", normalImage: 0) with { OcclusionImageIndex = 1 };

        var ex = Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds"));

        Assert.Contains("differ too much in shape", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(6, 1)]
    [InlineData(2, 4)]
    [InlineData(3, 16)]
    [InlineData(4, 2)]
    public void PureImageCodec_BitDepthNotAllowedForColorType_IsRejected(byte colorType, byte bitDepth)
    {
        byte[] png = PureImageCodec.EncodePng(RgbaImage.CreateSolid(1, 1, 1, 2, 3, 255));
        png[24] = bitDepth;
        png[25] = colorType;
        using var stream = new MemoryStream(png) { Position = 8 };
        PureImageCodec.WritePngChunk(stream, "IHDR"u8, png.AsSpan(16, 13));

        var ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(png));

        Assert.Contains("bit depth", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PureImageCodec_HugeHeaderWithNoData_ThrowsWithoutAllocatingTheImage(byte interlace)
    {
        // 20000x20000 RGBA promises 1.6 GB of pixels; the IDAT holds an empty zlib stream.
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] payload) => PureImageCodec.WritePngChunk(png, Encoding.ASCII.GetBytes(type), payload);

        byte[] ihdr = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr, 20000);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), 20000);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[12] = interlace;
        Chunk("IHDR", ihdr);
        Chunk("IDAT", [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01]);
        Chunk("IEND", []);
        byte[] data = png.ToArray();

        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(data));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("truncated", ex.Message, StringComparison.Ordinal);
        Assert.True(allocated < 64L * 1024 * 1024, $"allocated {allocated} bytes");
    }

    [Theory]
    [InlineData("PLTE")]
    [InlineData("tRNS")]
    [InlineData("IDAT")]
    public void GlbTextureWriter_LargeChunksAreBounded(string type)
    {
        byte[] png = PureImageCodec.EncodePng(RgbaImage.CreateSolid(1, 1, 0, 0, 0, 255));
        using var chunk = new MemoryStream();
        int length = type switch { "PLTE" => 771, "tRNS" => 257, _ => 1024 * 1024 };
        PureImageCodec.WritePngChunk(chunk, Encoding.ASCII.GetBytes(type), new byte[length]);
        byte[] data = [.. png[..33], .. chunk.ToArray(), .. png[33..]];
        if (type != "IDAT")
        {
            Assert.Contains($"Invalid or duplicate PNG {type} chunk", Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(data)).Message);
            return;
        }

        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb()) with { Images = [new GlbImage("image/png", data)] };
        var b = Binding("a.mat", "a.dds", "flat.dds", baseColor: 0);
        Assert.Contains("pixels in total", Assert.Throws<InvalidDataException>(() =>
            GlbTextureWriter.BuildMaterialTextures(scene, [b], "flat.dds", maxTotalPixels: 100_000)).Message);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 64)]
    public void GlbTextureWriter_PackedMipsDoNotWeightNormalsByRoughness(int factor, int expected)
    {
        var normal = RgbaImage.CreateSolid(2, 2, 128, 128, 255, 255);
        normal.Pixels[0] = 192;
        var mr = RgbaImage.CreateSolid(2, 2, 0, 0, 0, 255);
        mr.Pixels[1] = 255;
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("a", [PureImageCodec.EncodePng(normal), PureImageCodec.EncodePng(mr), null, null, null], null));
        var b = Binding("a.mat", "a.dds", "n.dds", normalImage: 0, mrImage: 1) with { RoughnessFactor = factor };
        var output = Assert.Single(GlbTextureWriter.BuildMaterialTextures(scene, [b], "flat.dds").Files).Value;
        Assert.Equal(new byte[] { 144, 128, 255, (byte)expected }, output.DdsBytes[^4..]);
    }

    [Fact]
    public void GlbTextureWriter_PartialPackWarnsOnceAboutExternalNormal()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        scene = scene with { Images = [new GlbImage("image/png", []), scene.Images[1]] };
        var b = Binding("a.mat", "a.dds", "n.dds", baseColor: 1, normalImage: 0, mrImage: 1);
        var result = GlbTextureWriter.BuildMaterialTextures(scene, [b], "flat.dds");
        Assert.Equal(2, result.Files.Count);
        Assert.Contains("#0", Assert.Single(result.Warnings));
    }

    [Fact]
    public void GlbTextureWriter_MimeTypeWithControlCharacters_IsPrintedSafely()
    {
        // A JSON-escaped "\n\u001b" in the GLB parses to these characters.
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb()) with { Images = [new GlbImage("image/x\n\u001b[31mOK", [1, 2, 3])] };
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);

        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds");

        string warning = Assert.Single(r.Warnings);
        Assert.DoesNotContain(warning, char.IsControl);
        Assert.Contains("image/x??", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(long.MinValue)]
    public void GlbTextureWriter_NegativeBudget_IsRejected(long budget)
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        Assert.Throws<ArgumentOutOfRangeException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [], "Art/m/flat-normal.dds", budget));
    }

    [Fact]
    public void GlbTextureWriter_NullBindingOrAlphaMode()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0) with { AlphaMode = null! };

        Assert.Throws<ArgumentNullException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [null!], "Art/m/flat-normal.dds"));
        Assert.ThrowsAny<ArgumentException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b with { AlbedoPath = null! }], "Art/m/flat-normal.dds"));
        Assert.ThrowsAny<ArgumentException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b with { NormalPath = "" }], "Art/m/flat-normal.dds"));
        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds");
        Assert.Contains(r.Files, f => f.Key == "Art/m/a_dxt1.dds" && DdsTextureConverter.Validate(f.Value.DdsBytes, f.Value.HeaderBytes).DxgiFormat == 71u);

        GlbTextureSet noData = GlbTextureWriter.BuildMaterialTextures(scene with { Images = [new GlbImage("image/png", null!)] }, [b], "Art/m/flat-normal.dds");
        Assert.Contains("Art/m/a_dxt1.dds", noData.Missing);
    }

    [Fact]
    public void GlbTextureWriter_PixelBudget_ChargesTheDecodersWorkingSet()
    {
        // A 4096x4096 RGBA 16-bit PNG: 16.8M pixels, but the decoder may hold 2 x 134 MB of inflated rows (67M "pixels").
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, 4096);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), 4096);
        ihdr[8] = 16;
        ihdr[9] = 6;
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach ((string type, byte[] payload) in new[] { ("IHDR", ihdr), ("IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 }), ("IEND", []) })
        {
            PureImageCodec.WritePngChunk(png, Encoding.ASCII.GetBytes(type), payload);
        }

        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb()) with { Images = [new GlbImage("image/png", png.ToArray())] };
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);

        // Above the image's own pixels (x2 for 16 bit) but below the decoder's peak: refused before decoding.
        var refused = Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds", maxTotalPixels: 40_000_000));
        Assert.Contains("pixels in total", refused.Message, StringComparison.Ordinal);

        // With room for the peak it decodes (and fails only because the data is missing).
        var decoded = Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds", maxTotalPixels: 70_000_000));
        Assert.Contains("could not be decoded", decoded.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x7FFFFFF8u)]
    [InlineData(0xFFFFFFF0u)]
    public void PureImageCodec_ChunkLengthPastEnd_ThrowsInvalidData(uint length)
    {
        byte[] png = PureImageCodec.EncodePng(RgbaImage.CreateSolid(1, 1, 1, 2, 3, 255));
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(33), length); // the chunk right after the IHDR

        var ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(png));

        Assert.Contains("Truncated PNG chunk", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlbToPoeMeshConverter_MaterialNamedFlatWithItsOwnNormal_GetsItsOwnNormalPath()
    {
        // The pet converter keeps the "_flat_normal" name, so a material "flat" with a normal map would collide with it.
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("flat", null, null, plainSecondMaterial: true));

        PoePetAssetBundle bundle = GlbToPoeMeshConverter.Convert(scene, new PoePetMeshOptions());

        PoeMaterialTextureBinding flat = bundle.MaterialBindings!.First(b => b.MaterialPath.EndsWith("_flat.mat", StringComparison.Ordinal));
        Assert.EndsWith("_flat_own-normal.dds", flat.NormalPath, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => Program.ValidateMaxwellTextures(bundle));
        Assert.Contains(bundle.MaterialBindings!, b => b.NormalPath == bundle.FlatNormalTexturePath);
        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, bundle.MaterialBindings!, bundle.FlatNormalTexturePath);
        Assert.Contains(r.Files, f => f.Key == flat.NormalPath);
        Assert.Contains(r.Files, f => f.Key == bundle.FlatNormalTexturePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConvertGlbFmt_CollidingFlatNamesFailInBothOrders(bool plainFirst)
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("Flat", null, null, plainSecondMaterial: true, collidePlainFirst: plainFirst));
        Assert.Contains("Different materials", Assert.Throws<InvalidDataException>(() =>
            GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions())).Message);
    }

    [Fact]
    public void ConvertGlbFmt_MaterialNamedFlatBesideAPlainOne_IsNotCalledStale()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb("Flat", null, null, plainSecondMaterial: true));
            string withTex = Path.Combine(tempDir, "tex");
            string plain = Path.Combine(tempDir, "plain");
            string own = "Art/Models/Mods/relic/textures/relic_flat_normal.dds";
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", withTex, "--name", "relic", "--textures"]));
            // Without --textures, after the user has added the material's own normal by hand.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(plain, own))!);
            File.WriteAllBytes(Path.Combine(plain, own), [1]);
            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", plain, "--name", "relic"]));

            Assert.DoesNotContain("older conversion", err.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(withTex, own)));
            Assert.True(File.Exists(Path.Combine(withTex, "Art/Models/Mods/relic/textures/relic_flat-normal.dds")));
            Assert.True(File.Exists(Path.Combine(plain, own)));
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PureImageCodec_RowBitsPastInt_ThrowsBeforeInflating()
    {
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, 134217730);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), 1);
        ihdr[8] = 8;
        ihdr[9] = 6;
        byte[] data = HeaderOnlyPng(ihdr);

        long before = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(data));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Contains("too large", ex.Message, StringComparison.Ordinal);
        Assert.True(allocated < 64L * 1024 * 1024, $"allocated {allocated} bytes");
    }

    [Fact]
    public void GlbTextureWriter_MaxSize16BitImage_FitsTheDefaultBudget_AndBadDepthIsNamed()
    {
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, GlbTextureWriter.MaxImageDimension);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), GlbTextureWriter.MaxImageDimension);
        ihdr[8] = 16;
        ihdr[9] = 6;
        PoeMaterialTextureBinding b = Binding("Art/m/a.mat", "Art/m/a_dxt1.dds", "Art/m/flat-normal.dds", baseColor: 0);
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb()) with { Images = [new GlbImage("image/png", HeaderOnlyPng(ihdr))] };

        // Within the default budget, so it reaches the decoder (which finds no data).
        var truncated = Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds"));
        Assert.Contains("truncated", truncated.Message, StringComparison.Ordinal);

        ihdr[8] = 200;
        scene = scene with { Images = [new GlbImage("image/png", HeaderOnlyPng(ihdr))] };
        var depth = Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b], "Art/m/flat-normal.dds"));
        Assert.Contains("Unsupported PNG bit depth 200", depth.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlbTextureWriter_ManyImagelessMaterials_AreListedQuickly()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        PoeMaterialTextureBinding[] bindings = [.. Enumerable.Range(0, 20000)
            .Select(i => Binding($"Art/m/{i}.mat", $"Art/m/{i}_dxt1.dds", "Art/m/flat-normal.dds"))];

        var sw = System.Diagnostics.Stopwatch.StartNew();
        GlbTextureSet r = GlbTextureWriter.BuildMaterialTextures(scene, bindings, "Art/m/flat-normal.dds");

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
        Assert.Equal(20000, r.Missing.Count);
    }

    /// <summary>A PNG of this IHDR with an empty zlib stream as its only IDAT.</summary>
    [Theory]
    [InlineData(1, 1, 8)]
    [InlineData(7, 7, 8)]
    [InlineData(9, 3, 8)]
    [InlineData(8192, 1, 16)]
    public void PureImageCodec_Adam7Png_DecodesLikeTheSameImageNotInterlaced(int width, int height, int depth)
    {
        byte[] raw = [.. Enumerable.Range(0, width * height * depth / 2).Select(i => (byte)(i * 31 + 7))];

        RgbaImage plain = PureImageCodec.DecodePng(RgbaPng(width, height, depth, raw, interlaced: false));
        RgbaImage adam7 = PureImageCodec.DecodePng(RgbaPng(width, height, depth, raw, interlaced: true));

        Assert.Equal((width, height), (adam7.Width, adam7.Height));
        Assert.Equal(plain.Pixels, adam7.Pixels);
    }

    [Fact]
    public void PureImageCodec_Adam7PngCutShort_ThrowsInvalidData()
    {
        byte[] raw = [.. Enumerable.Range(0, 9 * 3 * 4).Select(i => (byte)i)];

        var ex = Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(RgbaPng(9, 3, 8, raw, interlaced: true, cut: 1)));

        Assert.Contains("PNG image data is truncated", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConvertGlbFmt_OwnNormalsOnly_StillWarnsAboutAnOldUnderscoreFlatNormal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "relic.glb");
            File.WriteAllBytes(glbPath, BuildSyntheticPbrGlb()); // its one material has its own normal map
            string outDir = Path.Combine(tempDir, "out");
            string old = Path.Combine(outDir, "Art", "Models", "Mods", "relic", "textures", "relic_flat_normal.dds");
            Directory.CreateDirectory(Path.GetDirectoryName(old)!);
            File.WriteAllBytes(old, [0]);
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", glbPath, "--out", outDir, "--name", "relic", "--textures"]));

            Assert.Contains("relic_flat_normal.dds' is from an older conversion; no new .mat names a flat normal", err.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WriteAllOrNothing_FailingRunIntoNewNestedOut_LeavesNoNewFolders()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string outDir = Path.Combine(tempDir, "new1", "new2", "out");
            // The second file's folder would be the first file, so the run fails after creating the output folders.
            string a = Path.Combine(outDir, "a.dds");

            Assert.ThrowsAny<IOException>(() => Program.WriteAllOrNothing(outDir, [(a, [1]), (Path.Combine(a, "x"), [2])]));

            Assert.Empty(Directory.GetFileSystemEntries(tempDir));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>An RGBA (colour type 6) PNG at 8 or 16 bits per channel from raw samples, filter 0 on every row;
    /// <paramref name="cut"/> drops that many bytes from the end of the image data.</summary>
    private static byte[] RgbaPng(int w, int h, int depth, byte[] raw, bool interlaced, int cut = 0)
    {
        int bpp = 4 * depth / 8;
        var scan = new MemoryStream();
        void Rows(int x0, int y0, int dx, int dy)
        {
            if (x0 >= w)
            {
                return; // an empty pass has no rows at all
            }

            for (int y = y0; y < h; y += dy)
            {
                scan.WriteByte(0);
                for (int x = x0; x < w; x += dx)
                {
                    scan.Write(raw, ((y * w) + x) * bpp, bpp);
                }
            }
        }

        if (interlaced)
        {
            int[] x0 = [0, 4, 0, 2, 0, 1, 0], y0 = [0, 0, 4, 0, 2, 0, 1], dx = [8, 8, 4, 4, 2, 2, 1], dy = [8, 8, 8, 4, 4, 2, 2];
            for (int p = 0; p < 7; p++)
            {
                Rows(x0[p], y0[p], dx[p], dy[p]);
            }
        }
        else
        {
            Rows(0, 0, 1, 1);
        }

        byte[] data = scan.ToArray();
        var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        void Chunk(string type, byte[] payload) => PureImageCodec.WritePngChunk(ms, Encoding.ASCII.GetBytes(type), payload);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), w);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), h);
        ihdr[8] = (byte)depth;
        ihdr[9] = 6;
        ihdr[12] = (byte)(interlaced ? 1 : 0);
        Chunk("IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zlib = new System.IO.Compression.ZLibStream(z, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(data, 0, data.Length - cut);
            }

            Chunk("IDAT", z.ToArray());
        }

        Chunk("IEND", []);
        return ms.ToArray();
    }

    [Fact]
    public void GlbParser_ExternalImageDoesNotAliasBinRange()
    {
        var scene = GlbParser.Parse(BuildSyntheticPbrGlb("mixed", null, null, externalImages: true));
        Assert.NotEmpty(scene.Images[0].Data);
        Assert.Empty(scene.Images[1].Data);
        Assert.Empty(scene.Images[2].Data);
        Assert.Empty(scene.Images[3].Data);
        var b = Binding("a.mat", "a.dds", "n.dds", baseColor: 0, normalImage: 1);
        var textures = GlbTextureWriter.BuildMaterialTextures(scene, [b], "flat.dds");
        Assert.Contains("BIN bufferView", Assert.Single(textures.Warnings));
        Assert.Equal("n.dds", Assert.Single(textures.Missing));
    }

    [Fact]
    public void GlbToFmt_FiniteSpanCannotOverflowVerticalPosition()
    {
        var scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        scene.Primitives[0].Positions[0] = new(0, float.MaxValue, 0);
        Assert.Throws<InvalidDataException>(() => GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions { TargetLongestHorizontalSpan = 300 }));
    }

    [Theory]
    [InlineData(3, 1)]
    [InlineData(1, 3)]
    public void PackedMip_CoversOddEdges(int width, int height)
    {
        var image = RgbaImage.CreateSolid(width, height, 128, 128, 255, 0);
        image.Pixels[^1] = 255;
        var dds = DdsTextureConverter.ConvertFromRgba(image, PoeDdsFormat.Rgba8, true, weightByAlpha: false);
        Assert.Equal(85, dds.DdsBytes[^1]);
    }

    [Fact]
    public void OverlayDds_RejectsUnixNamesThatWouldBecomeTraversal()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string art = Directory.CreateDirectory(Path.Combine(root.FullName, "Art")).FullName;
            File.WriteAllBytes(Path.Combine(art, @"..\Art"), []);
            Assert.Throws<InvalidDataException>(() => Program.EnumerateOverlayDds(root.FullName).ToArray());
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void VirtualPair_HeaderDirectoryDoesNotReplaceExistingDds()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string dds = Path.Combine(root.FullName, "model.dds");
            File.WriteAllBytes(dds, [42]);
            Directory.CreateDirectory(dds + ".header");
            var pair = DdsTextureConverter.ConvertFromRgba(RgbaImage.CreateSolid(1, 1, 0, 0, 0, 255), PoeDdsFormat.Rgba8);
            Assert.ThrowsAny<IOException>(() => Program.WriteVirtualPair(root.FullName, "model.dds", pair));
            Assert.Equal(new byte[] { 42 }, File.ReadAllBytes(dds));
        }
        finally
        {
            root.Delete(true);
        }
    }

    private sealed class ClosedPipe : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("closed pipe");
    }

    [Fact]
    public void ConvertGlbFmt_ClosedPipesDoNotChangeCommitOrLeaveALock()
    {
        var root = Directory.CreateTempSubdirectory();
        TextWriter stdout = Console.Out;
        TextWriter stderr = Console.Error;
        using var pipe = new ClosedPipe();
        try
        {
            string input = Path.Combine(root.FullName, "relic.glb");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb());
            Directory.CreateDirectory(Path.Combine(root.FullName, ".lece-staging-stale"));
            Console.SetOut(pipe);
            Console.SetError(pipe);
            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", input, "--out", root.FullName, "--textures"]));
            Assert.NotEmpty(Directory.GetFiles(root.FullName, "*.dds", SearchOption.AllDirectories));
            using var held = File.Open(Program.StageLockPath(root.FullName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            root.Delete(true);
        }
    }

    [Fact]
    public void GlbParser_OmittedMaterialUsesDefaultAndBadReferencesFail()
    {
        byte[] glb = BuildSyntheticPbrGlb("Default", null, null, plainSecondMaterial: true);
        int i = glb.AsSpan().LastIndexOf("\"material\": 1"u8);
        glb[i + 1] = (byte)'x';
        GlbScene scene = GlbParser.Parse(glb);
        Assert.Null(scene.Materials[scene.Primitives[1].MaterialIndex].BaseColorImageIndex);
        Assert.Equal(2, GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions()).MaterialBindings!.Count);
        glb[i + 1] = (byte)'m';
        glb[i + 12] = (byte)'9';
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
        glb = BuildSyntheticPbrGlb();
        i = glb.AsSpan().IndexOf("\"source\": 0"u8);
        glb[i + 9] = (byte)'-';
        glb[i + 10] = (byte)'1';
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
    }

    [Theory]
    [InlineData("\"byteLength\": 36", "\"byteLength\": 32")]
    [InlineData("\"count\": 3, \"type\": \"VEC3\"", "\"count\": 2, \"type\": \"VEC3\"")]
    [InlineData("\"byteLength\": 48 }", "\"byteLength\": 44 }")] // weights view too short
    [InlineData("\"byteLength\": 192 }", "\"byteLength\": 128 }")] // inverse bind matrices view too short
    [InlineData("\"byteLength\": 192 }", "\"byteLength\": 999 }")] // view runs past the BIN chunk
    [InlineData("\"byteLength\": 32 }", "\"byteLength\": 28 }")] // animation output view too short
    public void GlbParser_InvalidRiggedGeometryFailsBeforeConversion(string before, string after)
    {
        byte[] glb = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(false);
        int i = glb.AsSpan().IndexOf(Encoding.ASCII.GetBytes(before));
        Assert.True(i > 0);
        Encoding.ASCII.GetBytes(after, glb.AsSpan(i));
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
    }

    [Theory]
    [InlineData("\"baseColorTexture\": { \"index\": 0 }", "\"baseColorTexture\": { \"index\": 0, \"texCoord\": 1 }", "TEXCOORD_1+")]
    [InlineData("\"baseColorTexture\": { \"index\": 0 }", "\"baseColorTexture\": { \"index\": 0, \"extensions\": { \"KHR_texture_transform\": { \"scale\": [2, 2] } } }", "KHR_texture_transform")]
    [InlineData("\"baseColorTexture\": { \"index\": 0 }", "\"baseColorFactor\": [1, 0.5, 1, 1], \"baseColorTexture\": { \"index\": 0 }", "baseColorFactor")]
    [InlineData("\"emissiveTexture\"", "\"unusedTexture\"", "emissiveFactor but no emissive map")]
    public void GlbTextureWriter_WarnsAboutMappingAndFactorItDoesNotApply(string before, string after, string expected)
    {
        GlbScene scene = GlbParser.Parse(ReplaceGlbJson(BuildSyntheticPbrGlb(), before, after));
        var bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions());
        var output = GlbTextureWriter.BuildMaterialTextures(scene, bundle.MaterialBindings!, bundle.FlatNormalTexturePath);

        Assert.Contains(expected, Assert.Single(output.Warnings));
        Assert.Empty(output.Missing);
    }

    [Fact]
    public void GlbTextureWriter_FloatTexCoordZeroIsNotAnotherUvSet()
    {
        GlbScene scene = GlbParser.Parse(ReplaceGlbJson(BuildSyntheticPbrGlb(), "\"baseColorTexture\": { \"index\": 0 }", "\"baseColorTexture\": { \"index\": 0, \"texCoord\": 0.0 }"));
        var bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions());
        Assert.Empty(GlbTextureWriter.BuildMaterialTextures(scene, bundle.MaterialBindings!, bundle.FlatNormalTexturePath).Warnings);
    }

    [Theory]
    [InlineData("[ { \"name\": \"root\", \"mesh\": 0, \"children\": [1] }, { \"children\": [2] }, { \"children\": [1] } ]")] // 1 <-> 2
    [InlineData("[ { \"name\": \"root\", \"mesh\": 0, \"children\": [0] } ]")] // own child
    [InlineData("[ { \"name\": \"root\", \"mesh\": 0, \"children\": [2] }, { \"children\": [2] }, { } ]")] // two parents
    [InlineData("[ { \"name\": \"root\", \"mesh\": 0, \"children\": [7] } ]")] // no such node
    [InlineData("[ { \"name\": \"root\", \"mesh\": 0 }, { \"children\": [2] }, { \"children\": [1] } ]")] // cycle no root reaches
    public void GlbParser_RejectsNodeGraphsThatAreNotTrees(string nodes)
    {
        byte[] glb = ReplaceGlbJson(BuildSyntheticPbrGlb(), "[ { \"name\": \"root\", \"mesh\": 0 } ]", nodes);
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
    }

    [Fact]
    public void GlbParser_DeepNodeChainParsesWithoutRecursion()
    {
        const int depth = 200_000;
        var nodes = new StringBuilder("[ { \"name\": \"root\", \"mesh\": 0, \"children\": [1] }");
        for (int i = 1; i < depth; i++)
        {
            nodes.Append(i + 1 < depth ? $", {{ \"children\": [{i + 1}] }}" : ", { }");
        }

        GlbScene scene = GlbParser.Parse(ReplaceGlbJson(BuildSyntheticPbrGlb(), "[ { \"name\": \"root\", \"mesh\": 0 } ]", nodes.Append(" ]").ToString()));
        Assert.Equal(depth, scene.Nodes!.Count);
    }

    [Fact]
    public void GlbParser_RejectsNonFiniteUv()
    {
        // TEXCOORD_0 reads the position bytes as three VEC2; the first float then becomes NaN.
        byte[] glb = ReplaceGlbJson(BuildSyntheticPbrGlb(), "\"count\": 3, \"type\": \"SCALAR\" }", "\"count\": 3, \"type\": \"SCALAR\" }, { \"bufferView\": 0, \"componentType\": 5126, \"count\": 3, \"type\": \"VEC2\" }");
        glb = ReplaceGlbJson(glb, "{ \"POSITION\": 0 }", "{ \"POSITION\": 0, \"TEXCOORD_0\": 2 }");
        GlbParser.Parse(glb);
        int bin = 20 + BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12)) + 8;
        BinaryPrimitives.WriteSingleLittleEndian(glb.AsSpan(bin), float.NaN);
        Assert.Contains("non-finite UV", Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb)).Message);
    }

    [Fact]
    public void DecodePng_IgnoresBytesAfterIendAndDamagedUnreadChunks()
    {
        var image = RgbaImage.CreateSolid(2, 2, 10, 20, 30, 255);
        byte[] png = PureImageCodec.EncodePng(image);
        Assert.Equal(image.Pixels, PureImageCodec.DecodePng([.. png, (byte)'\n']).Pixels);

        var withText = new MemoryStream();
        withText.Write(png.AsSpan(0, 33)); // signature + IHDR
        PureImageCodec.WritePngChunk(withText, "tEXt"u8.ToArray(), "k\0v"u8.ToArray());
        int crc = (int)withText.Length - 1;
        withText.Write(png.AsSpan(33));
        byte[] damaged = withText.ToArray();
        damaged[crc] ^= 1;
        Assert.Equal(image.Pixels, PureImageCodec.DecodePng(damaged).Pixels);
    }

    [Theory]
    [InlineData("--format", "bc1", "--format", "rgba8")]
    [InlineData("--mips", "--mips")]
    [InlineData("--out")]
    public void RepeatedOrValuelessOptions_AreRejectedForEveryCommand(params string[] extra)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(root.FullName, "a.png");
            File.WriteAllBytes(input, PureImageCodec.EncodePng(RgbaImage.CreateSolid(4, 4, 1, 2, 3, 255)));
            string[] args = extra.Length == 1
                ? ["convert-dds", "--in", input, .. extra]
                : ["convert-dds", "--in", input, "--out", Path.Combine(root.FullName, "a.dds"), .. extra];
            Assert.NotEqual(0, Program.Main(args));
            Assert.Single(root.GetFileSystemInfos());
        }
        finally
        {
            root.Delete(true);
        }
    }

    private static byte[] ReplaceGlbJson(byte[] glb, string before, string after)
    {
        int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
        string json = Encoding.UTF8.GetString(glb, 20, jsonLength);
        Assert.Contains(before, json);
        byte[] newJson = Encoding.UTF8.GetBytes(json.Replace(before, after));
        newJson = [.. newJson, .. Enumerable.Repeat((byte)' ', (4 - newJson.Length % 4) % 4)];
        byte[] patched = [.. glb.AsSpan(0, 20), .. newJson, .. glb.AsSpan(20 + jsonLength)];
        BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(8), patched.Length);
        BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(12), newJson.Length);
        return patched;
    }

    [Fact]
    public void GlbParser_ExtensionOnlyWebpReportsSkippedImage()
    {
        var scene = GlbParser.Parse(BuildSyntheticPbrGlb("webp", null,
            ["image/png", "image/webp", "image/png", "image/png", "image/png"], webpNormal: true));
        var bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions());
        var output = GlbTextureWriter.BuildMaterialTextures(scene, bundle.MaterialBindings!, bundle.FlatNormalTexturePath);
        Assert.Contains("image/webp", Assert.Single(output.Warnings));
        Assert.Empty(output.Missing);
    }

    [Fact]
    public void GlbParser_SharedViewsReuseImageBytesAndInvalidViewsFail()
    {
        byte[] glb = BuildSyntheticPbrGlb();
        int i = glb.AsSpan().IndexOf("\"bufferView\": 3"u8) + "\"bufferView\": "u8.Length;
        glb[i] = (byte)'2';
        GlbScene scene = GlbParser.Parse(glb);
        Assert.Same(scene.Images[0].Data, scene.Images[1].Data);
        glb[i] = (byte)'9';
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
        glb[i] = (byte)'{';
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(12), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(glb));
    }

    [Theory]
    [InlineData("convert-glb-fmt", "--textures", "false")]
    [InlineData("convert-glb-fmt", "--span", "NaN")]
    [InlineData("convert-glb-fmt", "--span", "0")]
    [InlineData("convert-glb-smd", "--span", "garbage")]
    [InlineData("convert-glb-smd", "--fps", "256")]
    [InlineData("convert-glb-smd", "--fps", "0")]
    [InlineData("convert-glb-fmt", "--object-name", "../Other")]
    [InlineData("convert-glb-smd", "--object-name", "..")]
    [InlineData("convert-glb-fmt", "--name", "a/../b")]
    [InlineData("convert-glb-smd", "--name", @"a\b")]
    public void InvalidConversionOptions_DoNotWrite(string command, string option, string value)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(root.FullName, "a.glb");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb());
            Assert.Equal(2, Program.Main([command, "--in", input, "--out", root.FullName, "--textures", option, value]));
            Assert.Single(root.GetFileSystemInfos());
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void TexturePaths_RejectBlankAndConflictingAliases()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        var b = Binding("Art/a.mat", "Art/a.dds", "n.dds", baseColor: 0, normalImage: 1);
        foreach (string path in new[] { " ", @"art\a.dds", "/out/a.dds" })
        {
            Assert.Throws<InvalidDataException>(() => GlbTextureWriter.BuildMaterialTextures(scene, [b with { NormalPath = path }], "flat.dds"));
        }

        string root = Path.GetTempPath();
        Assert.Equal(Path.Combine(root, "Art", "a.dds"), Program.ResolveVirtualPath(root, @"Art\a.dds"));
        Assert.Throws<InvalidDataException>(() => Program.ResolveVirtualPath(root, Path.Combine(root, "a.dds")));
    }

    [Fact]
    public void FailedOutputCreation_RemovesNewAncestors()
    {
        string parent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert.ThrowsAny<IOException>(() => Program.WriteAllOrNothing(Path.Combine(parent, new string('a', 256)), []));
        Assert.False(Directory.Exists(parent));
    }

    [Fact]
    public void DecodePng_RequiresTerminalIend()
    {
        byte[] png = PureImageCodec.EncodePng(RgbaImage.CreateSolid(1, 1, 0, 0, 0, 255));
        Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(png.AsSpan()[..^12]));
    }

    private static byte[] HeaderOnlyPng(byte[] ihdr)
    {
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach ((string type, byte[] payload) in new[] { ("IHDR", ihdr), ("IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01 }), ("IEND", []) })
        {
            PureImageCodec.WritePngChunk(png, Encoding.ASCII.GetBytes(type), payload);
        }

        return png.ToArray();
    }

    [Fact]
    public void ConvertGlbSmd_WithoutTextures_NamesTheExpectedFlatNormal()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"localexile-glb-textures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        TextWriter oldErr = Console.Error;
        try
        {
            string glbPath = Path.Combine(tempDir, "rig.glb");
            File.WriteAllBytes(glbPath, Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false));
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(0, Program.Main(["convert-glb-smd", "--in", glbPath, "--out", Path.Combine(tempDir, "out"), "--name", "rig"]));

            Assert.Contains("NOTE: the .mat files name the shared flat normal", err.ToString(), StringComparison.Ordinal);
            Assert.Contains("rig_flat-normal.dds", err.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void GlbParser_GeometryAndAnimationCaps_RejectRepeatedInstancing()
    {
        // One 3-vertex + 3-index mesh instanced by 20 nodes = 120 geometry elements; a cap of 50 must reject before full expansion.
        string nodes = "[" + string.Join(", ", Enumerable.Range(0, 20).Select(i => $$"""{ "name": "n{{i}}", "mesh": 0 }""")) + "]";
        byte[] instanced = ReplaceGlbJson(BuildSyntheticPbrGlb(), "[ { \"name\": \"root\", \"mesh\": 0 } ]", nodes);
        InvalidDataException geoEx = Assert.Throws<InvalidDataException>(() => GlbParser.Parse(instanced, maxGeometryElements: 50));
        Assert.Contains("vertices and indices", geoEx.Message, StringComparison.Ordinal);

        // One animation sampler (2 times + 6 translation floats = 8 floats) referenced by 40 channels = 320 floats; cap 50 * 4 = 200 rejects.
        byte[] rigged = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false);
        string channels = string.Join(", ", Enumerable.Range(0, 40).Select(_ => """{ "sampler": 0, "target": { "node": 0, "path": "translation" } }"""));
        byte[] manyChannels = ReplaceGlbJson(rigged,
            """{ "sampler": 0, "target": { "node": 0, "path": "translation" } }""",
            channels);
        InvalidDataException animEx = Assert.Throws<InvalidDataException>(() => GlbParser.Parse(manyChannels, maxGeometryElements: 50));
        Assert.Contains("animations hold more than", animEx.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"alphaCutoff\": 0.35", "\"alphaCutoff\": 1e300", "alphaCutoff")]
    [InlineData("\"alphaCutoff\": 0.35", "\"alphaCutoff\": -1e300", "alphaCutoff")]
    [InlineData("\"alphaCutoff\": 0.35", "\"alphaCutoff\": 1e39", "alphaCutoff")]
    [InlineData("\"metallicFactor\": 0.8", "\"metallicFactor\": 1e300", "metallicFactor")]
    [InlineData("\"metallicFactor\": 0.8", "\"metallicFactor\": -1e300", "metallicFactor")]
    [InlineData("\"metallicFactor\": 0.8", "\"metallicFactor\": 1e39", "metallicFactor")]
    [InlineData("\"emissiveFactor\": [ 0.9, 0.2, 0.1 ]", "\"emissiveFactor\": [ 1e300, 0.2, 0.1 ]", "emissiveFactor")]
    [InlineData("\"emissiveFactor\": [ 0.9, 0.2, 0.1 ]", "\"emissiveFactor\": [ 0.9, -1e300, 0.1 ]", "emissiveFactor")]
    [InlineData("\"emissiveFactor\": [ 0.9, 0.2, 0.1 ]", "\"emissiveFactor\": [ 0.9, 0.2, 1e39 ]", "emissiveFactor")]
    public void ConvertGlbFmt_NonFiniteMaterialFactor_FailsNamingMaterialAndProperty(string before, string after, string property)
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        TextWriter oldErr = Console.Error;
        try
        {
            string input = Path.Combine(temp, "bad.glb");
            string outDir = Path.Combine(temp, "out");
            File.WriteAllBytes(input, ReplaceGlbJson(BuildSyntheticPbrGlb(), before, after));
            var err = new StringWriter();
            Console.SetError(err);

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", outDir]));
            Assert.Contains("pbr_mat", err.ToString(), StringComparison.Ordinal);
            Assert.Contains(property, err.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(outDir));
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(-5f, 0f)]
    [InlineData(50f, 1f)]
    public void ConvertGlbFmt_OutOfRangeMaterialFactors_AreClampedInMat(float raw, float expectedUnit)
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string r = raw.ToString(System.Globalization.CultureInfo.InvariantCulture);
            byte[] glb = BuildSyntheticPbrGlb();
            glb = ReplaceGlbJson(glb, "\"alphaCutoff\": 0.35", $"\"alphaCutoff\": {r}");
            glb = ReplaceGlbJson(glb, "\"metallicFactor\": 0.8", $"\"metallicFactor\": {r}");
            glb = ReplaceGlbJson(glb, "\"emissiveFactor\": [ 0.9, 0.2, 0.1 ]", $"\"emissiveFactor\": [ {r}, 0.2, {r} ]");

            string input = Path.Combine(temp, "clamped.glb");
            string outDir = Path.Combine(temp, "out");
            File.WriteAllBytes(input, glb);

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", input, "--out", outDir, "--name", "clamped"]));
            string matPath = Directory.GetFiles(outDir, "*.mat", SearchOption.AllDirectories).Single();
            using JsonDocument doc = JsonDocument.Parse(Encoding.Unicode.GetString(File.ReadAllBytes(matPath)));
            Assert.Equal(expectedUnit, doc.RootElement.GetProperty("defaultgraph").GetProperty("alpha_cutoff").GetSingle(), precision: 3);

            JsonElement customParams = doc.RootElement.GetProperty("graphinstances")[1].GetProperty("custom_parameters");
            float matAlpha = customParams.EnumerateArray().Single(p => p.GetProperty("name").GetString() == "AlphaCutoff").GetProperty("parameters")[0].GetProperty("value").GetSingle();
            float matMetal = customParams.EnumerateArray().Single(p => p.GetProperty("name").GetString() == "MetallicFactor").GetProperty("parameters")[0].GetProperty("value").GetSingle();
            JsonElement glowParams = doc.RootElement.GetProperty("graphinstances")[2].GetProperty("custom_parameters");
            float matGlow = glowParams.EnumerateArray().Single(p => p.GetProperty("name").GetString() == "Glow_MULT1").GetProperty("parameters")[0].GetProperty("value").GetSingle();
            Assert.Equal(expectedUnit, matAlpha, precision: 3);
            Assert.Equal(expectedUnit, matMetal, precision: 3);
            Assert.Equal(Math.Max(0.2f, Math.Clamp(raw, 0f, 16f)), matGlow, precision: 3); // the strongest channel, each clamped to 0..16
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [WindowsOnlyFact]
    public void TryDeleteTempDirectory_LockedFileWarnsWithoutThrowing()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        string locked = Path.Combine(temp, "held.bin");
        TextWriter oldErr = Console.Error;
        try
        {
            var err = new StringWriter();
            Console.SetError(err);
            using (new FileStream(locked, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                Program.TryDeleteTempDirectory(temp);
            }

            Assert.Contains("WARNING: could not delete the temporary folder", err.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    private sealed class WindowsOnlyFactAttribute : FactAttribute
    {
        public WindowsOnlyFactAttribute()
        {
            if (!OperatingSystem.IsWindows())
            {
                Skip = "Windows FileShare.None open-handle delete lock test.";
            }
        }
    }

    [Fact]
    public void WriteAllOrNothing_FailingPostMoveVerify_RollsBackOutputByteIdentical()
    {
        string tempDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string existing = Path.Combine(tempDir, "Art", "keep.mat");
            Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
            byte[] original = [10, 20, 30, 40];
            File.WriteAllBytes(existing, original);
            string added = Path.Combine(tempDir, "Art", "new.mat");

            InvalidDataException ex = Assert.Throws<InvalidDataException>(() => Program.WriteAllOrNothing(
                tempDir,
                [(existing, [99, 98]), (added, [1, 2, 3])],
                verifyAfterMove: () => throw new InvalidDataException("stale .mat failed verification")));

            Assert.Contains("stale .mat", ex.Message, StringComparison.Ordinal);
            Assert.Equal(original, File.ReadAllBytes(existing));
            Assert.False(File.Exists(added));
            Assert.Empty(Directory.GetDirectories(tempDir, ".lece-staging-*"));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void StageLockPath_UsesPerUserDirectoryAndPrunesStaleLocks()
    {
        string lockDir = Program.StageLockDirectory();
        string output = Path.Combine(Path.GetTempPath(), $"lece-lock-test-{Guid.NewGuid():N}");
        string lockPath = Program.StageLockPath(output);
        Assert.Equal(lockDir, Path.GetDirectoryName(lockPath));
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(lockDir);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, mode & (UnixFileMode)0x1FF);
        }

        string tempLockDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string oldLock = Path.Combine(tempLockDir, "lece-staging-0000000000000001.lock");
            string freshLock = Path.Combine(tempLockDir, "lece-staging-0000000000000002.lock");
            string excludedOld = Path.Combine(tempLockDir, "lece-staging-0000000000000003.lock");
            File.WriteAllBytes(oldLock, []);
            File.WriteAllBytes(freshLock, []);
            File.WriteAllBytes(excludedOld, []);
            DateTime now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(oldLock, now - TimeSpan.FromDays(10));
            File.SetLastWriteTimeUtc(excludedOld, now - TimeSpan.FromDays(10));
            File.SetLastWriteTimeUtc(freshLock, now);

            Program.PruneStaleLocks(tempLockDir, now - TimeSpan.FromDays(7), excludedOld);

            Assert.False(File.Exists(oldLock));
            Assert.True(File.Exists(freshLock));
            Assert.True(File.Exists(excludedOld));
        }
        finally
        {
            Directory.Delete(tempLockDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("con")]
    [InlineData("CON.txt")]
    [InlineData("lpt1")]
    [InlineData("a*b")]
    [InlineData("a|b")]
    [InlineData("a?b")]
    [InlineData("a<b")]
    public void ConvertGlbFmt_RejectsNonPortableNamesAndVirtualSegments(string badSegment)
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string input = Path.Combine(temp, "model.glb");
            string out1 = Path.Combine(temp, "out1");
            string out2 = Path.Combine(temp, "out2");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb());

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", out1, "--name", badSegment]));
            Assert.False(Directory.Exists(out1));

            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", out2, "--name", "ok", "--art-base", $"Art/Models/{badSegment}"]));
            Assert.False(Directory.Exists(out2));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void GlbParser_RejectsSkinInverseBindMatricesExceedingElementBudget()
    {
        byte[] rigged = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false);
        // 100 skins referencing the same 3-matrix MAT4 accessor => 100 * (3 + 48) = 5100 skin elements > 1024 * 4 = 4096.
        string skinEntry = """
            {
              "name": "golem_skin",
              "skeleton": 0,
              "joints": [0, 1, 2],
              "inverseBindMatrices": 6
            }
        """;
        string manySkins = string.Join(", ", Enumerable.Range(0, 100).Select(_ => """{ "name": "golem_skin", "skeleton": 0, "joints": [0, 1, 2], "inverseBindMatrices": 6 }"""));
        byte[] bloated = ReplaceGlbJson(rigged, skinEntry, manySkins);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => GlbParser.Parse(bloated, maxGeometryElements: 1024));
        Assert.Contains("skin data exceeds", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlbParser_RejectsMismatchedJointsOrWeightsCount()
    {
        byte[] rigged = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false);
        // Accessor 5 is WEIGHTS_0 (3 VEC4 floats); make it claim count 2 (still in bounds of bufferView 5) != 3 vertices.
        byte[] badWeights = ReplaceGlbJson(rigged,
            """{ "bufferView": 5, "componentType": 5126, "count": 3, "type": "VEC4" }""",
            """{ "bufferView": 5, "componentType": 5126, "count": 2, "type": "VEC4" }""");
        InvalidDataException wEx = Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badWeights));
        Assert.Contains("WEIGHTS_0 count differs", wEx.Message, StringComparison.Ordinal);

        // Accessor 4 is JOINTS_0 (3 VEC4 u8); make it claim count 2 != 3 vertices.
        byte[] badJoints = ReplaceGlbJson(rigged,
            """{ "bufferView": 4, "componentType": 5121, "count": 3, "type": "VEC4" }""",
            """{ "bufferView": 4, "componentType": 5121, "count": 2, "type": "VEC4" }""");
        InvalidDataException jEx = Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badJoints));
        Assert.Contains("JOINTS_0 count differs", jEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GlbParser_RejectsInvalidSkinNodeAndMatrixAccessorType()
    {
        byte[] rigged = Phase5MeshPipelineTests.BuildSyntheticRiggedGlb(nonRootFirstJointOrder: false);
        byte[] badJointNode = ReplaceGlbJson(rigged, "\"joints\": [0, 1, 2]", "\"joints\": [0, 1, 99]");
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badJointNode));

        byte[] badMatType = ReplaceGlbJson(rigged,
            """{ "bufferView": 6, "componentType": 5126, "count": 3, "type": "MAT4" }""",
            """{ "bufferView": 6, "componentType": 5126, "count": 3, "type": "VEC4" }""");
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badMatType));

        byte[] badSkinIdx = ReplaceGlbJson(rigged, "\"skin\": 0", "\"skin\": 9");
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badSkinIdx));

        byte[] badUvType = ReplaceGlbJson(rigged,
            """{ "bufferView": 3, "componentType": 5126, "count": 3, "type": "VEC2" }""",
            """{ "bufferView": 3, "componentType": 5126, "count": 3, "type": "SCALAR" }""");
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badUvType));

        byte[] badIdxType = ReplaceGlbJson(rigged,
            """{ "bufferView": 0, "componentType": 5123, "count": 3, "type": "SCALAR" }""",
            """{ "bufferView": 0, "componentType": 5123, "count": 3, "type": "VEC2" }""");
        Assert.Throws<InvalidDataException>(() => GlbParser.Parse(badIdxType));
    }

    [Fact]
    public void PruneStaleLocks_DoesNotDeleteHeldLockFile()
    {
        string tempLockDir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string heldLock = Path.Combine(tempLockDir, "lece-staging-0000000000000009.lock");
            DateTime oldTime = DateTime.UtcNow - TimeSpan.FromDays(10);
            File.WriteAllBytes(heldLock, []);
            File.SetLastWriteTimeUtc(heldLock, oldTime);

            using (new FileStream(heldLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Program.PruneStaleLocks(tempLockDir, DateTime.UtcNow - TimeSpan.FromDays(7));
                Assert.True(File.Exists(heldLock));
            }

            // Once released, the stale lock can be pruned.
            Program.PruneStaleLocks(tempLockDir, DateTime.UtcNow - TimeSpan.FromDays(7));
            Assert.False(File.Exists(heldLock));
        }
        finally
        {
            Directory.Delete(tempLockDir, recursive: true);
        }
    }

    [Fact]
    public void WriteBundle_FailedWriteDoesNotEmitPostConversionNotesOrWarnings()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        TextWriter oldErr = Console.Error;
        try
        {
            string input = Path.Combine(temp, "prop.glb");
            string outDir = Path.Combine(temp, "out");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb("plain_mat", null, null, plainSecondMaterial: true));
            string texDir = Path.Combine(outDir, "Art", "Models", "Mods", "prop", "textures");
            Directory.CreateDirectory(texDir);
            File.WriteAllBytes(Path.Combine(texDir, "prop_flat_normal.dds"), [1, 2, 3]);

            // Hold the output lock so WriteAllOrNothing fails immediately.
            string lockPath = Program.StageLockPath(Path.GetFullPath(outDir));
            var err = new StringWriter();
            Console.SetError(err);
            using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", outDir, "--name", "prop"]));
            }

            string stderr = err.ToString();
            Assert.Contains("ERROR:", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("NOTE:", stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("WARNING: The name", stderr, StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void ConvertGlbFmt_WithoutTextures_AllowsSymlinkAtUnusedFlatNormalPaths()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string target = Path.Combine(temp, "shared_flat.dds");
            File.WriteAllBytes(target, [1, 2, 3, 4]);
            string outDir = Path.Combine(temp, "out");
            string texDir = Path.Combine(outDir, "Art", "Models", "Mods", "prop", "textures");
            Directory.CreateDirectory(texDir);

            string flatLink = Path.Combine(texDir, "prop_flat-normal.dds");
            string oldLink = Path.Combine(texDir, "prop_flat_normal.dds");
            try
            {
                File.CreateSymbolicLink(flatLink, target);
                File.CreateSymbolicLink(oldLink, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows without SeCreateSymbolicLinkPrivilege; exercised on Linux/WSL.
                return;
            }

            string input = Path.Combine(temp, "prop.glb");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb("plain_mat", null, null, plainSecondMaterial: true));

            Assert.Equal(0, Program.Main(["convert-glb-fmt", "--in", input, "--out", outDir, "--name", "prop"]));
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void Cli_RejectsMissingOptionValuesAndUnexpectedSwitchValuesAndUnsupportedTexturesFlag()
    {
        string temp = Directory.CreateTempSubdirectory().FullName;
        TextWriter oldErr = Console.Error;
        try
        {
            string input = Path.Combine(temp, "prop.glb");
            string out1 = Path.Combine(temp, "out1");
            string out2 = Path.Combine(temp, "out2");
            string out3 = Path.Combine(temp, "out3");
            File.WriteAllBytes(input, BuildSyntheticPbrGlb());

            var err1 = new StringWriter();
            Console.SetError(err1);
            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", out1, "--name", "--textures"]));
            Assert.Contains("--name", err1.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(out1));

            var err2 = new StringWriter();
            Console.SetError(err2);
            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", out2, "--center", "false"]));
            Assert.Contains("--center", err2.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(out2));

            var err3 = new StringWriter();
            Console.SetError(err3);
            Assert.Equal(2, Program.Main(["convert-glb", "--in", input, "--out", out3, "--textures"]));
            Assert.Contains("--textures", err3.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(out3));

            var err4 = new StringWriter();
            Console.SetError(err4);
            Assert.Equal(2, Program.Main(["convert-glb-fmt", "--in", input, "--out", out3, "-textures"]));
            Assert.Contains("-textures", err4.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(out3));
        }
        finally
        {
            Console.SetError(oldErr);
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void GlbTextureWriter_EquivalentUnnormalizedDuplicateBindingsSucceed()
    {
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb());
        var b1 = new PoeMaterialTextureBinding(
            "Art\\Models\\a.mat",
            "Art\\Models\\a_albedo.dds",
            "Art\\Models\\a_flat-normal.dds",
            null, null, null,
            0, null, null, null, null,
            "OPAQUE", 0.5f, 1f, 0f, 1f, 1f, Vector3.Zero);
        var b2 = new PoeMaterialTextureBinding(
            "Art/Models/A.mat",
            "Art/Models/A_albedo.dds",
            "Art/Models/A_flat-normal.dds",
            null, null, null,
            0, null, null, null, null,
            "opaque", 0.5f, 1f, 0f, 1f, 1f, Vector3.Zero);

        GlbTextureSet set = GlbTextureWriter.BuildMaterialTextures(scene, [b1, b2], "Art/Models/a_flat-normal.dds");
        Assert.Equal(2, set.Files.Count);

        // Identical bindings with NaN float fields must also match (NaN == NaN is false with ==).
        var bNan1 = b1 with { RoughnessFactor = float.NaN, EmissiveFactor = new Vector3(float.NaN, 0f, 0f) };
        var bNan2 = b2 with { RoughnessFactor = float.NaN, EmissiveFactor = new Vector3(float.NaN, 0f, 0f) };
        GlbTextureSet nanSet = GlbTextureWriter.BuildMaterialTextures(scene, [bNan1, bNan2], "Art/Models/a_flat-normal.dds");
        Assert.Equal(2, nanSet.Files.Count);
    }

    [Fact]
    public void GlbTextureWriter_ConflictingPackedNormals_ReportsConflictBeforeBudget()
    {
        byte[] pngA = PureImageCodec.EncodePng(RgbaImage.CreateSolid(64, 64, 128, 128, 255, 255));
        byte[] pngB = PureImageCodec.EncodePng(RgbaImage.CreateSolid(64, 64, 128, 128, 200, 255));
        GlbScene scene = GlbParser.Parse(BuildSyntheticPbrGlb("m", [pngA, pngA, pngB, pngA, pngA], null));
        var b1 = new PoeMaterialTextureBinding(
            "Art/m1.mat", "Art/a1.dds", "Art/shared_n.dds",
            null, null, null,
            0, 1, null, null, null,
            "OPAQUE", 0.5f, 1f, 0f, 1f, 1f, Vector3.Zero);
        var b2 = new PoeMaterialTextureBinding(
            "Art/m2.mat", "Art/a1.dds", "Art/shared_n.dds",
            null, null, null,
            0, 2, null, null, null,
            "OPAQUE", 0.5f, 1f, 0f, 1f, 1f, Vector3.Zero);

        // Tight budget: enough for first material + decoding image 2, not enough for a second Pack() + resize/convert.
        GlbTextureSet single = GlbTextureWriter.BuildMaterialTextures(scene, [b1], "Art/flat.dds");
        Assert.NotEmpty(single.Files);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            GlbTextureWriter.BuildMaterialTextures(scene, [b1, b2], "Art/flat.dds", maxTotalPixels: 48_000));
        Assert.Contains("Conflicting texture sources", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Art/con .dds")]
    [InlineData("Art/nul .mat")]
    [InlineData("Art/COM1 .dds")]
    public void GlbTextureWriter_VirtualPath_RejectsWindowsSpaceBeforeDotReservedNames(string badPath)
    {
        Assert.Throws<InvalidDataException>(() => GlbTextureWriter.VirtualPath(badPath));
    }

    [Fact]
    public void Converters_RejectNonFiniteOrNonPositiveSpanAndOverflowBounds()
    {
        // Degenerate vertical triangle (zero horizontal span).
        var verticalScene = new GlbScene(
            [new GlbPrimitive("p", 0, [new(0, 0, 0), new(0, 1, 0), new(0, 2, 0)], [Vector3.UnitX, Vector3.UnitX, Vector3.UnitX], [Vector2.Zero, Vector2.Zero, Vector2.Zero], [0, 1, 2])],
            [new GlbMaterial("m", "OPAQUE", false, null)],
            []);
        Assert.Throws<InvalidDataException>(() => GlbToFmtConverter.Convert(verticalScene, new PoeFmtMeshOptions { TargetLongestHorizontalSpan = float.NaN }));
        Assert.Throws<InvalidDataException>(() => GlbToFmtConverter.Convert(verticalScene, new PoeFmtMeshOptions { TargetLongestHorizontalSpan = -1f }));
        Assert.Throws<InvalidDataException>(() => GlbToPoeMeshConverter.Convert(verticalScene, new PoePetMeshOptions { TargetLongestHorizontalSpan = float.NaN }));
        Assert.Throws<InvalidDataException>(() => GlbToPoeMeshConverter.Convert(verticalScene, new PoePetMeshOptions { TargetLongestHorizontalSpan = 0f }));

        // Extreme finite coordinates whose horizontal span overflows float to +Infinity.
        var hugeScene = new GlbScene(
            [new GlbPrimitive("p", 0, [new(-3e38f, 0, 0), new(3e38f, 0, 0), new(0, 1, 0)], [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ], [Vector2.Zero, Vector2.Zero, Vector2.Zero], [0, 1, 2])],
            [new GlbMaterial("m", "OPAQUE", false, null)],
            []);
        Assert.Throws<InvalidDataException>(() => GlbToPoeMeshConverter.Convert(hugeScene));
    }

    [Fact]
    public void VfxAssetParser_RoundTripsAndValidatesPetEpkAndTrlWithStrictBomCrlf()
    {
        // .pet round-trip
        var petDoc = new PetDocument(5,
        [
            new PetEmitterBlock(
                "AxisAlignedBoxEmitter",
                "Art/Particles/Mods/Test/spark.mat",
                [new("blend_type", "Additive"), new("particles_per_second", "24")]),
        ]);
        byte[] petBytes = VfxAssetParser.WritePet(petDoc);
        Assert.Equal(0xFF, petBytes[0]);
        Assert.Equal(0xFE, petBytes[1]);
        VfxValidationResult petVal = VfxAssetParser.ValidatePet(petBytes, requireStrictEncoding: true);
        Assert.True(petVal.IsValid, string.Join("; ", petVal.Errors));
        Assert.Equal(["Art/Particles/Mods/Test/spark.mat"], petVal.ReferencedMaterials);
        PetDocument parsedPet = VfxAssetParser.ParsePet(petBytes);
        Assert.Equal(5, parsedPet.Version);
        Assert.Equal("AxisAlignedBoxEmitter", parsedPet.Emitters[0].EmitterType);

        // .epk round-trip
        var epkDoc = new EpkDocument("RenderPasses",
        [
            new EpkRenderPass(true, "StandAlone", "Art/Effects/Mods/Test/beam.mat"),
        ]);
        byte[] epkBytes = VfxAssetParser.WriteEpk(epkDoc);
        VfxValidationResult epkVal = VfxAssetParser.ValidateEpk(epkBytes, requireStrictEncoding: true);
        Assert.True(epkVal.IsValid, string.Join("; ", epkVal.Errors));
        Assert.Equal(["Art/Effects/Mods/Test/beam.mat"], epkVal.ReferencedMaterials);

        // .trl round-trip
        var trlDoc = new TrlDocument(2,
        [
            new TrlTrailBlock("Art/Effects/Mods/Test/trail.mat", [new("camera_facing", "true"), new("segment_duration", "0.35")]),
        ]);
        byte[] trlBytes = VfxAssetParser.WriteTrl(trlDoc);
        VfxValidationResult trlVal = VfxAssetParser.ValidateTrl(trlBytes, requireStrictEncoding: true);
        Assert.True(trlVal.IsValid, string.Join("; ", trlVal.Errors));
        Assert.Equal(["Art/Effects/Mods/Test/trail.mat"], trlVal.ReferencedMaterials);

        // Strict encoding rejection: UTF-8 without BOM fails strict validation!
        byte[] utf8Pet = Encoding.UTF8.GetBytes("5\n{\n\tAxisAlignedBoxEmitter\n}\n");
        VfxValidationResult badEnc = VfxAssetParser.ValidatePet(utf8Pet, requireStrictEncoding: true);
        Assert.False(badEnc.IsValid);
    }

    [Fact]
    public void FmodBankInspector_ParsesRiffFevBankGuidsEventGuidsFsb5AndStringsBank()
    {
        Guid bankGuid = Guid.Parse("3c518c92-e29a-4439-96bd-919075a32ecb");
        Guid ev1 = Guid.Parse("409f67af-b4de-4a5b-96dd-3ea213c1eaea");
        Guid ev2 = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");

        byte[] bankBytes = BuildSyntheticFmodBank(bankGuid, [ev1, ev2], includeFsb5: true, includeStringsTable: false);
        FmodBankInfo info = FmodBankInspector.Inspect(bankBytes);

        Assert.Equal(146u, info.FormatVersion);
        Assert.Equal(146u, info.CompatVersion);
        Assert.Equal(bankGuid, info.BankGuid);
        Assert.False(info.IsStringsBank);
        Assert.Equal([ev1, ev2], info.EventGuids);
        Assert.NotNull(info.SoundBank);
        Assert.Equal(1u, info.SoundBank!.Version);
        Assert.Equal(2u, info.SoundBank.SampleCount);
        Assert.Equal(15u, info.SoundBank.Mode);
        Assert.Equal("VORBIS", info.SoundBank.ModeName);
        Assert.Equal(["hit_light", "hit_heavy"], info.SoundBank.SampleNames);

        // Strings bank variant
        byte[] stringsBank = BuildSyntheticFmodBank(bankGuid, [], includeFsb5: false, includeStringsTable: true);
        FmodBankInfo sInfo = FmodBankInspector.Inspect(stringsBank);
        Assert.True(sInfo.IsStringsBank);
        Assert.Equal(1u, sInfo.StringTableVersion);
        Assert.True(sInfo.StringTableBytes > 0);
        Assert.Null(sInfo.SoundBank);
    }

    #endregion

    #region Synthetic Test Fixture Builders

    private sealed class InMemorySource(Dictionary<string, byte[]> tables) : IDat64Source, IDisposable
    {
        public bool TryReadTable(string tableName, out byte[] data)
        {
            if (tables.TryGetValue(tableName, out byte[]? found))
            {
                data = found;
                return true;
            }

            data = [];
            return false;
        }

        public void Dispose() { }
    }

    private static Dat64ColumnSchema ResolveCol(Dat64TableSchema schema, string name) =>
        schema.TryResolveColumn(name, out Dat64ColumnSchema? col) && col is not null
            ? col
            : throw new InvalidOperationException($"Missing column '{name}' in '{schema.Name}'.");

    private static byte[] BuildSimpleIdTable(Dat64TableSchema schema, string[] ids)
    {
        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));
        Dat64ColumnSchema idCol = ResolveCol(schema, "Id");
        Dat64ColumnSchema? hashCol = schema.TryResolveColumn("HASH32", out var h) ? h : null;

        foreach (string id in ids)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetString(row, idCol.Offset, id);
            if (hashCol is not null)
            {
                Dat64TablePatcher.WriteUInt32(row, hashCol.Offset, PoeHashing.Hash32(id));
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildBaseItemTypesTable(Dat64TableSchema schema)
    {
        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));
        byte[] row = patcher.CreateBlankRow(schema);
        patcher.SetString(row, ResolveCol(schema, "Id").Offset, "Metadata/Items/Currency/StockOrb");
        patcher.SetString(row, ResolveCol(schema, "Name").Offset, "Stock Orb");
        Dat64TablePatcher.WriteForeignRow(row, ResolveCol(schema, "ItemClassesKey").Offset, 0UL);
        patcher.SetForeignRowArray(row, ResolveCol(schema, "TagsKeys").Offset, [1UL, 3UL]);
        Dat64TablePatcher.WriteUInt32(row, ResolveCol(schema, "HASH32").Offset, PoeHashing.Hash32("Metadata/Items/Currency/StockOrb"));
        patcher.AppendRow(row);
        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildModsTable(Dat64TableSchema schema)
    {
        byte[] emptyVar = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(emptyVar, Dat64Table.Sentinel);
        var patcher = new Dat64TablePatcher(new Dat64Table(0, schema.RowStride, [], emptyVar));
        byte[] row = patcher.CreateBlankRow(schema);
        patcher.SetString(row, ResolveCol(schema, "Id").Offset, "StockMod1");
        Dat64TablePatcher.WriteUInt32(row, ResolveCol(schema, "HASH32").Offset, PoeHashing.Hash32("StockMod1"));
        patcher.AppendRow(row);
        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildStockStats23362(Dat64TableSchema schema)
    {
        int rowCount = Dat64SchemaRegistry.StockStatsRowCount329;
        using var varMs = new MemoryStream(8192);
        byte[] sent = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sent, Dat64Table.Sentinel);
        varMs.Write(sent);
        ulong emptyStr = (ulong)varMs.Length;
        varMs.Write([0, 0, 0, 0]);

        byte[] fixedRows = new byte[rowCount * schema.RowStride];
        for (int r = 0; r < rowCount; r++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(r * schema.RowStride, 8), emptyStr);
        }

        foreach (int deadSlot in Dat64SchemaRegistry.DeadStatSlots)
        {
            string id = $"old_do_not_use_slot_{deadSlot}";
            ulong off = (ulong)varMs.Length;
            varMs.Write(Encoding.Unicode.GetBytes(id));
            varMs.Write([0, 0, 0, 0]);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedRows.AsSpan(deadSlot * schema.RowStride, 8), off);
            BinaryPrimitives.WriteUInt32LittleEndian(fixedRows.AsSpan((deadSlot * schema.RowStride) + 34, 4), PoeHashing.Hash32(id));
        }

        return new Dat64Table(rowCount, schema.RowStride, fixedRows, varMs.ToArray()).Serialize();
    }

    private static byte[] BuildSyntheticGgpk((string Path, byte[] Data)[] files)
    {
        // Build hierarchical directory tree
        var root = new DirNode("");
        foreach (var (path, data) in files)
        {
            string[] parts = path.Split('/');
            DirNode cur = root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!cur.SubDirs.TryGetValue(parts[i], out DirNode? next))
                {
                    next = new DirNode(parts[i]);
                    cur.SubDirs[parts[i]] = next;
                }

                cur = next;
            }

            cur.Files[parts[^1]] = data;
        }

        using var ms = new MemoryStream();
        // Reserve GGPK root record (32 bytes: len=32, "GGPK", ver=2, child0=pdir, child1=free)
        ms.Write(new byte[32]);

        // Write a FREE record at offset 32 (16 bytes)
        long freeOffset = ms.Position;
        WriteU32(ms, 16u);
        ms.Write("FREE"u8);
        WriteU64(ms, 0UL);

        long rootDirOffset = WriteDirRecursive(ms, root);

        ms.Position = 0;
        WriteU32(ms, 32u);
        ms.Write("GGPK"u8);
        WriteU32(ms, 2u);
        WriteU64(ms, (ulong)rootDirOffset);
        WriteU64(ms, (ulong)freeOffset);
        return ms.ToArray();
    }

    private sealed class DirNode(string name)
    {
        public string Name { get; } = name;
        public Dictionary<string, DirNode> SubDirs { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);
    }

    private static long WriteDirRecursive(MemoryStream ms, DirNode dir)
    {
        var childOffsets = new List<long>();
        foreach (var childDir in dir.SubDirs.Values)
        {
            childOffsets.Add(WriteDirRecursive(ms, childDir));
        }

        foreach (var (fileName, data) in dir.Files)
        {
            long fOff = ms.Position;
            byte[] nameBytes = Encoding.Unicode.GetBytes(fileName + "\0");
            uint recLen = checked((uint)(44 + nameBytes.Length + data.Length));
            WriteU32(ms, recLen);
            ms.Write("FILE"u8);
            WriteU32(ms, (uint)(fileName.Length + 1));
            ms.Write(SHA256.HashData(data));
            ms.Write(nameBytes);
            ms.Write(data);
            childOffsets.Add(fOff);
        }

        long dirOff = ms.Position;
        byte[] dirNameBytes = Encoding.Unicode.GetBytes(dir.Name + "\0");
        uint pdirLen = checked((uint)(48 + dirNameBytes.Length + (childOffsets.Count * 12)));
        WriteU32(ms, pdirLen);
        ms.Write("PDIR"u8);
        WriteU32(ms, (uint)(dir.Name.Length + 1));
        WriteU32(ms, (uint)childOffsets.Count);
        ms.Write(new byte[32]); // SHA-256 placeholder
        ms.Write(dirNameBytes);
        foreach (long childOff in childOffsets)
        {
            WriteU32(ms, 0u); // name hash
            WriteU64(ms, (ulong)childOff);
        }

        return dirOff;
    }

    private static byte[] WrapOodleUncompressedBundle(byte[] uncompressedPayload)
    {
        // PoE Bundle header (60 bytes) + 1 chunkSize u32 + Oodle uncompressed stored block [0xCC 0x06][raw]
        int chunkTotal = 2 + uncompressedPayload.Length;
        using var ms = new MemoryStream();
        WriteU32(ms, (uint)uncompressedPayload.Length); // uncompressedSize
        WriteU32(ms, (uint)chunkTotal);                 // totalPayloadSize
        WriteU32(ms, 52u);                              // headPayloadSize (48 + 4)
        WriteU32(ms, 1u);                               // firstFileEncode
        WriteU32(ms, 0u);                               // unk10
        WriteU64(ms, (ulong)uncompressedPayload.Length);// uncompSize64
        WriteU64(ms, (ulong)chunkTotal);                // totalPayloadSize64
        WriteU32(ms, 1u);                               // entryCount (1 chunk)
        WriteU32(ms, 0x40000u);                         // granularity
        ms.Write(new byte[16]);                         // unk28..unk34
        WriteU32(ms, (uint)chunkTotal);                 // chunkSize[0]
        ms.Write([0xCC, 0x06]);                         // Oodle uncompressed stored chunk header
        ms.Write(uncompressedPayload);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticBundles2Index(
        string[] bundleNames,
        uint[] bundleUncompSizes,
        (string Path, int BundleIdx, uint FileOffset, uint FileSize)[] files)
    {
        using var pathPayloadMs = new MemoryStream();
        // PoE _.index.bin PathRep starts with baseMode=false: cmd=0 toggles to baseMode=true,
        // add a base prefix "", then cmd=0 toggles back to emit-mode and emit each path!
        WriteU32(pathPayloadMs, 0u); // toggle to baseMode = true
        WriteU32(pathPayloadMs, 1u);
        pathPayloadMs.WriteByte(0); // bases[0] = ""
        WriteU32(pathPayloadMs, 0u); // toggle to baseMode = false (emit paths)
        foreach (var f in files)
        {
            WriteU32(pathPayloadMs, 1u); // bases[0] ("") + full path
            pathPayloadMs.Write(Encoding.UTF8.GetBytes(f.Path));
            pathPayloadMs.WriteByte(0);
        }

        byte[] pathRepRaw = pathPayloadMs.ToArray();
        byte[] pathRepBundle = WrapOodleUncompressedBundle(pathRepRaw);

        using var idxPayload = new MemoryStream();
        // 1. Bundles table
        WriteU32(idxPayload, (uint)bundleNames.Length);
        for (int i = 0; i < bundleNames.Length; i++)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(bundleNames[i]);
            WriteU32(idxPayload, (uint)nameBytes.Length);
            idxPayload.Write(nameBytes);
            WriteU32(idxPayload, bundleUncompSizes[i]);
        }

        // 2. Files table
        WriteU32(idxPayload, (uint)files.Length);
        foreach (var f in files)
        {
            WriteU64(idxPayload, PoeHashing.HashBundlePath(f.Path));
            WriteU32(idxPayload, (uint)f.BundleIdx);
            WriteU32(idxPayload, f.FileOffset);
            WriteU32(idxPayload, f.FileSize);
        }

        // 3. Path-rep directory table (1 directory covering the entire pathRepRaw buffer)
        WriteU32(idxPayload, 1u);
        WriteU64(idxPayload, 0UL);                 // dir hash
        WriteU32(idxPayload, 0u);                  // payloadOffset
        WriteU32(idxPayload, (uint)pathRepRaw.Length); // payloadSize
        WriteU32(idxPayload, 0u);                  // recursiveSize

        // 4. Trailing compressed PathTableBundle
        idxPayload.Write(pathRepBundle);

        return WrapOodleUncompressedBundle(idxPayload.ToArray());
    }

    private static RgbaImage CreateTestGradientImage(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = ((y * width) + x) * 4;
                pixels[i] = (byte)(x * 255 / Math.Max(1, width - 1));
                pixels[i + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                pixels[i + 2] = (byte)(((x + y) * 127) / Math.Max(1, width + height - 2));
                pixels[i + 3] = (byte)(128 + (x * 127 / Math.Max(1, width - 1)));
            }
        }

        return new RgbaImage(width, height, pixels);
    }

    [Fact]
    public void PureImageCodec_InvalidPaletteDataFails()
    {
        byte[] png = BuildSyntheticIndexedPng();
        png[41] ^= 1;
        Assert.Contains("CRC", Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(png)).Message);
        Assert.Contains("palette index", Assert.Throws<InvalidDataException>(() => PureImageCodec.DecodePng(BuildSyntheticIndexedPng(2))).Message);
    }

    private static byte[] BuildSyntheticIndexedPng(byte second = 1)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data) => PureImageCodec.WritePngChunk(ms, Encoding.ASCII.GetBytes(type), data);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 1);
        ihdr[8] = 8; // depth
        ihdr[9] = 3; // indexed
        Chunk("IHDR", ihdr);
        Chunk("PLTE", [255, 0, 0, 0, 255, 0]);
        Chunk("tRNS", [128, 255]);

        using var zMs = new MemoryStream();
        using (var zlib = new ZLibStream(zMs, CompressionLevel.Fastest, leaveOpen: true))
        {
            // Filter 4 (Paeth): row pixels [0, 1] -> raw bytes [0, 1] since Paeth(0,0,0)=0, Paeth(0,0,0)=0
            zlib.Write([4, 0, second]);
        }

        Chunk("IDAT", zMs.ToArray());
        Chunk("IEND", []);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticBmp32TopDown(RgbaImage img)
    {
        int pixelBytes = img.Width * img.Height * 4;
        byte[] buf = new byte[54 + pixelBytes];
        buf[0] = (byte)'B';
        buf[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(2, 4), buf.Length);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(18, 4), img.Width);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(22, 4), -img.Height); // top-down
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(28, 2), 32);

        for (int i = 0; i < img.Pixels.Length; i += 4)
        {
            buf[54 + i] = img.Pixels[i + 2];     // B
            buf[54 + i + 1] = img.Pixels[i + 1]; // G
            buf[54 + i + 2] = img.Pixels[i];     // R
            buf[54 + i + 3] = img.Pixels[i + 3]; // A
        }

        return buf;
    }

    private static byte[] BuildSyntheticTga32(RgbaImage img, bool rle)
    {
        using var ms = new MemoryStream();
        byte[] hdr = new byte[18];
        hdr[2] = (byte)(rle ? 10 : 2);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(12, 2), (ushort)img.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(hdr.AsSpan(14, 2), (ushort)img.Height);
        hdr[16] = 32;
        hdr[17] = 0x28; // top-left origin + 8 alpha bits
        ms.Write(hdr);

        int count = img.Width * img.Height;
        if (!rle)
        {
            for (int i = 0; i < count; i++)
            {
                int o = i * 4;
                ms.Write([img.Pixels[o + 2], img.Pixels[o + 1], img.Pixels[o], img.Pixels[o + 3]]);
            }
        }
        else
        {
            // Encode in raw packets of up to 16 pixels
            int pos = 0;
            while (pos < count)
            {
                int run = Math.Min(16, count - pos);
                ms.WriteByte((byte)(run - 1));
                for (int k = 0; k < run; k++)
                {
                    int o = (pos + k) * 4;
                    ms.Write([img.Pixels[o + 2], img.Pixels[o + 1], img.Pixels[o], img.Pixels[o + 3]]);
                }

                pos += run;
            }
        }

        return ms.ToArray();
    }

    internal static byte[] BuildSyntheticPbrGlb() => BuildSyntheticPbrGlb("pbr_mat", null, null);

    /// <param name="images">Per image slot (0 base colour, 1 normal, 2 MR, 3 occlusion, 4 emissive): bytes, or null for a 2x2 PNG.</param>
    /// <param name="mimes">Per image slot MIME type, or null for image/png.</param>
    /// <param name="plainSecondMaterial">Adds a second primitive whose material has no images (so it uses the flat normal).</param>
    /// <param name="collidePlainFirst">Use a conflicting flat material before or after the textured one.</param>
    /// <param name="externalImages">Use an external buffer, a file URI and a data URI.</param>
    /// <param name="webpNormal">Declare the normal through EXT_texture_webp rather than a core source.</param>
    private static byte[] BuildSyntheticPbrGlb(string materialName, byte[]?[]? images, string?[]? mimes, bool plainSecondMaterial = false, bool? collidePlainFirst = null, bool externalImages = false, bool webpNormal = false)
    {
        string plainMaterial = plainSecondMaterial ? ", { \"name\": \"" + (collidePlainFirst.HasValue ? "flat" : "plain") + "\" }" : "";
        string plainPrimitive = plainSecondMaterial ? ", { \"attributes\": { \"POSITION\": 0 }, \"indices\": 1, \"material\": " + (collidePlainFirst == true ? "0" : "1") + " }" : "";
        // Minimal 1-triangle GLB with 5 embedded PNG images + full PBR material (normal, metallicRoughness, occlusion, emissive, MASK alphaCutoff)
        byte[] defaultPng = PureImageCodec.EncodePng(RgbaImage.CreateSolid(2, 2, 128, 128, 255, 255));
        byte[][] img = [.. Enumerable.Range(0, 5).Select(i => images?[i] ?? defaultPng)];
        string[] mime = [.. Enumerable.Range(0, 5).Select(i => mimes?[i] ?? "image/png")];
        using var binMs = new MemoryStream();
        // Positions (3 vec3 = 36 bytes) at 0
        float[] pos = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        foreach (float f in pos) WriteF32(binMs, f);
        // Indices (3 u16 = 6 bytes + 2 pad) at 36
        WriteU16(binMs, 0); WriteU16(binMs, 1); WriteU16(binMs, 2); WriteU16(binMs, 0);
        // 5 images
        int[] imgOffsets = new int[5];
        for (int i = 0; i < 5; i++)
        {
            imgOffsets[i] = (int)binMs.Position;
            binMs.Write(img[i]);
            while ((binMs.Position & 3) != 0) binMs.WriteByte(0);
        }

        byte[] binBytes = binMs.ToArray();

        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": {{binBytes.Length}} } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 6 },
            { "buffer": 0, "byteOffset": {{imgOffsets[0]}}, "byteLength": {{img[0].Length}} },
            { "buffer": 0, "byteOffset": {{imgOffsets[1]}}, "byteLength": {{img[1].Length}} },
            { "buffer": 0, "byteOffset": {{imgOffsets[2]}}, "byteLength": {{img[2].Length}} },
            { "buffer": 0, "byteOffset": {{imgOffsets[3]}}, "byteLength": {{img[3].Length}} },
            { "buffer": 0, "byteOffset": {{imgOffsets[4]}}, "byteLength": {{img[4].Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
          ],
          "images": [
            { "bufferView": 2, "mimeType": "{{mime[0]}}" },
            { "bufferView": 3, "mimeType": "{{mime[1]}}" },
            { "bufferView": 4, "mimeType": "{{mime[2]}}" },
            { "buffer": 0, "bufferView": 5, "mimeType": "{{mime[3]}}" },
            { "bufferView": 6, "mimeType": "{{mime[4]}}" }
          ],
          "textures": [
            { "source": 0 }, {{(webpNormal ? """{ "extensions": { "EXT_texture_webp": { "source": 1 } } }""" : """{ "source": 1 }""")}}, { "source": 2 }, { "source": 3 }, { "source": 4 }
          ],
          "materials": [
            {
              "name": "{{materialName}}",
              "alphaMode": "MASK",
              "alphaCutoff": 0.35,
              "pbrMetallicRoughness": {
                "baseColorTexture": { "index": 0 },
                "metallicRoughnessTexture": { "index": 2 },
                "metallicFactor": 0.8,
                "roughnessFactor": 0.4
              },
              "normalTexture": { "index": 1, "scale": 0.75 },
              "occlusionTexture": { "index": 3, "strength": 0.6 },
              "emissiveTexture": { "index": 4 },
              "emissiveFactor": [ 0.9, 0.2, 0.1 ]
            }{{plainMaterial}}
          ],
          "meshes": [
            { "name": "tri", "primitives": [ { "attributes": { "POSITION": 0 }, "indices": 1, "material": {{(collidePlainFirst == true ? 1 : 0)}} }{{plainPrimitive}} ] }
          ],
          "nodes": [ { "name": "root", "mesh": 0 } ]
        }
        """;

        if (externalImages)
        {
            var root = System.Text.Json.Nodes.JsonNode.Parse(json)!;
            root["buffers"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["byteLength"] = binBytes.Length, ["uri"] = "external.bin" });
            root["bufferViews"]![3]!["buffer"] = 1;
            root["bufferViews"]![3]!["byteOffset"] = imgOffsets[0];
            root["images"]![2] = new System.Text.Json.Nodes.JsonObject { ["uri"] = "file.png" };
            root["images"]![3] = new System.Text.Json.Nodes.JsonObject { ["uri"] = "data:image/png;base64," + Convert.ToBase64String(defaultPng) };
            json = root.ToJsonString();
        }

        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length & 3)) & 3;
        byte[] jsonPadded = new byte[jsonBytes.Length + jsonPad];
        Buffer.BlockCopy(jsonBytes, 0, jsonPadded, 0, jsonBytes.Length);
        for (int i = jsonBytes.Length; i < jsonPadded.Length; i++) jsonPadded[i] = (byte)' ';

        using var glb = new MemoryStream();
        uint totalLen = checked((uint)(12 + 8 + jsonPadded.Length + 8 + binBytes.Length));
        WriteU32(glb, 0x46546C67u);
        WriteU32(glb, 2u);
        WriteU32(glb, totalLen);
        WriteU32(glb, (uint)jsonPadded.Length);
        WriteU32(glb, 0x4E4F534Au);
        glb.Write(jsonPadded);
        WriteU32(glb, (uint)binBytes.Length);
        WriteU32(glb, 0x004E4942u);
        glb.Write(binBytes);
        return glb.ToArray();
    }

    private static byte[] BuildSyntheticFmodBank(Guid bankGuid, Guid[] eventGuids, bool includeFsb5, bool includeStringsTable)
    {
        static byte[] MakeChunk(string fourCc, byte[] payload)
        {
            using var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes(fourCc));
            WriteU32(ms, (uint)payload.Length);
            ms.Write(payload);
            if ((payload.Length & 1) != 0) ms.WriteByte(0);
            return ms.ToArray();
        }

        static byte[] MakeList(string listType, params byte[][] children)
        {
            using var body = new MemoryStream();
            body.Write(Encoding.ASCII.GetBytes(listType));
            foreach (byte[] c in children) body.Write(c);
            return MakeChunk("LIST", body.ToArray());
        }

        byte[] fmtPayload = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(0, 4), 146u);
        BinaryPrimitives.WriteUInt32LittleEndian(fmtPayload.AsSpan(4, 4), 146u);

        byte[] bnkiPayload = new byte[32];
        bankGuid.TryWriteBytes(bnkiPayload.AsSpan(0, 16));

        var evntLists = new List<byte[]>();
        byte[] lcntPayload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lcntPayload, (uint)eventGuids.Length);
        evntLists.Add(MakeChunk("LCNT", lcntPayload));
        foreach (Guid g in eventGuids)
        {
            byte[] evtb = new byte[24];
            g.TryWriteBytes(evtb.AsSpan(0, 16));
            evntLists.Add(MakeList("EVNT", MakeChunk("EVTB", evtb)));
        }

        var projChildren = new List<byte[]>
        {
            MakeChunk("BNKI", bnkiPayload),
            MakeList("EVTS", [.. evntLists]),
        };

        if (includeStringsTable)
        {
            byte[] stdt = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(stdt.AsSpan(0, 4), 1u);
            projChildren.Add(MakeChunk("STDT", stdt));
        }

        using var bodyMs = new MemoryStream();
        bodyMs.Write("FEV "u8);
        bodyMs.Write(MakeChunk("FMT ", fmtPayload));
        bodyMs.Write(MakeList("PROJ", [.. projChildren]));

        if (includeFsb5)
        {
            // Build FSB5 with 2 samples and name table ["hit_light", "hit_heavy"]
            byte[] name0 = Encoding.UTF8.GetBytes("hit_light\0");
            byte[] name1 = Encoding.UTF8.GetBytes("hit_heavy\0");
            using var ntMs = new MemoryStream();
            WriteU32(ntMs, 8u);
            WriteU32(ntMs, (uint)(8 + name0.Length));
            ntMs.Write(name0);
            ntMs.Write(name1);
            byte[] nameTable = ntMs.ToArray();

            using var fsbMs = new MemoryStream();
            fsbMs.Write("FSB5"u8);
            WriteU32(fsbMs, 1u);                  // version
            WriteU32(fsbMs, 2u);                  // numSamples
            WriteU32(fsbMs, 16u);                 // sampleHeaderBytes
            WriteU32(fsbMs, (uint)nameTable.Length);
            WriteU32(fsbMs, 64u);                 // dataBytes
            WriteU32(fsbMs, 15u);                 // VORBIS
            fsbMs.Write(new byte[32]);            // remaining 60-byte FSB5 header (28 + 32 = 60)
            fsbMs.Write(new byte[16]);            // sample headers
            fsbMs.Write(nameTable);               // name table
            fsbMs.Write(new byte[64]);            // sample data
            bodyMs.Write(MakeChunk("SND ", fsbMs.ToArray()));
        }

        byte[] riffBody = bodyMs.ToArray();
        using var outMs = new MemoryStream();
        outMs.Write("RIFF"u8);
        WriteU32(outMs, (uint)riffBody.Length);
        outMs.Write(riffBody);
        return outMs.ToArray();
    }

    private static void WriteU16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
    private static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
    private static void WriteU64(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); s.Write(b); }
    private static void WriteF32(Stream s, float v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); s.Write(b); }

    #endregion
}
