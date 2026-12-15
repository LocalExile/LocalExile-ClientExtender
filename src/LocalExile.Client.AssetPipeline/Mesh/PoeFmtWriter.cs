using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Mesh;

public readonly record struct PoeFmtVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector3 Tangent,
    float Handedness,
    Vector2 Uv);

public sealed record PoeFmtShape(
    string Name,
    string MaterialPath,
    uint FirstIndex,
    uint IndexCount);

public sealed record PoeFmtAttachment(
    byte Flags,
    string Name,
    IReadOnlyList<Vector3> Points);

public sealed record PoeFmtMesh(
    byte Version,
    ushort LodVersion,
    uint Flags,
    PoeBounds Bounds,
    IReadOnlyList<PoeFmtVertex> Vertices,
    IReadOnlyList<uint> Indices,
    IReadOnlyList<PoeFmtShape> Shapes,
    IReadOnlyList<PoeFmtAttachment> Attachments)
{
    public int LodCount { get; init; } = 1;

    /// <summary>Light records in a version 6 to 8 file. They are counted, not returned.</summary>
    public int LightCount { get; init; }
}

public sealed record FmtValidationInfo(
    byte Version,
    ushort LodVersion,
    uint Flags,
    int VertexCount,
    int TriangleCount,
    IReadOnlyList<PoeFmtShape> Shapes,
    PoeBounds Bounds,
    int AttachmentCount);

/// <summary>
/// Reads, writes, inspects, and round-trip validates Path of Exile 3.29.3d static mesh <c>.fmt</c>
/// (version 9 <c>DOLm</c> lver=4, 24-byte vertices with flags <c>0x0238</c>) and matching <c>.fmt.header</c> files,
/// verified byte-for-byte against stock 3.29.3d <c>.fmt</c> and <c>.fmt.header</c> assets.
/// </summary>
public static class PoeFmtWriter
{
    public const byte FmtVersion = 9;
    public const uint DolmMagic = 0x6D4C4F44u; // "DOLm"
    public const ushort DefaultLodVersion = 4;
    public const uint DefaultVertexFlags = 0x00000238u; // pos(0x200) | tangent(0x20) | normal(0x10) | uv0(0x08)
    public const int DefaultVertexStride = 24;

    public static (byte[] FmtBytes, byte[] HeaderBytes) Write(
        IReadOnlyList<PoeFmtVertex> vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<PoeFmtShape> shapes,
        PoeBounds? bounds = null,
        IReadOnlyList<PoeFmtAttachment>? attachments = null)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(shapes);

        if (vertices.Count == 0)
        {
            throw new ArgumentException("FMT must contain at least one vertex.", nameof(vertices));
        }

        if (indices.Count == 0 || indices.Count % 3 != 0)
        {
            throw new ArgumentException("FMT index count must be a positive multiple of 3.", nameof(indices));
        }

        if (shapes.Count == 0)
        {
            throw new ArgumentException("FMT must contain at least one shape.", nameof(shapes));
        }

