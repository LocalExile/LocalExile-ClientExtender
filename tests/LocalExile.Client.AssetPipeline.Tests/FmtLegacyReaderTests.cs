using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class FmtLegacyReaderTests
{
    private sealed record Vert(Vector3 Position, Vector3 Normal, Vector3 Tangent, bool NegativeHandedness, Vector2 Uv);

    // Normals/tangents chosen so that snorm8 encoding is exact enough to compare decoded values.
    private static Vert[] Quad() =>
    [
        new(new Vector3(0f, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, false, new Vector2(0f, 0f)),
        new(new Vector3(10f, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, true, new Vector2(1f, 0f)),
        new(new Vector3(10f, 10f, 0f), new Vector3(0f, 0.6f, 0.8f), Vector3.UnitX, false, new Vector2(1f, 1f)),
        new(new Vector3(0f, 10f, 0f), -Vector3.UnitY, -Vector3.UnitZ, false, new Vector2(0f, 1f)),
    ];

    private static readonly uint[] QuadIndices = [0, 1, 2, 0, 2, 3];

    // Stock v6-v8 store snorm8 with 128 as zero (v9 bytes with the top bit flipped); the handedness byte is 1 or 255.
    private static byte Biased(float c) => (byte)(Math.Clamp((int)MathF.Round(c * 127f), -127, 127) + 128);

    /// <summary>Writes a version 6-8 .fmt the way the stock files are laid out (see PoeFmtWriter.ReadLegacy).</summary>
    private static byte[] BuildLegacy(
        byte version,
        IReadOnlyList<Vert> vertices,
        uint[] indices,
        IReadOnlyList<(string Name, string Material, uint FirstTriangle)> shapes,
        IReadOnlyList<(byte Flags, string Name, Vector3[] Points)>? groups = null,
        int lights = 0,
        uint v8Flags = 0,
        int trailing = 0,
        int? pointCountOverride = null)
    {
        groups ??= [];
        var table = new StringBuilder();
        int Add(string s)
        {
            int at = table.Length;
            table.Append(s).Append('\0');
            return at;
        }

        var shapeOffsets = shapes.Select(s => (Add(s.Name), Add(s.Material), s.FirstTriangle)).ToArray();
        var groupOffsets = groups.Select(g => Add(g.Name)).ToArray();
        bool hasColor = (v8Flags & 0x01) != 0;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(version);
        w.Write((uint)(indices.Length / 3));
        w.Write((uint)vertices.Count);
        w.Write((ushort)shapes.Count);
        w.Write((byte)groups.Count);
        w.Write((ushort)(pointCountOverride ?? groups.Sum(g => g.Points.Length)));
        w.Write((byte)lights);
        Vector3[] pos = vertices.Count == 0 ? [Vector3.Zero] : vertices.Select(v => v.Position).ToArray();
        foreach (float f in new[] { pos.Min(p => p.X), pos.Max(p => p.X), pos.Min(p => p.Y), pos.Max(p => p.Y), pos.Min(p => p.Z), pos.Max(p => p.Z) })
        {
            w.Write(f);
        }

        if (version == 8)
        {
            w.Write(v8Flags);
        }

        foreach ((int name, int mat, uint first) in shapeOffsets)
        {
            w.Write((uint)name);
            w.Write((uint)mat);
            w.Write(first);
        }

        for (int i = 0; i < groups.Count; i++)
        {
            w.Write(groups[i].Flags);
            w.Write((byte)groups[i].Points.Length);
            w.Write((uint)groupOffsets[i]);
        }

        bool wide = vertices.Count > 0xFFFF;
        foreach (uint i in indices)
        {
            if (wide)
            {
                w.Write(i);
            }
            else
            {
                w.Write((ushort)i);
            }
        }

        foreach (Vert v in vertices)
        {
            w.Write(v.Position.X);
            w.Write(v.Position.Y);
            w.Write(v.Position.Z);
            w.Write(new[] { Biased(v.Normal.X), Biased(v.Normal.Y), Biased(v.Normal.Z), (byte)128 });
            w.Write(new[] { Biased(v.Tangent.X), Biased(v.Tangent.Y), Biased(v.Tangent.Z), v.NegativeHandedness ? (byte)1 : (byte)255 });
            w.Write(BitConverter.HalfToUInt16Bits((Half)v.Uv.X));
            w.Write(BitConverter.HalfToUInt16Bits((Half)v.Uv.Y));
            if (version == 8 && hasColor)
            {
                w.Write(0xFF336699u);
            }
        }

        foreach (var g in groups)
        {
            foreach (Vector3 p in g.Points)
            {
                w.Write(p.X);
                w.Write(p.Y);
                w.Write(p.Z);
            }
        }

        w.Write(new byte[lights * (version == 6 ? 0x53 : 0x57)]);
        w.Write((uint)table.Length);
        w.Write(Encoding.Unicode.GetBytes(table.ToString()));
        w.Write(new byte[trailing]);
        w.Flush();
        return ms.ToArray();
    }

    private static void AssertClose(Vector3 expected, Vector3 actual, float tolerance = 0.01f) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"expected {expected}, got {actual}");

    [Theory]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public void Read_DecodesTheGeometryShapesAndAttachmentsOfAnOldVersion(byte version)
    {
        Vert[] verts = Quad();
        byte[] fmt = BuildLegacy(
            version,
            verts,
            QuadIndices,
            [("bodyShape", "Art/Models/Terrain/a.mat", 0), ("trimShape", "Art/Models/Terrain/b.mat", 1)],
            [(1, "emit_01", [new Vector3(1, 2, 3)]), (0, "fwdline1", [new Vector3(4, 5, 6), new Vector3(7, 8, 9)])],
            lights: 2);

        PoeFmtMesh mesh = PoeFmtWriter.Read(fmt);

        Assert.Equal(version, mesh.Version);
        Assert.Equal((ushort)0, mesh.LodVersion);
        Assert.Equal(1, mesh.LodCount);
        Assert.Equal(2, mesh.LightCount);
        Assert.Equal(0x238u, mesh.Flags);
        Assert.Equal(QuadIndices, mesh.Indices);
        Assert.Equal(new PoeBounds(0, 10, 0, 10, 0, 0), mesh.Bounds);
        Assert.Equal(
            [new PoeFmtShape("bodyShape", "Art/Models/Terrain/a.mat", 0, 3), new PoeFmtShape("trimShape", "Art/Models/Terrain/b.mat", 3, 3)],
            mesh.Shapes);
        Assert.Equal(2, mesh.Attachments.Count);
        Assert.Equal((byte)1, mesh.Attachments[0].Flags);
        Assert.Equal("emit_01", mesh.Attachments[0].Name);
        Assert.Equal([new Vector3(1, 2, 3)], mesh.Attachments[0].Points);
        Assert.Equal("fwdline1", mesh.Attachments[1].Name);
        Assert.Equal([new Vector3(4, 5, 6), new Vector3(7, 8, 9)], mesh.Attachments[1].Points);
        for (int i = 0; i < verts.Length; i++)
        {
            Assert.Equal(verts[i].Position, mesh.Vertices[i].Position);
            AssertClose(verts[i].Normal, mesh.Vertices[i].Normal);
            AssertClose(verts[i].Tangent, mesh.Vertices[i].Tangent);
            Assert.Equal(verts[i].NegativeHandedness ? -1f : 1f, mesh.Vertices[i].Handedness);
            Assert.Equal(verts[i].Uv, mesh.Vertices[i].Uv);
        }
    }

    [Fact]
    public void Read_UsesTheVertexFlagsOfAVersion8File()
    {
        // One stock v8 file has an extra four bytes per vertex.
        Vert[] verts = Quad();
        byte[] fmt = BuildLegacy(8, verts, QuadIndices, [("s", "m.mat", 0)], v8Flags: 1);

        PoeFmtMesh mesh = PoeFmtWriter.Read(fmt);

        Assert.Equal(0x239u, mesh.Flags);
        Assert.Equal(verts.Select(v => v.Position), mesh.Vertices.Select(v => v.Position));
        Assert.Equal(verts.Select(v => v.Uv), mesh.Vertices.Select(v => v.Uv));
    }

    [Fact]
    public void Read_UsesWideIndicesAbove65535Vertices()
    {
        var verts = Enumerable.Range(0, 0x10001).Select(i => new Vert(new Vector3(i, 0, 0), Vector3.UnitZ, Vector3.UnitX, false, Vector2.Zero)).ToArray();
        uint[] indices = [0, 1, 0x10000];
        byte[] fmt = BuildLegacy(7, verts, indices, [("s", "m.mat", 0)]);

        PoeFmtMesh mesh = PoeFmtWriter.Read(fmt);

        Assert.Equal(indices, mesh.Indices);
        Assert.Equal(new Vector3(0x10000, 0, 0), mesh.Vertices[0x10000].Position);
    }

    [Fact]
    public void Read_AcceptsAFileWithNoGeometry()
    {
        // About 2,300 stock v6-v8 files hold only lights or attachment points; with neither they are 43 bytes.
        byte[] empty = BuildLegacy(6, [], [], []);
        Assert.Equal(43, empty.Length);

        PoeFmtMesh mesh = PoeFmtWriter.Read(empty);
        FmtValidationInfo info = PoeFmtWriter.Inspect(empty);

        Assert.Empty(mesh.Vertices);
        Assert.Empty(mesh.Indices);
        Assert.Empty(mesh.Shapes);
        Assert.Equal(0, info.TriangleCount);

        byte[] header = new byte[128];
        header[36] = 1;
        Assert.Equal(info.Version, PoeFmtWriter.Validate(empty, header).Version);
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(empty, header.AsSpan(0, 77)));
        header[^1] = 1;
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(empty, header));
    }

    [Fact]
    public void Validate_LightsOnlyHeaderUsesZeroFlagsAndExpandedLights()
    {
        byte[] fmt = BuildLegacy(6, [], [], [], lights: 1);
        byte[] header = new byte[77 + 87];
        header[36] = 1;
        header[61] = 1;
        Assert.Equal(0u, PoeFmtWriter.Validate(fmt, header).Flags);
        header[61] = 0;
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, header));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Validate_ChecksAnOldVersionWithGeometryAgainstItsHeader(int lights)
    {
        byte[] fmt = BuildLegacy(7, Quad(), QuadIndices, [("a", "a.mat", 0), ("b", "b.mat", 1)], [(0, "p", [Vector3.One])], lights: lights);
        PoeFmtMesh mesh = PoeFmtWriter.Read(fmt);

        // The v9 writer's header has the stock layout; an old header differs by its light records (87 bytes each).
        byte[] v9 = PoeFmtWriter.Write(mesh.Vertices, mesh.Indices, mesh.Shapes, mesh.Bounds, mesh.Attachments).HeaderBytes;
        int lightAt = 61 + 8 + (int)BinaryPrimitives.ReadUInt64LittleEndian(v9.AsSpan(61));
        lightAt += 8 + (12 * (int)BinaryPrimitives.ReadUInt64LittleEndian(v9.AsSpan(lightAt)));
        byte[] header = [.. v9[..lightAt], (byte)lights, .. new byte[7 + (87 * lights)], .. v9[(lightAt + 8)..]];
        int firstDrawEntry = lightAt + 8 + (87 * lights) + 8;

        FmtValidationInfo info = PoeFmtWriter.Validate(fmt, header);

        Assert.Equal(4, info.VertexCount);
        Assert.Equal(1, info.AttachmentCount);
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(firstDrawEntry)));
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, WithByte([.. header], 0, 5)));
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, WithByte([.. header], 4, 3)));
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, WithByte([.. header], 53, 2)));
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, WithByte([.. header], firstDrawEntry, 2)));
        Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, [.. header, 0]));

        // A length with its top bit set (attachment name, point count, material path, shape name) is refused, not an overflow.
        foreach (int at in new[] { 61, lightAt - 12 - 8, firstDrawEntry + 8, firstDrawEntry + 16 + (int)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(firstDrawEntry + 8)) })
        {
            Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Validate(fmt, WithByte([.. header], at + 7, 0x80)));
        }
    }

    [Fact]
    public void Inspect_ReadsAnOldVersionInFull()
    {
        byte[] fmt = BuildLegacy(6, Quad(), QuadIndices, [("a", "a.mat", 0), ("b", "b.mat", 1)], [(0, "p", [Vector3.One])]);

        FmtValidationInfo info = PoeFmtWriter.Inspect(fmt);

        Assert.Equal((byte)6, info.Version);
        Assert.Equal(4, info.VertexCount);
        Assert.Equal(2, info.TriangleCount);
        Assert.Equal(["a", "b"], info.Shapes.Select(s => s.Name));
        Assert.Equal(1, info.AttachmentCount);
    }

    [Fact]
    public void Read_RefusesAnythingButLevel0()
    {
        byte[] fmt = BuildLegacy(7, Quad(), QuadIndices, [("s", "m.mat", 0)]);

        Assert.Throws<ArgumentOutOfRangeException>(() => PoeFmtWriter.Read(fmt, lod: 1));
    }

    public static TheoryData<string, Func<byte[]>> BrokenFiles() => new()
    {
        { "vertex flags", () => BuildLegacy(8, [], [], [], v8Flags: 0x100) },
        { "shape 0 starts at triangle 1", () => BuildLegacy(6, Quad(), QuadIndices, [("s", "m.mat", 1)]) },
        { "shape 2 starts at triangle 0", () => BuildLegacy(6, Quad(), QuadIndices, [("a", "m.mat", 0), ("b", "m.mat", 1), ("c", "m.mat", 0)]) },
        { "starts at triangle 3", () => BuildLegacy(6, Quad(), QuadIndices, [("a", "m.mat", 0), ("b", "m.mat", 3)]) },
        { "and no shape", () => BuildLegacy(6, Quad(), QuadIndices, []) },
        { "point sum", () => BuildLegacy(6, Quad(), QuadIndices, [("s", "m.mat", 0)], [(0, "p", [Vector3.One])], pointCountOverride: 2) },
        { "trailing bytes", () => BuildLegacy(7, Quad(), QuadIndices, [("s", "m.mat", 0)], trailing: 3) },
        { "out of range for 4 vertices", () => BuildLegacy(7, Quad(), [0, 1, 4], [("s", "m.mat", 0)]) },
        { "Truncated data in FMT v8 lights", () => BuildLegacy(8, Quad(), QuadIndices, [("s", "m.mat", 0)], lights: 1)[..^0x30] },
        { "Truncated data in FMT v6 header", () => BuildLegacy(6, Quad(), QuadIndices, [("s", "m.mat", 0)])[..30] },
        { "string table offset 2147483648", () => WithByte(BuildLegacy(6, Quad(), QuadIndices, [("s", "m.mat", 0)]), 42, 0x80) },
        { "string table offset 64", () => WithByte(BuildLegacy(6, Quad(), QuadIndices, [("s", "m.mat", 0)]), 43, 64) },
    };

    private static byte[] WithByte(byte[] bytes, int at, byte value)
    {
        bytes[at] = value;
        return bytes;
    }

    [Theory]
    [MemberData(nameof(BrokenFiles))]
    public void Read_RefusesABrokenFile(string expected, Func<byte[]> build)
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeFmtWriter.Read(build()));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void InspectMeshCommand_ChecksAnOldVersionAgainstItsHeader()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fmt-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string mesh = Path.Combine(dir, "empty.fmt");
            File.WriteAllBytes(mesh, BuildLegacy(6, [], [], []));
            byte[] header = new byte[128];
            header[36] = 1;
            File.WriteAllBytes(mesh + ".header", header);
            Assert.Equal(0, Program.Main(["inspect-mesh", "--in", mesh]));

            header[^1] = 1;
            File.WriteAllBytes(mesh + ".header", header);
            Assert.NotEqual(0, Program.Main(["inspect-mesh", "--in", mesh]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_ChecksAnOldVersionAndSkipsOneWithoutTriangles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "fmt-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string mesh = Path.Combine(dir, "quad.fmt");
            File.WriteAllBytes(mesh, BuildLegacy(7, Quad(), QuadIndices, [("bodyShape", "m.mat", 0)]));
            string lightsOnly = Path.Combine(dir, "lights.fmt");
            File.WriteAllBytes(lightsOnly, BuildLegacy(8, [], [], [], lights: 1));

            string lit = Path.Combine(dir, "lit.fmt");
            File.WriteAllBytes(lit, BuildLegacy(6, Quad(), QuadIndices, [("bodyShape", "m.mat", 0)], lights: 2));
            Assert.Contains(PoeGlbSourceLoader.Load(lit).Notices, n => n.Contains("2 light(s)", StringComparison.Ordinal));
            Assert.DoesNotContain(PoeGlbSourceLoader.Load(mesh).Notices, n => n.Contains("light(s)", StringComparison.Ordinal));

            PoeGlbRoundTripReport ok = PoeGlbRoundTrip.CheckFile(mesh);
            PoeGlbRoundTripReport skip = PoeGlbRoundTrip.CheckFile(lightsOnly);

            Assert.True(ok.Status == "PASS", ok.Detail);
            Assert.Equal("SKIP", skip.Status);
            Assert.Contains("no triangles", skip.Detail);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
