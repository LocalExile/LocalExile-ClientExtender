using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.Cli;
using LocalExile.Client.Waypoint;
using Xunit;

namespace MonsterReskin.CheckerCorpse.Tests;

public sealed class CheckerCorpseTests
{
    private const string StockId = "Metadata/Monsters/Zombies/ZombieBite";
    private const string NewId = "Metadata/Monsters/Mods/checker-corpse/CheckerCorpse";
    private const string NewAo = "Metadata/Monsters/Mods/checker-corpse/CheckerCorpse.ao";
    private const string StockSkin = "Art/Models/NPC/wounded/WoundedMale1Zombie/WoundedMale1Zombie.sm";
    private const string NewSkin = "Art/Models/Mods/checker-corpse/CheckerCorpse.sm";
    private const string StockAo = "Metadata/Monsters/Zombies/Drowned/Bite.ao"; // ZombieBite's AOFiles on 3.29.3d

    [Fact]
    public void TheExampleValidatesWithNoDiagnostics()
    {
        string dir = ExampleDir();
        ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(dir, new SemVer(1, 0, 0));
        Assert.True(report.IsValid, string.Join(Environment.NewLine, report.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
        Assert.Empty(report.Diagnostics);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Assert.Equal(NativeModsCliApp.ExitSuccess, NativeModsCliApp.Run(["validate", dir], stdout, stderr));
        Assert.Contains("0 error(s), 0 warning(s)", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheManifestDeclaresThePatchWhereWaypointLooksForIt()
    {
        string dir = ExampleDir();
        DualModManifest manifest = DualModManifest.LoadFromFile(Path.Combine(dir, "mod.json"));
        NativeClientManifest client = Assert.IsType<NativeClientManifest>(manifest.NativeClient);
        string rel = Assert.Single(client.DatPatches);
        // Waypoint resolves datPatches under payloadDir (WaypointModInstaller.TryLoadPackageDatPatch).
        string path = Path.Combine(dir, client.PayloadDir, rel);
        DatPatchDocument patch = DatPatchDocument.LoadFromFile(path);
        Assert.Equal(manifest.Id, patch.ModId);
        Assert.True(File.Exists(Path.Combine(dir, client.PayloadDir, NewAo)), "the .ao must sit in the payload");
    }

    [Fact]
    public void TheMergeAppendsACloneOfTheStockZombieWithTheNewIdAndAo()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().GetRequiredTable("MonsterVarieties");
        Dat64ColumnSchema id = Column(schema, "Id"), ao = Column(schema, "AOFiles"), size = Column(schema, "ObjectSize");
        Dat64ColumnSchema hash16 = Column(schema, "HASH16");
        var stock = new InMemoryDat64Source(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["MonsterVarieties"] = BuildStock(schema, ["Metadata/Monsters/Zombies/ZombieBasic", StockId, "Metadata/Monsters/Zombies/ZombieOther"]),
        });
        DatPatchDocument patch = DatPatchDocument.LoadFromFile(
            Path.Combine(Payload(), "patches", "checker-corpse.datpatch.json"));

        DatPatchMergeResult result = DatPatchMerger.Merge(stock, [patch]);

        Dat64Table merged = Dat64Table.Parse(result.MergedTables["MonsterVarieties"]);
        Assert.Equal(4, merged.RowCount);
        Assert.Equal(NewId, merged.ReadString(3, id.Offset));
        Assert.Equal([NewAo], merged.ReadStringArray(3, ao.Offset));
        Assert.Equal(merged.ReadInt32(1, size.Offset), merged.ReadInt32(3, size.Offset)); // cloned from the zombie's row
        Assert.Equal([StockAo], merged.ReadStringArray(1, ao.Offset));

        ContentRowMapEntry entry = result.RowMap.Tables["MonsterVarieties"].Entries["checker_corpse"];
        Assert.Equal(3, entry.RowIndex);
        Assert.Equal("checker-corpse", entry.ModId);
        Assert.NotNull(entry.Hash16);
        Assert.Equal(entry.Hash16, merged.ReadUInt16(3, hash16.Offset));
        Assert.DoesNotContain(entry.Hash16!.Value, Enumerable.Range(0, 3).Select(r => merged.ReadUInt16(r, hash16.Offset)));
    }

    [Fact]
    public void TheAoSwapsTheStockSkinForTheNewOne()
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(Payload(), NewAo));
        Assert.Equal([0xFF, 0xFE], bytes[..2]); // the game's .ao files are UTF-16LE with a BOM
        string text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        Assert.Contains($"extends \"{StockAo[..^3]}\"", text, StringComparison.Ordinal); // the stock row's .ao
        int remove = text.IndexOf($"remove_skin = \"{StockSkin}\"", StringComparison.Ordinal);
        int add = text.IndexOf($"skin = \"{NewSkin}\"", StringComparison.Ordinal);
        Assert.True(remove >= 0 && add > remove, text);
    }