        if (shapes.Count > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(shapes), $"FMT shape count {shapes.Count} exceeds ushort.MaxValue.");
        }

        IReadOnlyList<PoeFmtAttachment> actualAttachments = attachments ?? [];
        int totalAttachmentPoints = 0;
        foreach (PoeFmtAttachment att in actualAttachments)
        {
            if (att.Points.Count > byte.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(attachments), $"Attachment '{att.Name}' point count {att.Points.Count} exceeds 255.");
            }

            totalAttachmentPoints += att.Points.Count;
        }

        if (actualAttachments.Count > byte.MaxValue || totalAttachmentPoints > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(attachments), "FMT attachment count and total point count must each fit in a byte.");
        }

        PoeFmtVertex[] vertexArr = vertices is PoeFmtVertex[] arr ? arr : [.. vertices];
        PoeBounds actualBounds = bounds ?? ComputeBounds(vertexArr);

        uint totalShapeIndices = 0;
        foreach (PoeFmtShape s in shapes)
        {
            if ((ulong)s.FirstIndex + s.IndexCount > (ulong)indices.Count)
            {
                throw new ArgumentException($"Shape '{s.Name}' range [{s.FirstIndex}..{s.FirstIndex + s.IndexCount}) exceeds index count {indices.Count}.", nameof(shapes));
            }

            totalShapeIndices += s.IndexCount;
        }

        if (totalShapeIndices != (uint)indices.Count)
        {
            throw new ArgumentException($"Shape index counts sum to {totalShapeIndices}, expected {indices.Count}.", nameof(shapes));
        }

        byte[] fmtBytes = BuildFmtV9(vertexArr, indices, shapes, actualBounds, actualAttachments, (byte)totalAttachmentPoints);
        byte[] headerBytes = BuildFmtHeader(vertexArr.Length, indices.Count, shapes, actualBounds, actualAttachments);
        return (fmtBytes, headerBytes);
    }

    public static PoeBounds ComputeBounds(ReadOnlySpan<PoeFmtVertex> vertices)
    {
        if (vertices.IsEmpty)
        {
            return new PoeBounds(0, 0, 0, 0, 0, 0);
        }

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;

        foreach (PoeFmtVertex v in vertices)
        {
            if (v.Position.X < minX) minX = v.Position.X;
            if (v.Position.X > maxX) maxX = v.Position.X;
            if (v.Position.Y < minY) minY = v.Position.Y;
            if (v.Position.Y > maxY) maxY = v.Position.Y;
            if (v.Position.Z < minZ) minZ = v.Position.Z;
            if (v.Position.Z > maxZ) maxZ = v.Position.Z;
        }

        return new PoeBounds(minX, maxX, minY, maxY, minZ, maxZ);
    }

    /// <summary>
    /// Full binary reader for PoE 3.29.3d version 9 <c>DOLm</c> <c>.fmt</c> static meshes, and for the older versions 6 to 8
    /// that about half of the stock static meshes still use (one level; <see cref="PoeFmtMesh.LodVersion"/> is 0 for them).
    /// Reads the vertices/indices of level <paramref name="lod"/> (0 = full detail), shape/material submeshes, optional attachment entries,
    /// and bounding box; <see cref="PoeFmtMesh.LodCount"/> reports how many levels the file has. Lights are not returned.
    /// </summary>
    public static PoeFmtMesh Read(ReadOnlySpan<byte> fmtBytes, int lod = 0)
    {
        if (!fmtBytes.IsEmpty && fmtBytes[0] is >= 6 and <= 8)
        {
            return ReadLegacy(fmtBytes, lod);
        }

        if (fmtBytes.Length < 44)
        {
            throw new InvalidDataException($"FMT file too short ({fmtBytes.Length} bytes).");
        }

        byte version = fmtBytes[0];
        if (version != FmtVersion)
        {
            throw new InvalidDataException($"PoeFmtWriter.Read supports FMT v6 to v{FmtVersion}; got v{version}.");
        }

        ushort shapeCount = BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(1, 2));
        byte d0Count = fmtBytes[3];
        byte d0TotalPoints = fmtBytes[4];

        var bounds = new PoeBounds(
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(7, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(11, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(15, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(19, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(23, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(27, 4)));

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(31, 4));
        if (magic != DolmMagic)
        {
            throw new InvalidDataException($"Missing 'DOLm' magic in FMT v9 (got 0x{magic:X8}).");
        }

        ushort lodVer = BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(35, 2));
        byte levels = fmtBytes[37];
        ushort lodShapes = BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(38, 2));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(40, 4));

        if (lodShapes != shapeCount)
        {
            throw new InvalidDataException($"FMT DOLm shape count ({lodShapes}) does not match header shape count ({shapeCount}).");
        }

        int pos = 44;
        var levelCounts = new (uint Tris, uint Verts)[levels];
        for (int lv = 0; lv < levels; lv++)
        {
            EnsureAvailable(fmtBytes, pos, 8, $"FMT DOLm level {lv} counts");
            uint tris = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
            uint verts = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 4, 4));
            levelCounts[lv] = (tris, verts);
            pos += 8;
        }

        if (lod < 0 || lod >= Math.Max(1, (int)levels))
        {
            throw new ArgumentOutOfRangeException(nameof(lod), lod, $"FMT has {levels} LOD level(s).");
        }

        int stride = ComputeVertexStride(flags);
        var lodRanges = new (uint First, uint Count)[shapeCount];
        uint[] lodIndices = [];
        PoeFmtVertex[] lodVertices = [];

        for (int lv = 0; lv < levels; lv++)
        {
            (uint tris, uint verts) = levelCounts[lv];
            EnsureAvailable(fmtBytes, pos, lodShapes * 8, $"FMT DOLm level {lv} shape ranges");
            uint rangeSum = 0;
            for (int s = 0; s < lodShapes; s++)
            {
                uint fi = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
                uint ic = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 4, 4));
                if (lv == lod)
                {
                    lodRanges[s] = (fi, ic);
                }

                rangeSum += ic;
                pos += 8;
            }

            uint expectedIndices = checked(tris * 3u);
            if (rangeSum != expectedIndices)
            {
                throw new InvalidDataException($"FMT level {lv} shape index sum ({rangeSum}) != 3 * triangles ({expectedIndices}).");
            }

            int idxWidth = verts > 0xFFFFu ? 4 : 2;
            int idxBytes = checked((int)(expectedIndices * (uint)idxWidth));
            EnsureAvailable(fmtBytes, pos, idxBytes, $"FMT DOLm level {lv} indices");

            if (lv == lod)
            {
                lodIndices = new uint[expectedIndices];
                for (int i = 0; i < lodIndices.Length; i++)
                {
                    uint idx = idxWidth == 2
                        ? BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(pos + (i * 2), 2))
                        : BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + (i * 4), 4));
                    if (idx >= verts)
                    {
                        throw new InvalidDataException($"FMT index {idx} out of range for {verts} vertices.");
                    }

                    lodIndices[i] = idx;
                }
            }

            pos += idxBytes;

            int vertBytes = checked((int)(verts * (uint)stride));
            EnsureAvailable(fmtBytes, pos, vertBytes, $"FMT DOLm level {lv} vertices");

            if (lv == lod)
            {
                lodVertices = DecodeVertices(fmtBytes.Slice(pos, vertBytes), checked((int)verts), flags, stride);
            }

            pos += vertBytes;

            if (lodVer > 3)
            {
                EnsureAvailable(fmtBytes, pos, 4, $"FMT DOLm level {lv} lookup grid count");
                uint gridN = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
                int gridBytes = checked((int)(gridN * gridN * (uint)idxWidth));
                pos += 4;
                EnsureAvailable(fmtBytes, pos, gridBytes, $"FMT DOLm level {lv} lookup grid");
                pos += gridBytes;
            }
        }

        // Shape string offsets: shapeCount * (u32 nameCharOffset, u32 matCharOffset)
        EnsureAvailable(fmtBytes, pos, shapeCount * 8, "FMT shape string offsets");
        var shapeOffsets = new (uint NameOff, uint MatOff)[shapeCount];
        for (int s = 0; s < shapeCount; s++)
        {
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
            uint matOff = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 4, 4));
            shapeOffsets[s] = (nameOff, matOff);
            pos += 8;
        }

        // Optional attachment (d0) records: d0Count * (byte flags, byte ptCount, u32 nameCharOffset) + d0TotalPoints * 12B float3
        EnsureAvailable(fmtBytes, pos, d0Count * 6, "FMT attachment headers");
        var d0Headers = new (byte Flags, byte PointCount, uint NameOff)[d0Count];
        int countedPoints = 0;
        for (int i = 0; i < d0Count; i++)
        {
            byte attFlags = fmtBytes[pos];
            byte ptCount = fmtBytes[pos + 1];
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 2, 4));
            d0Headers[i] = (attFlags, ptCount, nameOff);
            countedPoints += ptCount;
            pos += 6;
        }

        if (countedPoints != d0TotalPoints)
        {
            throw new InvalidDataException($"FMT attachment point sum ({countedPoints}) != header d0 point count ({d0TotalPoints}).");
        }

        EnsureAvailable(fmtBytes, pos, d0TotalPoints * 12, "FMT attachment points");
        var d0PointLists = new Vector3[d0Count][];
        for (int i = 0; i < d0Count; i++)
        {
            int pc = d0Headers[i].PointCount;
            var pts = new Vector3[pc];
            for (int p = 0; p < pc; p++)
            {
                pts[p] = new Vector3(
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos + 4, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos + 8, 4)));
                pos += 12;
            }

            d0PointLists[i] = pts;
        }

        // UTF-16LE NUL-terminated string table: u32 charCount + charCount * 2 bytes
        EnsureAvailable(fmtBytes, pos, 4, "FMT string table length");
        int stringChars = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4)));
        pos += 4;
        int stringBytes = checked(stringChars * 2);
        EnsureAvailable(fmtBytes, pos, stringBytes, "FMT string table payload");
        string stringTable = Encoding.Unicode.GetString(fmtBytes.Slice(pos, stringBytes));
        pos += stringBytes;

        if (pos != fmtBytes.Length)
        {
            throw new InvalidDataException($"FMT trailing bytes mismatch: consumed {pos} of {fmtBytes.Length} bytes.");
        }

        var shapes = new List<PoeFmtShape>(shapeCount);
        for (int s = 0; s < shapeCount; s++)
        {
            string shapeName = ReadNullTerminatedString(stringTable, shapeOffsets[s].NameOff);
            string matPath = ReadNullTerminatedString(stringTable, shapeOffsets[s].MatOff);
            (uint fi, uint ic) = levels > 0 ? lodRanges[s] : (0u, 0u);
            shapes.Add(new PoeFmtShape(shapeName, matPath, fi, ic));
        }

        var attachments = new List<PoeFmtAttachment>(d0Count);
        for (int i = 0; i < d0Count; i++)
        {
            string attName = ReadNullTerminatedString(stringTable, d0Headers[i].NameOff);
            attachments.Add(new PoeFmtAttachment(d0Headers[i].Flags, attName, d0PointLists[i]));
        }

        return new PoeFmtMesh(
            version,
            lodVer,
            flags,
            bounds,
            lodVertices,
            lodIndices,
            shapes,
            attachments)
        {
            LodCount = levels,
        };
    }

    /// <summary>
    /// Inspects any PoE 3.29.3d <c>.fmt</c> file (v9 <c>DOLm</c> and the older v6-v8 static meshes, all read in full).
    /// </summary>
    public static FmtValidationInfo Inspect(ReadOnlySpan<byte> fmtBytes)
    {
        if (fmtBytes.Length < 39)
        {
            throw new InvalidDataException($"FMT file too short ({fmtBytes.Length} bytes).");
        }

        byte version = fmtBytes[0];
        if (version is >= 6 and <= FmtVersion)
        {
            PoeFmtMesh mesh = Read(fmtBytes);
            return new FmtValidationInfo(
                mesh.Version,
                mesh.LodVersion,
                mesh.Flags,
                mesh.Vertices.Count,
                mesh.Indices.Count / 3,
                mesh.Shapes,
                mesh.Bounds,
                mesh.Attachments.Count);
        }

        throw new InvalidDataException($"Unsupported FMT version {version}.");
    }

    // Versions 6 to 8 (checked on all 18,849 stock v6-v8 files of 3.29.3d): version(1), triangles(4), vertices(4), shapes(2),
    // attachment groups(1), attachment points(2), lights(1), bounds[6](24); v8 only: extra vertex flags(4), observed 0 or 1;
    // per shape (name offset(4), material offset(4), first triangle(4)); per group (flags(1), point count(1), name offset(4));
    // indices (u16, u32 above 65535 vertices); vertices (flags 0x238 before v8: 24 bytes); points; lights (0x53 bytes in v6,
    // 0x57 after); the UTF-16 string table. Shapes run from their first triangle to the next shape's.
    // Normal and tangent bytes are v9's with the top bit flipped (128 is zero; the handedness byte is 1 / 255 where v9 has
    // 129 / 127): on 900 stock v6-v8 files decoded that way the normals are unit length (median 1.0, 1.08 read as v9).
    private static PoeFmtMesh ReadLegacy(ReadOnlySpan<byte> fmtBytes, int lod)
    {
        if (lod != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lod), lod, "FMT has 1 LOD level(s).");
        }

        byte version = fmtBytes[0];
        EnsureAvailable(fmtBytes, 0, 39, $"FMT v{version} header");
        uint rawTris = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(1, 4));
        uint rawVerts = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(5, 4));
        // Bounds the counts so the byte-size products below fit in an int; EnsureAvailable then checks them against the file.
        if (rawTris > int.MaxValue / 12 || rawVerts > int.MaxValue / 64)
        {
            throw new InvalidDataException($"FMT v{version} counts out of range ({rawTris} triangles, {rawVerts} vertices).");
        }

        int triCount = (int)rawTris;
        int vertCount = (int)rawVerts;
        int shapeCount = BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(9, 2));
        byte groupCount = fmtBytes[11];
        int pointCount = BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(12, 2));
        byte lightCount = fmtBytes[14];
        var bounds = new PoeBounds(
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(15, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(19, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(23, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(27, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(31, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(35, 4)));

        int pos = 39;
        uint flags = vertCount == 0 ? 0u : DefaultVertexFlags;
        if (version == 8)
        {
            EnsureAvailable(fmtBytes, pos, 4, "FMT v8 vertex flags");
            uint extra = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
            if (extra > 1)
            {
                throw new InvalidDataException($"Unsupported FMT v8 vertex flags 0x{extra:X}.");
            }

            flags |= extra;
            pos += 4;
        }

        EnsureAvailable(fmtBytes, pos, shapeCount * 12, $"FMT v{version} shape table");
        var shapeRows = new (uint NameOff, uint MatOff, uint FirstTri)[shapeCount];
        for (int s = 0; s < shapeCount; s++)
        {
            uint first = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 8, 4));
            if (first > (uint)triCount || (s == 0 ? first != 0 : first < shapeRows[s - 1].FirstTri))
            {
                throw new InvalidDataException($"FMT v{version} shape {s} starts at triangle {first}: the first shape must start at 0, the others at or after the previous one and at most {triCount}.");
            }

            shapeRows[s] = (BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4)), BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 4, 4)), first);
            pos += 12;
        }

        if (shapeCount == 0 && triCount != 0)
        {
            throw new InvalidDataException($"FMT v{version} has {triCount} triangles and no shape.");
        }

        EnsureAvailable(fmtBytes, pos, groupCount * 6, $"FMT v{version} attachment headers");
        var groups = new (byte Flags, byte PointCount, uint NameOff)[groupCount];
        int countedPoints = 0;
        for (int i = 0; i < groupCount; i++)
        {
            groups[i] = (fmtBytes[pos], fmtBytes[pos + 1], BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + 2, 4)));
            countedPoints += groups[i].PointCount;
            pos += 6;
        }

        if (countedPoints != pointCount)
        {
            throw new InvalidDataException($"FMT attachment point sum ({countedPoints}) != header point count ({pointCount}).");
        }

        int idxWidth = vertCount > 0xFFFF ? 4 : 2;
        int indexCount = triCount * 3;
        EnsureAvailable(fmtBytes, pos, indexCount * idxWidth, $"FMT v{version} indices");
        uint[] indices = new uint[indexCount];
        for (int i = 0; i < indexCount; i++)
        {
            uint idx = idxWidth == 2
                ? BinaryPrimitives.ReadUInt16LittleEndian(fmtBytes.Slice(pos + (i * 2), 2))
                : BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos + (i * 4), 4));
            if (idx >= (uint)vertCount)
            {
                throw new InvalidDataException($"FMT index {idx} out of range for {vertCount} vertices.");
            }

            indices[i] = idx;
        }

        pos += indexCount * idxWidth;
        int stride = ComputeVertexStride(flags);
        EnsureAvailable(fmtBytes, pos, vertCount * stride, $"FMT v{version} vertices");
        byte[] vertexBytes = fmtBytes.Slice(pos, vertCount * stride).ToArray();
        for (int o = 0; o < vertexBytes.Length; o += stride)
        {
            for (int k = 12; k < 20; k++)
            {
                vertexBytes[o + k] ^= 0x80; // normal and tangent, laid out right after the position (flags 0x238 always set)
            }
        }

        PoeFmtVertex[] vertices = DecodeVertices(vertexBytes, vertCount, flags, stride);
        pos += vertCount * stride;

        EnsureAvailable(fmtBytes, pos, pointCount * 12, "FMT attachment points");
        var pointLists = new Vector3[groupCount][];
        for (int i = 0; i < groupCount; i++)
        {
            var pts = new Vector3[groups[i].PointCount];
            for (int p = 0; p < pts.Length; p++)
            {
                pts[p] = new Vector3(
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos + 4, 4)),
                    BinaryPrimitives.ReadSingleLittleEndian(fmtBytes.Slice(pos + 8, 4)));
                pos += 12;
            }

            pointLists[i] = pts;
        }

        int lightBytes = lightCount * (version == 6 ? 0x53 : 0x57);
        EnsureAvailable(fmtBytes, pos, lightBytes, $"FMT v{version} lights");
        pos += lightBytes;

        EnsureAvailable(fmtBytes, pos, 4, "FMT string table length");
        uint stringChars = BinaryPrimitives.ReadUInt32LittleEndian(fmtBytes.Slice(pos, 4));
        pos += 4;
        if (stringChars > (uint)(fmtBytes.Length - pos) / 2)
        {
            throw new InvalidDataException($"Truncated data in FMT string table payload (need {stringChars} UTF-16 units at {pos}, length={fmtBytes.Length}).");
        }

        string stringTable = Encoding.Unicode.GetString(fmtBytes.Slice(pos, (int)stringChars * 2));
        pos += (int)stringChars * 2;
        if (pos != fmtBytes.Length)
        {
            throw new InvalidDataException($"FMT trailing bytes mismatch: consumed {pos} of {fmtBytes.Length} bytes.");
        }

        var shapes = new List<PoeFmtShape>(shapeCount);
        for (int s = 0; s < shapeCount; s++)
        {
            uint end = s + 1 < shapeCount ? shapeRows[s + 1].FirstTri : (uint)triCount;
            shapes.Add(new PoeFmtShape(
                ReadNullTerminatedString(stringTable, shapeRows[s].NameOff),
                ReadNullTerminatedString(stringTable, shapeRows[s].MatOff),
                shapeRows[s].FirstTri * 3,
                (end - shapeRows[s].FirstTri) * 3));
        }

        var attachments = new List<PoeFmtAttachment>(groupCount);
        for (int i = 0; i < groupCount; i++)
        {
            attachments.Add(new PoeFmtAttachment(groups[i].Flags, ReadNullTerminatedString(stringTable, groups[i].NameOff), pointLists[i]));
        }

        return new PoeFmtMesh(version, 0, flags, bounds, vertices, indices, shapes, attachments) { LightCount = lightCount };
    }

    /// <summary>
    /// Round-trip parses and cross-checks a <c>.fmt</c> + <c>.fmt.header</c> pair against PoE 3.29.3d invariants.
    /// </summary>
    public static FmtValidationInfo Validate(ReadOnlySpan<byte> fmtBytes, ReadOnlySpan<byte> headerBytes)
    {
        PoeFmtMesh mesh = Read(fmtBytes);
        ValidateHeader(mesh, headerBytes, mesh.Version < FmtVersion ? mesh.LightCount : null);

        return new FmtValidationInfo(
            mesh.Version,
            mesh.LodVersion,
            mesh.Flags,
            mesh.Vertices.Count,
            mesh.Indices.Count / 3,
            mesh.Shapes,
            mesh.Bounds,
            mesh.Attachments.Count);
    }

    private static void ValidateHeader(PoeFmtMesh mesh, ReadOnlySpan<byte> headerBytes, int? legacyLightCount)
    {
        if (headerBytes.Length < 77)
        {
            throw new InvalidDataException($".fmt.header too short ({headerBytes.Length} bytes).");
        }

        uint hdrVerts = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[0..4]);
        uint hdrIdxs = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[4..8]);
        byte hdrLodCount = headerBytes[36];
        uint hdrFlags = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(37, 4));
        uint hdrIdxStride = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(49, 4));
        ulong hdrD0Count = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes.Slice(53, 8));

        uint expectedFlags = legacyLightCount.HasValue ? mesh.Flags : mesh.Flags | 0x200u;
        uint expectedIdxStride = mesh.Vertices.Count == 0 ? 0u : (mesh.Vertices.Count > 0xFFFF ? 4u : 2u);
        if (hdrVerts != (uint)mesh.Vertices.Count ||
            hdrIdxs != (uint)mesh.Indices.Count ||
            hdrLodCount == 0 ||
            hdrFlags != expectedFlags ||
            hdrIdxStride != expectedIdxStride ||
            hdrD0Count != (ulong)mesh.Attachments.Count)
        {
            throw new InvalidDataException(
                $".fmt.header mismatch: verts={hdrVerts}/{mesh.Vertices.Count}, idxs={hdrIdxs}/{mesh.Indices.Count}, " +
                $"flags=0x{hdrFlags:X}/0x{expectedFlags:X}, idxStride={hdrIdxStride}/{expectedIdxStride}, d0={hdrD0Count}/{mesh.Attachments.Count}.");
        }

        int pos = 61;
        for (ulong i = 0; i < hdrD0Count; i++)
        {
            SkipHeaderBlock(headerBytes, ref pos, 1, ".fmt.header attachment name");
            SkipHeaderBlock(headerBytes, ref pos, 12, ".fmt.header attachment points");
        }

        EnsureAvailable(headerBytes, pos, 8, ".fmt.header light count");
        if (legacyLightCount is int lights)
        {
            if (BinaryPrimitives.ReadUInt64LittleEndian(headerBytes[pos..]) != (ulong)lights)
            {
                throw new InvalidDataException(".fmt.header light count mismatch.");
            }

            // Headers use 87 bytes per light even when the v6 mesh stores 83.
            pos += lights * 87;
        }

        pos += 8;
        EnsureAvailable(headerBytes, pos, 8, ".fmt.header draw entry count");
        ulong drawEntries = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes.Slice(pos, 8));
        pos += 8;

        uint drawIndexSum = 0;
        for (ulong i = 0; i < drawEntries; i++)
        {
            EnsureAvailable(headerBytes, pos, 16, ".fmt.header draw entry range & mat length");
            uint idxCount = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(pos, 4));
            uint firstIdx = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(pos + 4, 4));
            if ((ulong)firstIdx + idxCount > hdrIdxs)
            {
                throw new InvalidDataException($".fmt.header draw entry {i} range [{firstIdx}..{firstIdx + idxCount}) exceeds {hdrIdxs}.");
            }

            drawIndexSum += idxCount;
            pos += 8;

            SkipHeaderBlock(headerBytes, ref pos, 1, ".fmt.header material path");
            SkipHeaderBlock(headerBytes, ref pos, 1, ".fmt.header shape name");
        }

        if (drawEntries > 0 && drawIndexSum != hdrIdxs)
        {
            throw new InvalidDataException($".fmt.header draw entry index sum ({drawIndexSum}) != total indices ({hdrIdxs}).");
        }

        // Stock legacy headers shorter than 128 bytes are zero-padded to that minimum.
        if (legacyLightCount.HasValue && pos < 128)
        {
            if (headerBytes.Length != 128 || headerBytes[pos..].ContainsAnyExcept((byte)0))
            {
                throw new InvalidDataException($".fmt.header for FMT v{mesh.Version} must be zero-padded to 128 bytes (content ends at {pos}, length={headerBytes.Length}).");
            }

            return;
        }

        if (pos != headerBytes.Length)
        {
            throw new InvalidDataException($".fmt.header trailing bytes mismatch: consumed {pos} of {headerBytes.Length} bytes.");
        }
    }

    private static byte[] BuildFmtV9(
        PoeFmtVertex[] vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<PoeFmtShape> shapes,
        PoeBounds bounds,
        IReadOnlyList<PoeFmtAttachment> attachments,
        byte totalAttachmentPoints)
    {
        // Build deduplicated NUL-terminated UTF-16LE string table (char offsets match stock 3.29.3d .fmt)
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        var stringBuilder = new StringBuilder();

        uint InternString(string value)
        {
            if (stringOffsets.TryGetValue(value, out uint existing))
            {
                return existing;
            }

            uint offset = (uint)stringBuilder.Length;
            stringOffsets[value] = offset;
            stringBuilder.Append(value);
            stringBuilder.Append('\0');
            return offset;
        }

        var shapeOffsets = new (uint NameOff, uint MatOff)[shapes.Count];
        for (int i = 0; i < shapes.Count; i++)
        {
            uint nameOff = InternString(shapes[i].Name);
            uint matOff = InternString(shapes[i].MaterialPath);
            shapeOffsets[i] = (nameOff, matOff);
        }

        var attOffsets = new uint[attachments.Count];
        for (int i = 0; i < attachments.Count; i++)
        {
            attOffsets[i] = InternString(attachments[i].Name);
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Header (31 bytes): version(1)=9, shapeCount(2), d0Count(1), d0TotalPoints(1), unk(2)=0, bounds[6](24)
        bw.Write(FmtVersion);
        bw.Write((ushort)shapes.Count);
        bw.Write((byte)attachments.Count);
        bw.Write(totalAttachmentPoints);
        bw.Write((ushort)0);
        bw.Write(bounds.MinX);
        bw.Write(bounds.MaxX);
        bw.Write(bounds.MinY);
        bw.Write(bounds.MaxY);
        bw.Write(bounds.MinZ);
        bw.Write(bounds.MaxZ);

        // DOLm block (13 bytes header): magic(4), lodVer(2)=4, levels(1)=1, lodShapes(2), flags(4)=0x0238
        bw.Write(DolmMagic);
        bw.Write(DefaultLodVersion);
        bw.Write((byte)1);
        bw.Write((ushort)shapes.Count);
        bw.Write(DefaultVertexFlags);

        // Level 0 counts: triangles, vertices
        bw.Write((uint)(indices.Count / 3));
        bw.Write((uint)vertices.Length);

        // Level 0 shape ranges: (firstIndex, indexCount)
        foreach (PoeFmtShape s in shapes)
        {
            bw.Write(s.FirstIndex);
            bw.Write(s.IndexCount);
        }

        // Indices (u16 when vertexCount <= 65535, else u32)
        bool wide = vertices.Length > 0xFFFF;
        foreach (uint idx in indices)
        {
            if (idx >= (uint)vertices.Length)
            {
                throw new InvalidDataException($"Index {idx} out of bounds for {vertices.Length} vertices.");
            }

            if (wide)
            {
                bw.Write(idx);
            }
            else
            {
                bw.Write((ushort)idx);
            }
        }

        // Vertices (24 bytes each: pos float3, normal snorm8x4 w=-128, tangent snorm8x4 w=+/-127, uv0 half2)
        Span<byte> vbuf = stackalloc byte[DefaultVertexStride];
        foreach (PoeFmtVertex v in vertices)
        {
            vbuf.Clear();
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[0..4], v.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[4..8], v.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[8..12], v.Position.Z);

            vbuf[12] = EncodeSnorm8(v.Normal.X);
            vbuf[13] = EncodeSnorm8(v.Normal.Y);
            vbuf[14] = EncodeSnorm8(v.Normal.Z);
            vbuf[15] = unchecked((byte)(sbyte)-128);

            vbuf[16] = EncodeSnorm8(v.Tangent.X);
            vbuf[17] = EncodeSnorm8(v.Tangent.Y);
            vbuf[18] = EncodeSnorm8(v.Tangent.Z);
            vbuf[19] = v.Handedness < 0f ? unchecked((byte)(sbyte)-127) : (byte)127;

            BinaryPrimitives.WriteUInt16LittleEndian(vbuf[20..22], BitConverter.HalfToUInt16Bits((Half)v.Uv.X));
            BinaryPrimitives.WriteUInt16LittleEndian(vbuf[22..24], BitConverter.HalfToUInt16Bits((Half)v.Uv.Y));
            bw.Write(vbuf);
        }

        // lver > 3 lookup grid count = 0
        bw.Write(0u);

        // Shape string offsets
        for (int i = 0; i < shapeOffsets.Length; i++)
        {
            bw.Write(shapeOffsets[i].NameOff);
            bw.Write(shapeOffsets[i].MatOff);
        }

        // Attachment (d0) headers + float3 point array
        for (int i = 0; i < attachments.Count; i++)
        {
            bw.Write(attachments[i].Flags);
            bw.Write((byte)attachments[i].Points.Count);
            bw.Write(attOffsets[i]);
        }

        foreach (PoeFmtAttachment att in attachments)
        {
            foreach (Vector3 pt in att.Points)
            {
                bw.Write(pt.X);
                bw.Write(pt.Y);
                bw.Write(pt.Z);
            }
        }

        // UTF-16LE string table: u32 charCount + UTF-16LE bytes
        string table = stringBuilder.ToString();
        bw.Write((uint)table.Length);
        bw.Write(Encoding.Unicode.GetBytes(table));

        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildFmtHeader(
        int vertexCount,
        int indexCount,
        IReadOnlyList<PoeFmtShape> shapes,
        PoeBounds bounds,
        IReadOnlyList<PoeFmtAttachment> attachments)
    {
        using var ms = new MemoryStream(256);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        // Verified against stock 3.29.3d volcanobase05.fmt.header, azmerispiderwebs05_01.fmt.header, templarcrossbowbolt.fmt.header
        bw.Write((uint)vertexCount);
        bw.Write((uint)indexCount);
        bw.Write(0u);

        // .fmt.header bounds order: minX, minY, minZ, maxX, maxY, maxZ
        bw.Write(bounds.MinX);
        bw.Write(bounds.MinY);
        bw.Write(bounds.MinZ);
        bw.Write(bounds.MaxX);
        bw.Write(bounds.MaxY);
        bw.Write(bounds.MaxZ);

        bw.Write((byte)1); // LOD count
        bw.Write(DefaultVertexFlags); // 0x238
        bw.Write(0UL); // 8 zero bytes
        bw.Write(vertexCount > 0xFFFF ? 4u : 2u); // index stride

        // Attachment entries
        bw.Write((ulong)attachments.Count);
        foreach (PoeFmtAttachment att in attachments)
        {
            byte[] asciiName = Encoding.ASCII.GetBytes(att.Name);
            bw.Write((ulong)asciiName.Length);
            bw.Write(asciiName);
            bw.Write((ulong)att.Points.Count);
            foreach (Vector3 pt in att.Points)
            {
                bw.Write(pt.X);
                bw.Write(pt.Y);
                bw.Write(pt.Z);
            }
        }

        // 8 zero bytes + draw/shape entry table
        bw.Write(0UL);
        bw.Write((ulong)shapes.Count);
        foreach (PoeFmtShape s in shapes)
        {
            byte[] asciiMat = Encoding.ASCII.GetBytes(s.MaterialPath);
            byte[] asciiName = Encoding.ASCII.GetBytes(s.Name);

            // Note: .fmt.header stores (indexCount, firstIndex) in that order (verified on multi-shape stock .fmt.header!)
            bw.Write(s.IndexCount);
            bw.Write(s.FirstIndex);
            bw.Write((ulong)asciiMat.Length);
            bw.Write(asciiMat);
            bw.Write((ulong)asciiName.Length);
            bw.Write(asciiName);
        }

        bw.Flush();
        return ms.ToArray();
    }

    internal static int ComputeVertexStride(uint flags)
    {
        if (flags == 0)
        {
            return 0;
        }

        int stride = 12; // float3 position (implicit or 0x200)
        if ((flags & 0x10u) != 0) stride += 4; // normal snorm8x4
        if ((flags & 0x20u) != 0) stride += 4; // tangent snorm8x4
        if ((flags & 0x08u) != 0) stride += 4; // uv0 half2
        if ((flags & 0x04u) != 0) stride += 8; // bone indices + weights
        if ((flags & 0x02u) != 0) stride += 4; // vertex color rgba8
        if ((flags & 0x01u) != 0) stride += 4; // uv1 half2
        if ((flags & 0x40u) != 0) stride += 4; // extra attribute
        if ((flags & 0x80u) != 0) stride += 4; // extra attribute
        return stride;
    }

    private static PoeFmtVertex[] DecodeVertices(ReadOnlySpan<byte> buf, int vertexCount, uint flags, int stride)
    {
        var result = new PoeFmtVertex[vertexCount];
        if (vertexCount == 0 || stride < 12)
        {
            return result;
        }

        bool hasNormal = (flags & 0x10u) != 0;
        bool hasTangent = (flags & 0x20u) != 0;
        bool hasUv0 = (flags & 0x08u) != 0;

        for (int i = 0; i < vertexCount; i++)
        {
            int o = i * stride;
            Vector3 pos = new(
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(o, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(o + 4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(buf.Slice(o + 8, 4)));
            int cur = o + 12;

            Vector3 normal = new(0f, 0f, -1f);
            if (hasNormal)
            {
                normal = new Vector3(
                    DecodeSnorm8(buf[cur]),
                    DecodeSnorm8(buf[cur + 1]),
                    DecodeSnorm8(buf[cur + 2]));
                cur += 4;
            }

            Vector3 tangent = Vector3.UnitX;
            float handedness = 1f;
            if (hasTangent)
            {
                tangent = new Vector3(
                    DecodeSnorm8(buf[cur]),
                    DecodeSnorm8(buf[cur + 1]),
                    DecodeSnorm8(buf[cur + 2]));
                handedness = unchecked((sbyte)buf[cur + 3]) < 0 ? -1f : 1f;
                cur += 4;
            }

            Vector2 uv = Vector2.Zero;
            if (hasUv0)
            {
                uv = new Vector2(
                    (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(cur, 2))),
                    (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(cur + 2, 2))));
            }

            result[i] = new PoeFmtVertex(pos, normal, tangent, handedness, uv);
        }

        return result;
    }

    // Steps over a 64-bit count at pos and the count items of unit bytes that follow it.
    private static void SkipHeaderBlock(ReadOnlySpan<byte> header, ref int pos, int unit, string context)
    {
        EnsureAvailable(header, pos, 8, context + " length");
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(header.Slice(pos, 8));
        pos += 8;
        if (count > (ulong)(header.Length - pos) / (ulong)unit)
        {
            throw new InvalidDataException($"Truncated data in {context} (need {count} x {unit} bytes at {pos}, length={header.Length}).");
        }

        pos += (int)count * unit;
    }

    private static string ReadNullTerminatedString(string table, uint rawOffset)
    {
        if (rawOffset >= (uint)table.Length)
        {
            throw new InvalidDataException($"FMT string table offset {rawOffset} out of bounds (len={table.Length}).");
        }

        int charOffset = (int)rawOffset;
        int nul = table.IndexOf('\0', charOffset);
        return nul < 0 ? table[charOffset..] : table[charOffset..nul];
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> data, int offset, int needed, string context)
    {
        if (offset < 0 || needed < 0 || needed > data.Length - offset)
        {
            throw new InvalidDataException($"Truncated data in {context} (need {needed} bytes at {offset}, length={data.Length}).");
        }
    }

    private static byte EncodeSnorm8(float value)
    {
        int quantized = (int)MathF.Round(Math.Clamp(value, -1f, 1f) * 127f);
        return unchecked((byte)(sbyte)Math.Clamp(quantized, -127, 127));
    }

    private static float DecodeSnorm8(byte value)
    {
        sbyte s = unchecked((sbyte)value);
        return Math.Clamp(s / 127f, -1f, 1f);
    }
}
