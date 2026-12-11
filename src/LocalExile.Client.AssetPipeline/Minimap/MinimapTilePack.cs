using System.Buffers.Binary;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Minimap;

/// <summary>
/// One image of a tile in a minimap tile pack: the rectangle on page <see cref="ImageIndex"/> that the minimap draws
/// for tile <see cref="TdtPath"/> placed at rotation <see cref="Rotation"/>. The rectangle is <c>40 * Size</c> pixels
/// wide and <see cref="Height"/> pixels tall, with the tile's ground diamond at its bottom.
/// </summary>
public sealed record MinimapTileEntry(
    string TdtPath,
    byte Rotation,
    byte ImageIndex,
    ushort Height,
    ushort Size,
    ushort Top,
    ushort Left,
    ushort Right,
    ushort Bottom,
    ushort Reserved = 0);

/// <summary>
/// A Path of Exile 3.29 minimap tile pack (<c>Minimap/&lt;tile directory&gt;.mtp</c>): the pages
/// (<c>Minimap/*.dds</c>) and, per tile file of one <c>.tdt</c> directory and rotation, the rectangle the minimap's
/// geometry layer draws. Layout (little-endian): <c>u32 version</c>; <c>u32 imageCount</c> and that many <c>u32</c>
/// character offsets of the page names; <c>u32 entryCount</c> and that many 20-byte entries (<c>u32</c> tdt name
/// offset, <c>u8</c> rotation, <c>u8</c> page, <c>u16</c> height, size, top, left, right, bottom, reserved); then
/// <c>u32</c> character count and the UTF-16LE string table of NUL-terminated names.
/// </summary>
public sealed class MinimapTilePack
{
    /// <summary>Width in pixels of one tile unit of <see cref="MinimapTileEntry.Size"/>.</summary>
    public const int PixelsPerSize = 40;

    private const int EntryBytes = 20;

    /// <summary>The format version; 1 in every stock file.</summary>
    public uint Version { get; init; } = 1;

    /// <summary>Page names, e.g. <c>Minimap/Metadata_Terrain.dds</c>.</summary>
    public List<string> Images { get; init; } = [];

    /// <summary>Tile images, in file order.</summary>
    public List<MinimapTileEntry> Entries { get; init; } = [];

    /// <summary>
    /// The pack the client looks up for a tile: <c>Minimap/</c> + the tile's directory in lower case with <c>/</c>
    /// replaced by <c>_</c> + <c>.mtp</c> (<c>Metadata/Terrain/Blank.tdt</c> → <c>Minimap/metadata_terrain.mtp</c>).
    /// </summary>
    public static string PackPathFor(string tdtPath)
    {
        string dir = TileDirectory(tdtPath);
        return "Minimap/" + dir.Replace('/', '_').ToLowerInvariant() + ".mtp";
    }

