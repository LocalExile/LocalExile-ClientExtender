using System.Text;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Minimap;
using Xunit;
using Xunit.Abstractions;

namespace LocalExile.Client.AssetPipeline.Tests;

[Collection("Console.Error")]
public sealed class MinimapTilePackTests(ITestOutputHelper output)
{
    /// <summary>A file shaped like stock <c>metadata_terrain_dreadnought_tiles.mtp</c>: two pages, the second page's name
    /// in the string table where an entry first uses it (between tile names).</summary>
    private static byte[] StockShapedFile()
    {
        string[] strings = ["Minimap/Metadata_Terrain_X.dds", "Metadata/Terrain/X/a.tdt", "Minimap/Metadata_Terrain_X_1.dds", "Metadata/Terrain/X/b.tdt"];
        var offsets = new List<int>();
        var table = new StringBuilder();
        foreach (string s in strings)
        {
            offsets.Add(table.Length);
            table.Append(s).Append('\0');
        }

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(1u);
        w.Write(2);
        w.Write(offsets[0]);
        w.Write(offsets[2]);
        w.Write(3);
        void Entry(int name, byte rot, byte img, params ushort[] v)
        {
            w.Write(name);
            w.Write(rot);
            w.Write(img);
            foreach (ushort x in v) w.Write(x);
        }

        Entry(offsets[1], 0, 0, 96, 3, 1, 1, 121, 97, 0);
        Entry(offsets[1], 1, 0, 96, 3, 99, 1, 121, 195, 0);
        Entry(offsets[3], 0, 1, 32, 1, 1, 1, 41, 33, 0);
        w.Write(table.Length);
        w.Write(Encoding.Unicode.GetBytes(table.ToString()));
        return ms.ToArray();
    }

    [Fact]
    public void Read_StockShapedFile_ParsesEveryField_AndWritesItBackByteIdentical()
    {
        byte[] file = StockShapedFile();
        MinimapTilePack pack = MinimapTilePack.Read(file);

        Assert.Equal(1u, pack.Version);
        Assert.Equal(["Minimap/Metadata_Terrain_X.dds", "Minimap/Metadata_Terrain_X_1.dds"], pack.Images);
        Assert.Equal(new MinimapTileEntry("Metadata/Terrain/X/a.tdt", 1, 0, 96, 3, 99, 1, 121, 195), pack.Entries[1]);
        Assert.Equal(new MinimapTileEntry("Metadata/Terrain/X/b.tdt", 0, 1, 32, 1, 1, 1, 41, 33), pack.Entries[2]);
        Assert.Equal(file, pack.Write());
    }

