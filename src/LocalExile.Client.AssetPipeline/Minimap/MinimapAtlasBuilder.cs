using LocalExile.Client.AssetPipeline.Dds;

namespace LocalExile.Client.AssetPipeline.Minimap;

/// <summary>
/// The minimap images of one tile (<c>.tdt</c>): one image per rotation 0..3, or a single image used for all four.
/// Each image is <c>40 * size</c> pixels wide (size = the tile's minimap size) and as tall as the tile's drawing; the
/// tile's ground diamond sits at the bottom of the image.
/// </summary>
public sealed record MinimapTileImages(string TdtPath, IReadOnlyList<RgbaImage> Rotations);

/// <summary>A built minimap tile pack: its <c>.mtp</c> path and bytes, and its pages (virtual path, image).</summary>
public sealed record MinimapPackOutput(string PackPath, byte[] PackBytes, IReadOnlyList<(string Path, RgbaImage Image)> Pages);

/// <summary>
/// Packs the minimap images of new tiles into the files the client's minimap geometry layer reads: one
/// <c>.mtp</c> per tile directory plus its pages, laid out as stock packs are (1 pixel of clear border around each
/// image, power-of-two pages without mipmaps, at most <see cref="MaxPageSide"/> pixels a side).
/// </summary>
public static class MinimapAtlasBuilder
{
    /// <summary>The largest page side; a directory whose images do not fit one page gets more pages.</summary>
    public const int MaxPageSide = 4096;

    private const int Pad = 1;