    [Fact]
    public void EveryNewFileTheModNamesIsInTheOverlay()
    {
        string overlay = Payload();
        string sm = Utf16NoBom(Path.Combine(overlay, NewSkin));
        string mat = Utf16NoBom(Path.Combine(overlay, "Art/Models/Mods/checker-corpse/CheckerCorpse.mat"));
        Assert.Contains("\"Art/Models/Mods/checker-corpse/CheckerCorpse.mat\"", sm, StringComparison.Ordinal);
        Assert.Contains("\"Art/Textures/Mods/checker-corpse/checker_colour.dds\"", mat, StringComparison.Ordinal);

        byte[] dds = File.ReadAllBytes(Path.Combine(overlay, "Art/Textures/Mods/checker-corpse/checker_colour.dds"));
        Assert.Equal("DDS ", Encoding.ASCII.GetString(dds, 0, 4));
        Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(12)));
        Assert.Equal(256, BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(16)));
        Assert.Equal("DX10", Encoding.ASCII.GetString(dds, 84, 4));
        Assert.Equal(71, BinaryPrimitives.ReadInt32LittleEndian(dds.AsSpan(128))); // DXGI_FORMAT_BC1_UNORM
    }

    /// <summary>The game's .sm and .mat files are UTF-16LE without a BOM.</summary>
    private static string Utf16NoBom(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Assert.False(bytes is [0xFF, 0xFE, ..], path + " has a BOM");
        Assert.True(bytes.Length > 2 && bytes[1] == 0, path + " is not UTF-16LE");
        return Encoding.Unicode.GetString(bytes);
    }

    private static string Payload() => Path.Combine(ExampleDir(), "client");

    private static Dat64ColumnSchema Column(Dat64TableSchema schema, string name) =>
        schema.Columns.Single(c => c.Name == name);

    /// <summary>Rows with the given Ids; every other string empty, every array empty, ObjectSize 3 + row, HASH16 1000 + row,
    /// and the stock zombie's .ao on each row's AOFiles.</summary>
    private static byte[] BuildStock(Dat64TableSchema schema, string[] ids)
    {
        using var data = new MemoryStream();
        Span<byte> u64 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(u64, Dat64Table.Sentinel);
        data.Write(u64);

        ulong Str(string s)
        {
            ulong off = (ulong)data.Length;
            data.Write(Encoding.Unicode.GetBytes(s));
            data.Write([0, 0, 0, 0]);
            return off;
        }

        byte[] rows = new byte[ids.Length * schema.RowStride];
        for (int r = 0; r < ids.Length; r++)
        {
            Span<byte> row = rows.AsSpan(r * schema.RowStride, schema.RowStride);
            foreach (Dat64ColumnSchema c in schema.Columns)
            {
                if (c.Name == "AOFiles")
                {
                    ulong ao = Str(StockAo);
                    ulong list = (ulong)data.Length;
                    BinaryPrimitives.WriteUInt64LittleEndian(u64, ao);
                    data.Write(u64);
                    BinaryPrimitives.WriteUInt64LittleEndian(row[c.Offset..], 1);
                    BinaryPrimitives.WriteUInt64LittleEndian(row[(c.Offset + 8)..], list);
                }
                else if (c.IsArray || c.IsOpaqueArray)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(row[c.Offset..], 0);
                    BinaryPrimitives.WriteUInt64LittleEndian(row[(c.Offset + 8)..], (ulong)data.Length);
                }
                else if (c.Type == Dat64ColumnType.String)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(row[c.Offset..], Str(c.Name == "Id" ? ids[r] : ""));
                }
                else if (c.Name == "ObjectSize")
                {
                    BinaryPrimitives.WriteInt32LittleEndian(row[c.Offset..], 3 + r);
                }
                else if (c.Name == "HASH16")
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(row[c.Offset..], (ushort)(1000 + r));
                }
            }
        }

        return new Dat64Table(ids.Length, schema.RowStride, rows, data.ToArray()).Serialize();
    }

    private static string ExampleDir()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NativeMods.slnx")))
            {
                return Path.Combine(dir.FullName, "examples", "MonsterReskin.CheckerCorpse");
            }
        }

        throw new DirectoryNotFoundException("NativeMods.slnx not found above " + AppContext.BaseDirectory);
    }
}