    [Fact]
    public void Read_RejectsTruncatedFiles_TrailingBytes_AndNamesOutsideTheTable()
    {
        byte[] file = StockShapedFile();
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(file.AsSpan(0, file.Length - 3)));
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read([.. file, 0]));
        byte[] badName = (byte[])file.Clone();
        BitConverter.GetBytes(100000).CopyTo(badName, 20); // first entry's name offset
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(badName));
        byte[] hugeCount = (byte[])file.Clone();
        BitConverter.GetBytes(uint.MaxValue).CopyTo(hugeCount, 16); // entry count
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(hugeCount));
        byte[] version2 = (byte[])file.Clone();
        version2[0] = 2;
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(version2));
        byte[] rotation4 = (byte[])file.Clone();
        rotation4[24] = 4; // first entry's rotation
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(rotation4));
    }

    [Fact]
    public void ReadAndWrite_EnforceTheSamePageVersionAndRotationLimits()
    {
        byte[] noPages = new byte[16];
        noPages[0] = 1;
        Assert.Throws<InvalidDataException>(() => MinimapTilePack.Read(noPages));
        Assert.Throws<InvalidOperationException>(() => new MinimapTilePack { Version = 2, Images = ["a.dds"] }.Write());
        var pack = MinimapTilePack.Read(StockShapedFile());
        pack.Entries[0] = pack.Entries[0] with { Rotation = 4 };
        Assert.Throws<InvalidOperationException>(() => pack.Write());
    }

    [Fact]
    public void Build_RejectsOutputCollisionsBetweenDifferentTileDirectories()
    {
        RgbaImage tile = Solid(40, 32, 1);
        var error = Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([
            new("Metadata/Terrain/a/b/one.tdt", [tile]),
            new("Metadata/Terrain/A_B/two.tdt", [tile]),
        ]));
        Assert.Contains("metadata_terrain_a_b.mtp", error.Message);
    }

    [Fact]
    public void PackAndPagePaths_FollowTheClientsNaming()
    {
        Assert.Equal("Minimap/metadata_terrain.mtp", MinimapTilePack.PackPathFor("Metadata/Terrain/Blank.tdt"));
        Assert.Equal("Minimap/metadata_terrain_mods_lece_room_tiles.mtp", MinimapTilePack.PackPathFor(@"Metadata\Terrain\Mods\Lece_Room\tiles\a.tdt"));
        Assert.Equal("Minimap/Metadata_Terrain_Mods_x.dds", MinimapTilePack.PagePathFor("Metadata/Terrain/Mods/x", 0));
        Assert.Equal("Minimap/Metadata_Terrain_Mods_x_2.dds", MinimapTilePack.PagePathFor("Metadata/Terrain/Mods/x", 2));
        Assert.Throws<ArgumentException>(() => MinimapTilePack.PackPathFor("Blank.tdt"));
        Assert.Throws<ArgumentException>(() => MinimapTilePack.PackPathFor("Metadata/Terrain/Blank.tgt"));
        Assert.Throws<ArgumentException>(() => MinimapTilePack.PackPathFor("/Metadata/Terrain/Mods/x/a.tdt"));
        Assert.Throws<ArgumentException>(() => MinimapTilePack.PackPathFor(@"C:\Metadata\Terrain\a.tdt"));
    }

    private static RgbaImage Solid(int w, int h, byte r) => RgbaImage.CreateSolid(w, h, r, 0, 0, 255);

    [Fact]
    public void Build_PacksEveryRotation_PerDirectory_WithStockInvariants()
    {
        RgbaImage one = Solid(40, 32, 10);
        RgbaImage[] four = [Solid(80, 70, 20), Solid(80, 70, 30), Solid(80, 70, 40), Solid(80, 70, 50)];
        IReadOnlyList<MinimapPackOutput> packs = MinimapAtlasBuilder.Build([
            new("Metadata/Terrain/Mods/r/tiles/a.tdt", [one]),
            new("Metadata/Terrain/Mods/r/tiles/b.tdt", four),
            new("Metadata/Terrain/Mods/r/other/c.tdt", [one]),
        ]);

        Assert.Equal(["Minimap/metadata_terrain_mods_r_tiles.mtp", "Minimap/metadata_terrain_mods_r_other.mtp"], packs.Select(p => p.PackPath));
        MinimapPackOutput tiles = packs[0];
        MinimapTilePack pack = MinimapTilePack.Read(tiles.PackBytes);
        Assert.Equal(["Minimap/Metadata_Terrain_Mods_r_tiles.dds"], pack.Images);
        Assert.Equal(8, pack.Entries.Count);
        Assert.Equal([0, 1, 2, 3, 0, 1, 2, 3], pack.Entries.Select(e => (int)e.Rotation));
        RgbaImage page = Assert.Single(tiles.Pages).Image;
        Assert.True(IsPow2(page.Width) && IsPow2(page.Height));
        foreach (MinimapTileEntry e in pack.Entries)
        {
            Assert.Equal(40 * e.Size, e.Right - e.Left);
            Assert.Equal(e.Height, e.Bottom - e.Top);
            Assert.True(e.Left >= 1 && e.Top >= 1 && e.Right < page.Width && e.Bottom < page.Height);
        }

        // a's single image serves all four rotations; b's four images sit in four places with their own pixels
        Assert.Single(pack.Entries.Take(4).Select(e => (e.Left, e.Top)).Distinct());
        Assert.Equal(1, pack.Entries[0].Size);
        Assert.Equal(4, pack.Entries.Skip(4).Select(e => (e.Left, e.Top)).Distinct().Count());
        for (int rot = 0; rot < 4; rot++)
        {
            MinimapTileEntry e = pack.Entries[4 + rot];
            Assert.Equal(2, e.Size);
            Assert.Equal(four[rot].Pixels[0], page.Pixels[(e.Top * page.Width + e.Left) * 4]);
            Assert.Equal(four[rot].Pixels[0], page.Pixels[((e.Bottom - 1) * page.Width + e.Right - 1) * 4]);
            Assert.Equal(0, page.Pixels[((e.Top - 1) * page.Width + e.Left) * 4 + 3]); // clear border
        }
    }

    [Fact]
    public void Build_SpillsOntoAnotherPage_WhenOnePageIsFull()
    {
        RgbaImage[] tall = Enumerable.Range(0, 5).Select(i => Solid(1000, 3000, (byte)(i + 1))).ToArray();
        MinimapPackOutput pack = Assert.Single(MinimapAtlasBuilder.Build(
            tall.Select((img, i) => new MinimapTileImages($"Metadata/Terrain/Mods/big/t{i}.tdt", [img])).ToList()));

        Assert.Equal(2, pack.Pages.Count);
        Assert.Equal(["Minimap/Metadata_Terrain_Mods_big.dds", "Minimap/Metadata_Terrain_Mods_big_1.dds"], pack.Pages.Select(p => p.Path));
        MinimapTilePack read = MinimapTilePack.Read(pack.PackBytes);
        Assert.Equal(pack.Pages.Select(p => p.Path), read.Images);
        Assert.Contains(read.Entries, e => e.ImageIndex == 1);
        Assert.All(pack.Pages, p => Assert.True(p.Image.Width <= MinimapAtlasBuilder.MaxPageSide && p.Image.Height <= MinimapAtlasBuilder.MaxPageSide));
    }

    [Fact]
    public void Build_RejectsBadWidths_ImageCounts_AndDuplicateTiles()
    {
        Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([new("Metadata/Terrain/M/a.tdt", [Solid(41, 32, 1)])]));
        Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([new("Metadata/Terrain/M/a.tdt", [Solid(40, 32, 1), Solid(40, 32, 1)])]));
        Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([new("Metadata/Terrain/M/a.tdt", [Solid(40, 32, 1), Solid(80, 32, 1), Solid(40, 32, 1), Solid(40, 32, 1)])]));
        Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([new("Metadata/Terrain/M/a.tdt", [Solid(40, 32, 1)]), new("Metadata/Terrain/M/A.tdt", [Solid(40, 32, 1)])]));
        Assert.Throws<ArgumentException>(() => MinimapAtlasBuilder.Build([new("Metadata/Terrain/M/a.tdt", [Solid(40, 4095, 1)])]));
    }

    [Fact]
    public void BuildMinimapCommand_WritesPackAndPage_FromAManifest()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lece-minimap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "a.png"), PureImageCodec.EncodePng(Solid(40, 32, 200)));
            File.WriteAllText(Path.Combine(dir, "tiles.json"), """{ "tiles": [ { "tdt": "Metadata/Terrain/Mods/m/a.tdt", "images": ["a.png"] } ] }""");
            string outDir = Path.Combine(dir, "out");

            Assert.Equal(0, Program.Main(["build-minimap", "--manifest", Path.Combine(dir, "tiles.json"), "--out", outDir]));

            MinimapTilePack pack = MinimapTilePack.Read(File.ReadAllBytes(Path.Combine(outDir, "Minimap", "metadata_terrain_mods_m.mtp")));
            Assert.Equal(4, pack.Entries.Count);
            string dds = Path.Combine(outDir, "Minimap", "Metadata_Terrain_Mods_m.dds");
            DdsValidationInfo info = DdsTextureConverter.Validate(File.ReadAllBytes(dds), File.ReadAllBytes(dds + ".header"));
            Assert.Equal(1, info.MipCount);
            RgbaImage page = PureImageCodec.DecodeDds(File.ReadAllBytes(dds));
            MinimapTileEntry e = pack.Entries[0];
            Assert.InRange(page.Pixels[((e.Top + 16) * page.Width + e.Left + 20) * 4], 190, 210);

            (string Json, string Error)[] bad =
            [
                ("""{ "tiles": [ { "tdt": "Metadata/Terrain/Mods/m/a.tdt" } ] }""", "('Metadata/Terrain/Mods/m/a.tdt') needs an \"images\" array"),
                ("""{ "tiles": [ { "tdt": "Metadata/Terrain/Mods/m/a.tdt", "images": ["a.png"], } ] }""", "is not valid JSON"),
                ("""{ "tiles": [ 3 ] }""", "tile #0 must be an object"),
                ("""{ "tiles": [ { "images": ["a.png"] } ] }""", "tile #0: \"tdt\" must be"),
                ("""{ "tiles": [ { "tdt": "Metadata/Terrain/Mods/m/a.tdt", "images": [null] } ] }""", "images[0] must be a file path string"),
                ("""{ "tiles": [] }""", "lists no tiles"),
                ("""[]""", "needs a \"tiles\" array"),
            ];
            TextWriter stderr = Console.Error;
            try
            {
                foreach ((string json, string error) in bad)
                {
                    File.WriteAllText(Path.Combine(dir, "bad.json"), json);
                    var captured = new StringWriter();
                    Console.SetError(captured);
                    Assert.Equal(2, Program.Main(["build-minimap", "--manifest", Path.Combine(dir, "bad.json"), "--out", outDir]));
                    Assert.Contains(error, captured.ToString());
                }
            }
            finally
            {
                Console.SetError(stderr);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Reads and writes back every stock pack when LECE_STOCK_MINIMAP points at an extracted <c>Minimap</c> folder.
    /// Game files are never part of the repository, so without the variable this test says it did not run.
    /// </summary>
    [Fact]
    public void StockPacks_WriteBackByteIdentical_WhenAvailable()
    {
        string? dir = Environment.GetEnvironmentVariable("LECE_STOCK_MINIMAP");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            output.WriteLine("SKIPPED: set LECE_STOCK_MINIMAP to an extracted stock Minimap folder (*.mtp + *.dds) to run this check.");
            return;
        }

        string[] files = Directory.GetFiles(dir, "*.mtp");
        // The archive's virtual paths are case-insensitive. Linux extractions can use lowercase names.
        var pages = Directory.EnumerateFiles(dir)
            .Select(file => "Minimap/" + Path.GetFileName(file))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        int entries = 0;
        foreach (string f in files)
        {
            byte[] bytes = File.ReadAllBytes(f);
            MinimapTilePack pack = MinimapTilePack.Read(bytes);
            Assert.Equal(bytes, pack.Write());
            Assert.All(pack.Entries, e => Assert.Equal("Minimap/" + Path.GetFileName(f), MinimapTilePack.PackPathFor(e.TdtPath), ignoreCase: true));
            Assert.All(pack.Images, i => Assert.True(pages.Contains(i), i));
            entries += pack.Entries.Count;
        }

        output.WriteLine($"{files.Length} stock packs, {entries} entries: all byte-identical after a read and write.");
        Assert.NotEmpty(files);
    }

    private static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;
}