    /// <summary>Builds one pack per tile directory, in the order the directories first appear in <paramref name="tiles"/>.</summary>
    public static IReadOnlyList<MinimapPackOutput> Build(IReadOnlyList<MinimapTileImages> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var byDir = new List<(string Dir, List<MinimapTileImages> Tiles)>();
        foreach (MinimapTileImages t in tiles)
        {
            if (!seen.Add(t.TdtPath.Replace('\\', '/'))) throw new ArgumentException($"Tile '{t.TdtPath}' is listed twice.");
            if (t.Rotations.Count is not (1 or 4))
            {
                throw new ArgumentException($"Tile '{t.TdtPath}' has {t.Rotations.Count} images; give 1 (used for every rotation) or 4 (rotation 0..3).");
            }

            int size = SizeOf(t.TdtPath, t.Rotations[0]);
            foreach (RgbaImage image in t.Rotations)
            {
                if (SizeOf(t.TdtPath, image) != size) throw new ArgumentException($"Tile '{t.TdtPath}': its images differ in width.");
                if (image.Height > MaxPageSide - 2 * Pad || image.Height > ushort.MaxValue)
                {
                    throw new ArgumentException($"Tile '{t.TdtPath}': an image {image.Height} px tall does not fit a {MaxPageSide} px page.");
                }
            }

            string dir = MinimapTilePack.TileDirectory(t.TdtPath);
            int k = byDir.FindIndex(d => string.Equals(d.Dir, dir, StringComparison.OrdinalIgnoreCase));
            if (k < 0) byDir.Add((dir, [t]));
            else byDir[k].Tiles.Add(t);
        }

        // Flattening directories and suffixing extra pages can map different directories to the same file.
        // Check every output before returning anything to the CLI so no pack or page is silently overwritten.
        var outputs = new List<MinimapPackOutput>(byDir.Count);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, group) in byDir)
        {
            MinimapPackOutput pack = BuildDirectory(dir, group);
            foreach (string path in pack.Pages.Select(p => p.Path).Prepend(pack.PackPath))
            {
                if (!owners.TryAdd(path, dir))
                {
                    throw new ArgumentException($"Tile directories '{owners[path]}' and '{dir}' both produce '{path}'.");
                }
            }

            outputs.Add(pack);
        }

        return outputs;
    }

    private static int SizeOf(string tdt, RgbaImage image)
    {
        if (image.Width % MinimapTilePack.PixelsPerSize != 0 || image.Width / MinimapTilePack.PixelsPerSize > ushort.MaxValue)
        {
            throw new ArgumentException($"Tile '{tdt}': an image is {image.Width} px wide; minimap tile images are 40 px per tile unit (40, 80, 120, ...).");
        }

        return image.Width / MinimapTilePack.PixelsPerSize;
    }

    private static MinimapPackOutput BuildDirectory(string dir, List<MinimapTileImages> tiles)
    {
        // one rectangle per distinct image (a single image serves all four rotations)
        var images = new List<RgbaImage>();
        var distinct = new HashSet<RgbaImage>(ReferenceEqualityComparer.Instance);
        foreach (MinimapTileImages t in tiles)
        {
            foreach (RgbaImage image in t.Rotations)
            {
                if (distinct.Add(image)) images.Add(image);
            }
        }

        int maxWidth = images.Max(i => i.Width) + 2 * Pad;
        if (maxWidth > MaxPageSide) throw new ArgumentException($"Directory '{dir}': an image is wider than a {MaxPageSide} px page.");
        long area = images.Sum(i => (long)(i.Width + 2 * Pad) * (i.Height + 2 * Pad));
        int side = Math.Clamp(NextPow2(Math.Max(maxWidth, (int)Math.Ceiling(Math.Sqrt(area)))), 4, MaxPageSide);

        // shelf packing, tallest first; a shelf that would pass the page's bottom starts the next page
        var placed = new Dictionary<RgbaImage, (int Page, int Left, int Top)>(ReferenceEqualityComparer.Instance);
        var pageHeights = new List<int> { 0 };
        int x = 0, y = 0, shelf = 0;
        foreach (RgbaImage image in images.OrderByDescending(i => i.Height))
        {
            int w = image.Width + 2 * Pad, h = image.Height + 2 * Pad;
            if (x + w > side)
            {
                y += shelf;
                x = shelf = 0;
            }

            if (y + h > MaxPageSide)
            {
                if (pageHeights.Count > byte.MaxValue) throw new ArgumentException($"Directory '{dir}' needs more than 256 pages.");
                pageHeights.Add(0);
                x = y = shelf = 0;
            }

            placed[image] = (pageHeights.Count - 1, x + Pad, y + Pad);
            x += w;
            shelf = Math.Max(shelf, h);
            pageHeights[^1] = Math.Max(pageHeights[^1], y + h);
        }

        var pack = new MinimapTilePack();
        var pages = new List<(string, RgbaImage)>();
        for (int p = 0; p < pageHeights.Count; p++)
        {
            int height = Math.Max(4, NextPow2(pageHeights[p]));
            pages.Add((MinimapTilePack.PagePathFor(dir, p), new RgbaImage(side, height, new byte[side * height * 4])));
            pack.Images.Add(MinimapTilePack.PagePathFor(dir, p));
        }

        foreach (var (image, (page, left, top)) in placed)
        {
            Blit(pages[page].Item2, image, left, top);
        }

        foreach (MinimapTileImages t in tiles)
        {
            for (int rot = 0; rot < 4; rot++)
            {
                RgbaImage image = t.Rotations[t.Rotations.Count == 1 ? 0 : rot];
                var (page, left, top) = placed[image];
                pack.Entries.Add(new MinimapTileEntry(t.TdtPath.Replace('\\', '/'), (byte)rot, (byte)page, (ushort)image.Height,
                    (ushort)(image.Width / MinimapTilePack.PixelsPerSize), (ushort)top, (ushort)left,
                    (ushort)(left + image.Width), (ushort)(top + image.Height)));
            }
        }

        return new MinimapPackOutput(MinimapTilePack.PackPathFor(tiles[0].TdtPath), pack.Write(), pages);
    }

    private static void Blit(RgbaImage page, RgbaImage image, int left, int top)
    {
        for (int row = 0; row < image.Height; row++)
        {
            Buffer.BlockCopy(image.Pixels, row * image.Width * 4, page.Pixels, ((top + row) * page.Width + left) * 4, image.Width * 4);
        }
    }

    private static int NextPow2(int v)
    {
        int p = 1;
        while (p < v) p <<= 1;
        return p;
    }
}