    /// <summary>Page <paramref name="page"/> of a tile directory: <c>Minimap/&lt;dir&gt;.dds</c>, then
    /// <c>&lt;dir&gt;_1.dds</c>, <c>_2</c>, ... (stock names keep the directory's case).</summary>
    public static string PagePathFor(string tdtDirectory, int page)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(page);
        string stem = "Minimap/" + tdtDirectory.Replace('\\', '/').Trim('/').Replace('/', '_');
        return page == 0 ? stem + ".dds" : $"{stem}_{page}.dds";
    }

    /// <summary>The directory part of a <c>.tdt</c> path (forward slashes, no trailing slash).</summary>
    public static string TileDirectory(string tdtPath)
    {
        string p = tdtPath.Replace('\\', '/');
        int slash = p.LastIndexOf('/');
        if (slash <= 0 || p.StartsWith('/') || p.Contains(':') || !p.EndsWith(".tdt", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{tdtPath}' is not a .tdt path inside a directory.", nameof(tdtPath));
        }

        return p[..slash];
    }

    /// <summary>Parses a <c>.mtp</c> file.</summary>
    public static MinimapTilePack Read(ReadOnlySpan<byte> data)
    {
        int o = 0;
        uint version = U32(data, ref o);
        if (version != 1) throw new InvalidDataException($".mtp version {version} is not supported (expected 1).");
        int imageCount = Count(U32(data, ref o), 4, data.Length - o);
        if (imageCount is < 1 or > 256) throw new InvalidDataException($".mtp page count {imageCount} is outside 1..256.");
        var imageOffsets = new uint[imageCount];
        for (int i = 0; i < imageCount; i++) imageOffsets[i] = U32(data, ref o);
        int entryCount = Count(U32(data, ref o), EntryBytes, data.Length - o);
        var raw = new (uint Name, byte Rot, byte Img, ushort[] V)[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            uint name = U32(data, ref o);
            byte rot = data[o];
            if (rot > 3) throw new InvalidDataException($".mtp entry {i} has rotation {rot} (expected 0..3).");
            byte img = data[o + 1];
            o += 2;
            var v = new ushort[7];
            for (int k = 0; k < 7; k++)
            {
                v[k] = BinaryPrimitives.ReadUInt16LittleEndian(data[o..]);
                o += 2;
            }

            raw[i] = (name, rot, img, v);
        }

        int chars = Count(U32(data, ref o), 2, data.Length - o);
        string table = Encoding.Unicode.GetString(data.Slice(o, chars * 2));
        o += chars * 2;
        if (o != data.Length)
        {
            throw new InvalidDataException($".mtp has {data.Length - o} bytes after its string table.");
        }

        var pack = new MinimapTilePack { Version = version };
        foreach (uint off in imageOffsets) pack.Images.Add(At(table, off));
        foreach (var (name, rot, img, v) in raw)
        {
            if (img >= imageCount)
            {
                throw new InvalidDataException($".mtp entry names page {img}, but the file has {imageCount}.");
            }

            pack.Entries.Add(new MinimapTileEntry(At(table, name), rot, img, v[0], v[1], v[2], v[3], v[4], v[5], v[6]));
        }

        return pack;
    }

    /// <summary>
    /// Writes the pack. The string table holds each name once, in first-use order: the first page, then per entry its
    /// page (when first used) and its tile, then any page no entry uses. That is the order of all 896 stock files of
    /// 3.29.3d, so a stock file read and written again is byte-identical.
    /// </summary>
    public byte[] Write()
    {
        if (Version != 1) throw new InvalidOperationException($".mtp version {Version} is not supported (expected 1).");
        if (Images.Count == 0) throw new InvalidOperationException("A minimap tile pack needs at least one page.");
        if (Images.Count > byte.MaxValue + 1) throw new InvalidOperationException($"{Images.Count} pages; at most 256 fit the page index.");
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        var table = new StringBuilder();

        int Add(string s)
        {
            if (s.Contains('\0')) throw new InvalidOperationException($"Name '{s}' contains a NUL character.");
            if (!offsets.TryGetValue(s, out int at))
            {
                at = table.Length;
                offsets[s] = at;
                table.Append(s).Append('\0');
            }

            return at;
        }

        Add(Images[0]);
        foreach (MinimapTileEntry e in Entries)
        {
            if (e.Rotation > 3) throw new InvalidOperationException($"Entry for '{e.TdtPath}' has rotation {e.Rotation} (expected 0..3).");
            if (e.ImageIndex >= Images.Count)
            {
                throw new InvalidOperationException($"Entry for '{e.TdtPath}' names page {e.ImageIndex}, but the pack has {Images.Count}.");
            }

            Add(Images[e.ImageIndex]);
            Add(e.TdtPath);
        }

        foreach (string image in Images) Add(image);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(Version);
        w.Write(Images.Count);
        foreach (string image in Images) w.Write(offsets[image]);
        w.Write(Entries.Count);
        foreach (MinimapTileEntry e in Entries)
        {
            w.Write(offsets[e.TdtPath]);
            w.Write(e.Rotation);
            w.Write(e.ImageIndex);
            foreach (ushort v in new[] { e.Height, e.Size, e.Top, e.Left, e.Right, e.Bottom, e.Reserved }) w.Write(v);
        }

        w.Write(table.Length);
        w.Write(Encoding.Unicode.GetBytes(table.ToString()));
        w.Flush();
        return ms.ToArray();
    }

    private static uint U32(ReadOnlySpan<byte> data, ref int o)
    {
        if (o + 4 > data.Length) throw new InvalidDataException($".mtp is truncated at byte {o}.");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data[o..]);
        o += 4;
        return v;
    }

    private static int Count(uint count, int itemBytes, int left)
    {
        if (count > (uint)(left / itemBytes)) throw new InvalidDataException($".mtp count {count} does not fit the {left} bytes left.");
        return (int)count;
    }

    private static string At(string table, uint offset)
    {
        if (offset >= table.Length) throw new InvalidDataException($".mtp name offset {offset} is outside its {table.Length}-character string table.");
        int end = table.IndexOf('\0', (int)offset);
        if (end < 0) throw new InvalidDataException($".mtp name at {offset} has no terminating NUL.");
        return table[(int)offset..end];
    }
}
