using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace LocalExile.Client.AssetPipeline.Mesh;

public readonly record struct PoeVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector3 Tangent,
    float Handedness,
    Vector2 Uv,
    byte Bone0 = 0,
    byte Weight0 = 255,
    byte Bone1 = 0,
    byte Weight1 = 0,
    byte Bone2 = 0,
    byte Weight2 = 0,
    byte Bone3 = 0,
    byte Weight3 = 0);

public sealed record PoeShapeRange(
    string Name,
    uint FirstIndex,
    uint IndexCount);

public sealed record PoeBounds(
    float MinX,
    float MaxX,
    float MinY,
    float MaxY,
    float MinZ,
    float MaxZ)
{
    public static PoeBounds Compute(ReadOnlySpan<PoeVertex> vertices)
    {
        if (vertices.IsEmpty)
        {
            return new PoeBounds(0, 0, 0, 0, 0, 0);
        }

        float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;

        foreach (PoeVertex v in vertices)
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
}

public sealed record SmdValidationInfo(
    byte Version,
    int VertexCount,
    int TriangleCount,
    IReadOnlyList<PoeShapeRange> Shapes,
    PoeBounds Bounds);

public sealed record PoeSmdMesh(
    byte Version,
    ushort LodVersion,
    uint Flags,
    PoeBounds Bounds,
    IReadOnlyList<PoeVertex> Vertices,
    IReadOnlyList<uint> Indices,
    IReadOnlyList<PoeShapeRange> Shapes)
{
    public int LodCount { get; init; } = 1;
}

/// <summary>
/// Reads, writes, inspects, and round-trip verifies Path of Exile 3.29.3d <c>.smd</c>
/// (version 3 <c>DOLm</c> lver=4, 32-byte 4-bone skinned vertices) and matching <c>.smd.header</c> files,
/// verified byte-for-byte against stock 3.29.3d <c>.smd[.header]</c> assets.
/// </summary>
public static class PoeSmdWriter
{
    private const uint DolmMagic = 0x6D4C4F44u; // "DOLm"
    private const ushort LodVersion = 4;
    private const uint SmdV3Flags = 0x3Cu;       // normal(0x10) | tangent(0x20) | uv(0x08) | bones(0x04) (+ implicit pos 0x200 => 0x23C)
    private const uint FullVertexFlags = 0x23Cu;
    private const int VertexStride = 32;
    private const int MinimumHeaderSize = 280;
    internal const int HeaderTrailerZeros = 56;

    /// <summary>
    /// Quantizes 4 floating-point bone weights to normalized <see cref="byte"/> weights summing to exactly 255
    /// using largest-remainder rounding. Falls back to <c>(255, 0, 0, 0)</c> if all weights are zero or negative.
    /// </summary>
    public static (byte W0, byte W1, byte W2, byte W3) NormalizeWeights(float w0, float w1, float w2, float w3)
    {
        Span<float> clamped = stackalloc float[4];
        clamped[0] = float.IsFinite(w0) && w0 > 0f ? w0 : 0f;
        clamped[1] = float.IsFinite(w1) && w1 > 0f ? w1 : 0f;
        clamped[2] = float.IsFinite(w2) && w2 > 0f ? w2 : 0f;
        clamped[3] = float.IsFinite(w3) && w3 > 0f ? w3 : 0f;

        float sum = clamped[0] + clamped[1] + clamped[2] + clamped[3];
        if (sum <= 1e-8f)
        {
            return (255, 0, 0, 0);
        }

        Span<int> floors = stackalloc int[4];
        Span<float> fracs = stackalloc float[4];
        int floorSum = 0;
        for (int i = 0; i < 4; i++)
        {
            float scaled = (clamped[i] / sum) * 255f;
            int f = Math.Clamp((int)MathF.Floor(scaled), 0, 255);
            floors[i] = f;
            fracs[i] = scaled - f;
            floorSum += f;
        }

        int remainder = 255 - floorSum;
        while (remainder > 0)
        {
            int best = 0;
            for (int i = 1; i < 4; i++)
            {
                if (fracs[i] > fracs[best])
                {
                    best = i;
                }
            }

            floors[best]++;
            fracs[best] = -1f;
            remainder--;
        }

        return ((byte)floors[0], (byte)floors[1], (byte)floors[2], (byte)floors[3]);
    }

    public static (byte[] SmdBytes, byte[] HeaderBytes) Write(
        IReadOnlyList<PoeVertex> vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<PoeShapeRange> shapes,
        PoeBounds? bounds = null)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        ArgumentNullException.ThrowIfNull(shapes);

        if (vertices.Count == 0)
        {
            throw new ArgumentException("SMD must contain at least one vertex.", nameof(vertices));
        }

        if (indices.Count == 0 || indices.Count % 3 != 0)
        {
            throw new ArgumentException("SMD index count must be a positive multiple of 3.", nameof(indices));
        }

        if (shapes.Count == 0)
        {
            throw new ArgumentException("SMD must contain at least one shape.", nameof(shapes));
        }

        PoeVertex[] vertexArr = vertices is PoeVertex[] arr ? arr : [.. vertices];
        PoeBounds actualBounds = bounds ?? PoeBounds.Compute(vertexArr);

        byte[] smdBytes = BuildSmdV3(vertexArr, indices, shapes, actualBounds);
        byte[] headerBytes = BuildSmdHeader(vertexArr.Length, indices.Count, shapes, actualBounds);
        return (smdBytes, headerBytes);
    }

    /// <summary>
    /// Full binary reader for PoE 3.29.3d version 3 <c>DOLm</c> <c>.smd</c> skinned meshes
    /// (supports lver 2/3/4, multi-LOD, flags <c>0x3C</c>/<c>0x23C</c> and extended vertex attributes, and 4-bone weights),
    /// and for the older version 1 files many stock monsters still use (one level, 32-byte vertices laid out like flags
    /// <c>0x3C</c>; <see cref="PoeSmdMesh.LodVersion"/> is 0 for them). Version 2 is not read.
    /// Returns the geometry of level <paramref name="lod"/> (0 = full detail); <see cref="PoeSmdMesh.LodCount"/> reports how many levels the file has.
    /// </summary>
    public static PoeSmdMesh Read(ReadOnlySpan<byte> smdBytes, int lod = 0)
    {
        if (smdBytes.Length < 45)
        {
            throw new InvalidDataException($"SMD too short ({smdBytes.Length} bytes).");
        }

        byte version = smdBytes[0];
        if (version == 1)
        {
            return ReadV1(smdBytes, lod);
        }

        if (version != 3)
        {
            throw new InvalidDataException($"PoeSmdWriter.Read supports SMD v1 and v3 (DOLm); got v{version}. Use Inspect() for v2 headers.");
        }

        int shapeCount = BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(2, 2));
        var bounds = new PoeBounds(
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(8, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(12, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(16, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(20, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(24, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(28, 4)));

        if (BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(32, 4)) != DolmMagic)
        {
            throw new InvalidDataException("Missing 'DOLm' magic in SMD v3.");
        }

        ushort lodVer = BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(36, 2));
        byte levels = smdBytes[38];
        ushort lodShapes = BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(39, 2));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(41, 4));
        if (lodShapes != shapeCount)
        {
            throw new InvalidDataException($"Unexpected DOLm header (lodShapes={lodShapes}, shapeCount={shapeCount}).");
        }

        int pos = 45;
        var levelCounts = new (int Tris, int Verts)[levels];
        for (int lv = 0; lv < levels; lv++)
        {
            EnsureAvailable(smdBytes, pos, 8, $"SMD DOLm level {lv} counts");
            int tris = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos, 4)));
            int verts = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos + 4, 4)));
            levelCounts[lv] = (tris, verts);
            pos += 8;
        }

        if (lod < 0 || lod >= Math.Max(1, (int)levels))
        {
            throw new ArgumentOutOfRangeException(nameof(lod), lod, $"SMD has {levels} LOD level(s).");
        }

        int stride = PoeFmtWriter.ComputeVertexStride(flags);
        var lodRanges = new (uint First, uint Count)[shapeCount];
        uint[] lodIndices = [];
        PoeVertex[] lodVertices = [];

        for (int lv = 0; lv < levels; lv++)
        {
            (int triCount, int vertCount) = levelCounts[lv];
            EnsureAvailable(smdBytes, pos, shapeCount * 8, $"SMD DOLm level {lv} shape ranges");
            uint totalShapeIndices = 0;
            for (int i = 0; i < shapeCount; i++)
            {
                uint fi = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos, 4));
                uint ic = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos + 4, 4));
                if (lv == lod)
                {
                    lodRanges[i] = (fi, ic);
                }

                totalShapeIndices += ic;
                pos += 8;
            }

            uint expectedIndices = checked((uint)(triCount * 3));
            if (totalShapeIndices != expectedIndices)
            {
                throw new InvalidDataException($"Shape index counts sum to {totalShapeIndices}, expected {expectedIndices}.");
            }

            int idxWidth = vertCount > 0xFFFF ? 4 : 2;
            int idxBytes = checked((int)(expectedIndices * (uint)idxWidth));
            EnsureAvailable(smdBytes, pos, idxBytes, $"SMD DOLm level {lv} indices");

            if (lv == lod)
            {
                lodIndices = new uint[expectedIndices];
                for (int i = 0; i < lodIndices.Length; i++)
                {
                    uint idx = idxWidth == 2
                        ? BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(pos + (i * 2), 2))
                        : BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos + (i * 4), 4));
                    if (idx >= (uint)vertCount)
                    {
                        throw new InvalidDataException($"SMD index {idx} out of range for {vertCount} vertices.");
                    }

                    lodIndices[i] = idx;
                }
            }

            pos += idxBytes;

            int vertBytes = checked(vertCount * stride);
            EnsureAvailable(smdBytes, pos, vertBytes, $"SMD DOLm level {lv} vertices");
            if (lv == lod)
            {
                lodVertices = DecodeVertices(smdBytes.Slice(pos, vertBytes), vertCount, flags, stride);
            }

            pos += vertBytes;

            if (lodVer > 3)
            {
                EnsureAvailable(smdBytes, pos, 4, $"SMD DOLm level {lv} grid count");
                uint gridN = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos, 4));
                int gridBytes = checked((int)(gridN * gridN * (uint)idxWidth));
                pos += 4;
                EnsureAvailable(smdBytes, pos, gridBytes, $"SMD DOLm level {lv} grid");
                pos += gridBytes;
            }
        }

        EnsureAvailable(smdBytes, pos, shapeCount * 4, "SMD shape name lengths");
        int[] nameLens = new int[shapeCount];
        for (int i = 0; i < shapeCount; i++)
        {
            nameLens[i] = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos, 4)));
            pos += 4;
        }

        var shapes = new List<PoeShapeRange>(shapeCount);
        for (int i = 0; i < shapeCount; i++)
        {
            EnsureAvailable(smdBytes, pos, nameLens[i], $"SMD shape {i} name");
            string name = Encoding.Unicode.GetString(smdBytes.Slice(pos, nameLens[i]));
            pos += nameLens[i];
            (uint fi, uint ic) = levels > 0 ? lodRanges[i] : (0u, 0u);
            shapes.Add(new PoeShapeRange(name, fi, ic));
        }

        if (smdBytes.Length - pos < 32)
        {
            throw new InvalidDataException($"SMD missing 32-byte trailer (only {smdBytes.Length - pos} trailing bytes).");
        }

        return new PoeSmdMesh(version, lodVer, flags, bounds, lodVertices, lodIndices, shapes) { LodCount = levels };
    }

    /// <summary>
    /// Inspects any PoE 3.29.3d <c>.smd</c> file: v3 <c>DOLm</c> and v1 files are read in full, v2 reports its header only.
    /// </summary>
    public static SmdValidationInfo Inspect(ReadOnlySpan<byte> smdBytes)
    {
        if (smdBytes.Length < 40)
        {
            throw new InvalidDataException($"SMD too short ({smdBytes.Length} bytes).");
        }

        byte version = smdBytes[0];
        if (version is 1 or 3)
        {
            PoeSmdMesh mesh = Read(smdBytes);
            return new SmdValidationInfo(mesh.Version, mesh.Vertices.Count, mesh.Indices.Count / 3, mesh.Shapes, mesh.Bounds);
        }

        if (version == 2)
        {
            int triCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(1, 4)));
            int vertCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(5, 4)));
            int shapeCount = BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(10, 2));
            var bounds = new PoeBounds(
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(16, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(20, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(24, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(28, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(32, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(36, 4)));
            var shapes = new List<PoeShapeRange>(shapeCount);
            for (int i = 0; i < shapeCount; i++)
            {
                shapes.Add(new PoeShapeRange($"shape_{i}", 0u, 0u));
            }

            return new SmdValidationInfo(version, vertCount, triCount, shapes, bounds);
        }

        throw new InvalidDataException($"Unsupported SMD version {version}.");
    }

    // Version 1 layout (checked against the stock v1 files of 3.29.3d): version(1), triangles(4), vertices(4), 4(1),
    // shapes(2), total name bytes(4), bounds[6](24); per shape (name bytes(4), first triangle(4)); UTF-16 names;
    // indices (u16, u32 above 65535 vertices); 32-byte vertices; a trailer of at least 32 bytes (skin extras).
    // Normal and tangent bytes are stored with 128 as zero (v3 signed bytes with the top bit flipped): decoded that way
    // they are unit length, orthogonal, face the triangle winding, and the handedness byte (1 / 255) matches the UVs
    // the way v3's (129 / 127) does.
    private const uint SmdV1VertexFlags = 0x3Cu;

    private static PoeSmdMesh ReadV1(ReadOnlySpan<byte> smdBytes, int lod)
    {
        if (lod != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lod), lod, "SMD has 1 LOD level(s).");
        }

        if (smdBytes[9] != 4)
        {
            throw new InvalidDataException($"Unexpected SMD v1 header byte 9: {smdBytes[9]} (every known v1 file has 4).");
        }

        uint rawTris = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(1, 4));
        uint rawVerts = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(5, 4));
        // Bounds the counts so the byte-size products below fit in an int; EnsureAvailable then checks them against the file.
        if (rawTris > int.MaxValue / 12 || rawVerts > int.MaxValue / 32)
        {
            throw new InvalidDataException($"SMD v1 counts out of range ({rawTris} triangles, {rawVerts} vertices).");
        }

        int triCount = (int)rawTris;
        int indexCount = triCount * 3;
        int vertCount = (int)rawVerts;
        int shapeCount = BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(10, 2));
        long nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(12, 4));
        var bounds = new PoeBounds(
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(16, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(20, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(24, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(28, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(32, 4)),
            BinaryPrimitives.ReadSingleLittleEndian(smdBytes.Slice(36, 4)));

        int pos = 40;
        EnsureAvailable(smdBytes, pos, shapeCount * 8, "SMD v1 shape table");
        int[] nameLens = new int[shapeCount];
        uint[] firstTris = new uint[shapeCount];
        long nameSum = 0;
        for (int i = 0; i < shapeCount; i++)
        {
            uint nameLen = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos, 4));
            if (nameLen > (uint)smdBytes.Length || (nameLen & 1) != 0)
            {
                throw new InvalidDataException($"SMD v1 shape {i} name length {nameLen} is odd or longer than the file.");
            }

            nameLens[i] = (int)nameLen;
            firstTris[i] = BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos + 4, 4));
            if (firstTris[i] > (uint)triCount || (i == 0 ? firstTris[i] != 0 : firstTris[i] < firstTris[i - 1]))
            {
                throw new InvalidDataException($"SMD v1 shape {i} starts at triangle {firstTris[i]}: the first shape must start at 0, the others at or after the previous one and at most {triCount}.");
            }

            nameSum += nameLens[i];
            pos += 8;
        }

        if (shapeCount == 0 && triCount > 0)
        {
            throw new InvalidDataException($"SMD v1 has {triCount} triangles but no shapes.");
        }

        if (nameSum != nameBytes)
        {
            throw new InvalidDataException($"SMD v1 shape names take {nameSum} bytes, the header says {nameBytes}.");
        }

        var shapes = new List<PoeShapeRange>(shapeCount);
        for (int i = 0; i < shapeCount; i++)
        {
            EnsureAvailable(smdBytes, pos, nameLens[i], $"SMD v1 shape {i} name");
            string name = Encoding.Unicode.GetString(smdBytes.Slice(pos, nameLens[i]));
            pos += nameLens[i];
            uint end = i + 1 < shapeCount ? firstTris[i + 1] : (uint)triCount;
            shapes.Add(new PoeShapeRange(name, firstTris[i] * 3, (end - firstTris[i]) * 3));
        }

        int idxWidth = vertCount > 0xFFFF ? 4 : 2;
        int idxBytes = indexCount * idxWidth;
        EnsureAvailable(smdBytes, pos, idxBytes, "SMD v1 indices");
        uint[] indices = new uint[indexCount];
        for (int i = 0; i < indexCount; i++)
        {
            uint idx = idxWidth == 2
                ? BinaryPrimitives.ReadUInt16LittleEndian(smdBytes.Slice(pos + (i * 2), 2))
                : BinaryPrimitives.ReadUInt32LittleEndian(smdBytes.Slice(pos + (i * 4), 4));
            if (idx >= (uint)vertCount)
            {
                throw new InvalidDataException($"SMD index {idx} out of range for {vertCount} vertices.");
            }

            indices[i] = idx;
        }

        pos += idxBytes;
        int stride = PoeFmtWriter.ComputeVertexStride(SmdV1VertexFlags);
        int vertBytes = vertCount * stride;
        EnsureAvailable(smdBytes, pos, vertBytes, "SMD v1 vertices");
        byte[] vertexData = smdBytes.Slice(pos, vertBytes).ToArray();
        for (int o = 0; o < vertexData.Length; o += stride)
        {
            for (int k = 12; k < 20; k++)
            {
                vertexData[o + k] ^= 0x80;
            }
        }

        PoeVertex[] vertices = DecodeVertices(vertexData, vertCount, SmdV1VertexFlags, stride);
        pos += vertBytes;

        if (smdBytes.Length - pos < 32)
        {
            throw new InvalidDataException($"SMD missing 32-byte trailer (only {smdBytes.Length - pos} trailing bytes).");
        }

        return new PoeSmdMesh(1, 0, SmdV1VertexFlags, bounds, vertices, indices, shapes) { LodCount = 1 };
    }

    private static byte[] BuildSmdV3(
        PoeVertex[] vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<PoeShapeRange> shapes,
        PoeBounds bounds)
    {
        if (shapes.Count > ushort.MaxValue)
        {
            throw new InvalidDataException(
                $"SMD shape count {shapes.Count} exceeds uint16 limit ({ushort.MaxValue}).");
        }

        byte[][] utf16Names = new byte[shapes.Count][];
        long totalNameBytesLong = 0;
        for (int i = 0; i < shapes.Count; i++)
        {
            utf16Names[i] = Encoding.Unicode.GetBytes(shapes[i].Name);
            totalNameBytesLong += utf16Names[i].Length;
            if (totalNameBytesLong > uint.MaxValue)
            {
                throw new InvalidDataException("SMD total shape name byte length exceeds uint32 limit.");
            }
        }

        uint totalNameBytes = (uint)totalNameBytesLong;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // Header (32 bytes): version(1), const 4(1), shape_count(2), total_name_bytes(4), bounds[6](24)
        bw.Write((byte)3);
        bw.Write((byte)4);
        bw.Write((ushort)shapes.Count);
        bw.Write(totalNameBytes);
        bw.Write(bounds.MinX);
        bw.Write(bounds.MaxX);
        bw.Write(bounds.MinY);
        bw.Write(bounds.MaxY);
        bw.Write(bounds.MinZ);
        bw.Write(bounds.MaxZ);

        // DOLm LOD header (13 bytes): magic(4), lod_version(2), levels(1), lod_shapes(2), flags(4)
        bw.Write(DolmMagic);
        bw.Write(LodVersion);
        bw.Write((byte)1);
        bw.Write((ushort)shapes.Count);
        bw.Write(SmdV3Flags);

        // Level 0 counts: triangles, vertices
        bw.Write((uint)(indices.Count / 3));
        bw.Write((uint)vertices.Length);

        // Level 0 shape ranges: (first_index, index_count)
        foreach (PoeShapeRange s in shapes)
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

        // Vertices (32 bytes each, signed snorm8 normals/tangents for v3, 4 bone indices + 4 normalized bone weights)
        Span<byte> vbuf = stackalloc byte[VertexStride];
        foreach (PoeVertex v in vertices)
        {
            vbuf.Clear();
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[0..4], v.Position.X);
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[4..8], v.Position.Y);
            BinaryPrimitives.WriteSingleLittleEndian(vbuf[8..12], v.Position.Z);

            vbuf[12] = EncodeSnorm8(v.Normal.X);
            vbuf[13] = EncodeSnorm8(v.Normal.Y);
            vbuf[14] = EncodeSnorm8(v.Normal.Z);
            vbuf[15] = unchecked((byte)(sbyte)-128); // matches stock 3.29.3d Rig_*.smd (0x80 on all vertices)

            vbuf[16] = EncodeSnorm8(v.Tangent.X);
            vbuf[17] = EncodeSnorm8(v.Tangent.Y);
            vbuf[18] = EncodeSnorm8(v.Tangent.Z);
            vbuf[19] = v.Handedness < 0f ? unchecked((byte)(sbyte)-127) : (byte)127;

            BinaryPrimitives.WriteUInt16LittleEndian(vbuf[20..22], BitConverter.HalfToUInt16Bits((Half)v.Uv.X));
            BinaryPrimitives.WriteUInt16LittleEndian(vbuf[22..24], BitConverter.HalfToUInt16Bits((Half)v.Uv.Y));

            vbuf[24] = v.Bone0;
            vbuf[25] = v.Bone1;
            vbuf[26] = v.Bone2;
            vbuf[27] = v.Bone3;

            vbuf[28] = v.Weight0;
            vbuf[29] = v.Weight1;
            vbuf[30] = v.Weight2;
            vbuf[31] = v.Weight3;

            bw.Write(vbuf);
        }

        // lver > 3 lookup grid count = 0
        bw.Write(0u);

        // Shape name UTF-16LE byte lengths, then UTF-16LE name bytes back-to-back
        foreach (byte[] nb in utf16Names)
        {
            bw.Write((uint)nb.Length);
        }

        foreach (byte[] nb in utf16Names)
        {
            bw.Write(nb);
        }

        // Standard 32-byte trailer matching stock Rig_8dd2fec6.smd (u32 4 + 28 zero bytes)
        bw.Write(4u);
        Span<byte> zeros = stackalloc byte[28];
        zeros.Clear();
        bw.Write(zeros);

        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildSmdHeader(
        int vertexCount,
        int indexCount,
        IReadOnlyList<PoeShapeRange> shapes,
        PoeBounds bounds)
    {
        using var ms = new MemoryStream(MinimumHeaderSize);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        // Verified against Art/Models/Pet/Cat/Rig_8dd2fec6.smd.header (280 bytes)
        bw.Write((uint)vertexCount);
        bw.Write((uint)indexCount);
        bw.Write(0u);

        // .smd.header bounds order: minX, minY, minZ, maxX, maxY, maxZ
        bw.Write(bounds.MinX);
        bw.Write(bounds.MinY);
        bw.Write(bounds.MinZ);
        bw.Write(bounds.MaxX);
        bw.Write(bounds.MaxY);
        bw.Write(bounds.MaxZ);

        bw.Write((byte)1); // LOD count
        bw.Write(FullVertexFlags); // 0x23C
        bw.Write(0UL); // 8 zero bytes
        bw.Write(vertexCount > 0xFFFF ? 4u : 2u); // index stride
        bw.Write((ulong)shapes.Count);

        foreach (PoeShapeRange s in shapes)
        {
            byte[] asciiName = Encoding.ASCII.GetBytes(s.Name);
            bw.Write(s.FirstIndex);
            bw.Write(s.IndexCount);
            bw.Write((ulong)asciiName.Length);
            bw.Write(asciiName);
        }

        // Trailer: marker 0x04 0x01 followed by seven empty u64 array counts (56 zero bytes) for generated meshes
        // without skin/collider extras (not universal stock padding — stock headers with extras store non-zero counts
        // and data here). Without those 56 bytes, a header whose shape table runs past 222 bytes truncates or drops
        // the trailer and the client reads the header without loading the .smd. Pad short headers to >= 280 bytes.
        bw.Write((byte)4);
        bw.Write((byte)1);
        bw.Write(new byte[HeaderTrailerZeros]);
        bw.Flush();

        if (ms.Length < MinimumHeaderSize)
        {
            ms.Write(new byte[MinimumHeaderSize - (int)ms.Length]);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Round-trip parses and verifies a v3 <c>.smd</c> + <c>.smd.header</c> pair.
    /// </summary>
    /// <exception cref="InvalidDataException">The pair does not match, or the <c>.smd</c> is not v3 (use <see cref="Inspect"/> for v1).</exception>
    public static SmdValidationInfo Validate(ReadOnlySpan<byte> smdBytes, ReadOnlySpan<byte> headerBytes)
    {
        if (smdBytes.Length > 0 && smdBytes[0] != 3)
        {
            throw new InvalidDataException($"Validate checks v3 .smd/.smd.header pairs; got v{smdBytes[0]}. Use Inspect for v1.");
        }

        PoeSmdMesh mesh = Read(smdBytes);
        int vertCount = mesh.Vertices.Count;
        int triCount = mesh.Indices.Count / 3;
        int shapeCount = mesh.Shapes.Count;

        // Cross-check .smd.header
        if (headerBytes.Length < 61)
        {
            throw new InvalidDataException($".smd.header too short ({headerBytes.Length} bytes).");
        }

        uint hdrVerts = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[0..4]);
        uint hdrIdxs = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[4..8]);
        uint hdrFlags = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[37..41]);
        ulong hdrShapes = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes[53..61]);
        uint expectedFlags = mesh.Flags == 0 ? 0u : (mesh.Flags | 0x200u);
        if (hdrVerts != (uint)vertCount || hdrIdxs != (uint)(triCount * 3) || hdrFlags != expectedFlags || hdrShapes != (ulong)shapeCount)
        {
            throw new InvalidDataException(
                $".smd.header mismatch: verts={hdrVerts}/{vertCount}, idxs={hdrIdxs}/{triCount * 3}, flags=0x{hdrFlags:X}/0x{expectedFlags:X}, shapes={hdrShapes}/{shapeCount}.");
        }

        int pos = 61;
        for (int i = 0; i < shapeCount; i++)
        {
            if (headerBytes.Length - pos < 16)
            {
                throw new InvalidDataException($".smd.header truncated in shape {i} entry (offset {pos}, length {headerBytes.Length}).");
            }

            uint firstIndex = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(pos, 4));
            uint indexCount = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.Slice(pos + 4, 4));
            ulong nameLen = BinaryPrimitives.ReadUInt64LittleEndian(headerBytes.Slice(pos + 8, 8));
            pos += 16;

            if ((ulong)firstIndex + indexCount > hdrIdxs)
            {
                throw new InvalidDataException(
                    $".smd.header shape {i} index range [{firstIndex}..{(ulong)firstIndex + indexCount}) exceeds index count {hdrIdxs}.");
            }

            if (nameLen > (ulong)(headerBytes.Length - pos))
            {
                throw new InvalidDataException($".smd.header truncated in shape {i} name (need {nameLen} bytes at offset {pos}, length {headerBytes.Length}).");
            }

            pos += (int)nameLen;
        }

        int minTrailerBytes = 2 + HeaderTrailerZeros;
        if (headerBytes.Length - pos < minTrailerBytes)
        {
            throw new InvalidDataException(
                $".smd.header trailer too short ({headerBytes.Length - pos} bytes after shape table; need at least {minTrailerBytes}).");
        }

        return new SmdValidationInfo(mesh.Version, vertCount, triCount, mesh.Shapes, mesh.Bounds);
    }

    private static PoeVertex[] DecodeVertices(ReadOnlySpan<byte> buf, int vertexCount, uint flags, int stride)
    {
        var result = new PoeVertex[vertexCount];
        if (vertexCount == 0 || stride < 12)
        {
            return result;
        }

        bool hasNormal = (flags & 0x10u) != 0;
        bool hasTangent = (flags & 0x20u) != 0;
        bool hasUv0 = (flags & 0x08u) != 0;
        bool hasBones = (flags & 0x04u) != 0;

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
                cur += 4;
            }

            byte b0 = 0, b1 = 0, b2 = 0, b3 = 0;
            byte w0 = 255, w1 = 0, w2 = 0, w3 = 0;
            if (hasBones)
            {
                b0 = buf[cur];
                b1 = buf[cur + 1];
                b2 = buf[cur + 2];
                b3 = buf[cur + 3];
                w0 = buf[cur + 4];
                w1 = buf[cur + 5];
                w2 = buf[cur + 6];
                w3 = buf[cur + 7];
            }

            result[i] = new PoeVertex(pos, normal, tangent, handedness, uv, b0, w0, b1, w1, b2, w2, b3, w3);
        }

        return result;
    }

    private static void EnsureAvailable(ReadOnlySpan<byte> data, int offset, int needed, string context)
    {
        if (offset < 0 || needed < 0 || (long)offset + needed > data.Length)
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
