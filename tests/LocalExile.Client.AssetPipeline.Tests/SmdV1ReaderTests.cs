using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class SmdV1ReaderTests
{
    // Normals/tangents chosen so that snorm8 encoding is exact enough to compare decoded values.
    private static PoeVertex[] Vertices() =>
    [
        new(new Vector3(0f, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, 1f, new Vector2(0f, 0f), 0, 255, 0, 0),
        new(new Vector3(10f, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, -1f, new Vector2(1f, 0f), 0, 128, 1, 127),
        new(new Vector3(10f, 10f, 0f), new Vector3(0f, 0.6f, 0.8f), Vector3.UnitX, 1f, new Vector2(1f, 1f), 1, 255, 0, 0),
        new(new Vector3(0f, 10f, 0f), -Vector3.UnitY, -Vector3.UnitZ, 1f, new Vector2(0f, 1f), 0, 200, 1, 55),
    ];

    private static readonly uint[] QuadIndices = [0, 1, 2, 0, 2, 3];

    private static byte Snorm(float c) => unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(c * 127f), -127, 127));

    /// <summary>Writes a version 1 .smd the way the stock files are laid out (see PoeSmdWriter.ReadV1).</summary>
    internal static byte[] BuildV1(
        IReadOnlyList<PoeVertex> vertices,
        IReadOnlyList<uint> indices,
        IReadOnlyList<(string Name, uint FirstTriangle)> shapes,
        int trailerBytes = 32,
        uint? nameBytesOverride = null,
        byte headerByte9 = 4)
    {
        int vertCount = vertices.Count;
        int triCount = indices.Count / 3;
        bool wide = vertCount > 0xFFFF;
        byte[][] names = shapes.Select(s => Encoding.Unicode.GetBytes(s.Name)).ToArray();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)1);
        w.Write((uint)triCount);
        w.Write((uint)vertCount);
        w.Write(headerByte9);
        w.Write((ushort)shapes.Count);
        w.Write(nameBytesOverride ?? (uint)names.Sum(n => n.Length));
        PoeBounds b = PoeBounds.Compute(vertices.ToArray());
        foreach (float f in new[] { b.MinX, b.MaxX, b.MinY, b.MaxY, b.MinZ, b.MaxZ })
        {
            w.Write(f);
        }

        for (int i = 0; i < shapes.Count; i++)
        {
            w.Write((uint)names[i].Length);
            w.Write(shapes[i].FirstTriangle);
        }

        foreach (byte[] n in names)
        {
            w.Write(n);
        }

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

        foreach (PoeVertex v in vertices)
        {
            w.Write(v.Position.X);
            w.Write(v.Position.Y);
            w.Write(v.Position.Z);
            // Stock v1 stores 128 as zero: the v3 signed byte with its top bit flipped.
            w.Write((byte)(Snorm(v.Normal.X) ^ 0x80));
            w.Write((byte)(Snorm(v.Normal.Y) ^ 0x80));
            w.Write((byte)(Snorm(v.Normal.Z) ^ 0x80));
            w.Write((byte)128);
            w.Write((byte)(Snorm(v.Tangent.X) ^ 0x80));
            w.Write((byte)(Snorm(v.Tangent.Y) ^ 0x80));
            w.Write((byte)(Snorm(v.Tangent.Z) ^ 0x80));
            w.Write((byte)(v.Handedness < 0 ? 1 : 255));
            w.Write(BitConverter.HalfToUInt16Bits((Half)v.Uv.X));
            w.Write(BitConverter.HalfToUInt16Bits((Half)v.Uv.Y));
            w.Write(new[] { v.Bone0, v.Bone1, v.Bone2, v.Bone3, v.Weight0, v.Weight1, v.Weight2, v.Weight3 });
        }

        w.Write(new byte[trailerBytes]);
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] Quad(int trailerBytes = 32) =>
        BuildV1(Vertices(), QuadIndices, [("BodyShape", 0), ("CapeShape", 1)], trailerBytes);

    [Fact]
    public void V1ReadsTheSameVerticesAsTheSameMeshInV3()
    {
        PoeVertex[] vertices = Vertices();
        var v3Shapes = new[] { new PoeShapeRange("BodyShape", 0, 3), new PoeShapeRange("CapeShape", 3, 3) };
        PoeSmdMesh v3 = PoeSmdWriter.Read(PoeSmdWriter.Write(vertices, QuadIndices, v3Shapes).SmdBytes);

        PoeSmdMesh v1 = PoeSmdWriter.Read(Quad());

        Assert.Equal(1, v1.Version);
        Assert.Equal(0, v1.LodVersion);
        Assert.Equal(0x3Cu, v1.Flags);
        Assert.Equal(1, v1.LodCount);
        Assert.Equal(v3.Indices, v1.Indices);
        Assert.Equal(v3.Vertices.Count, v1.Vertices.Count);
        for (int i = 0; i < v3.Vertices.Count; i++)
        {
            PoeVertex a = v3.Vertices[i], b = v1.Vertices[i];
            Assert.Equal(a.Position, b.Position);
            Assert.Equal(a.Normal, b.Normal);
            Assert.Equal(a.Tangent, b.Tangent);
            Assert.Equal(a.Handedness, b.Handedness);
            Assert.Equal(a.Uv, b.Uv);
            Assert.Equal((a.Bone0, a.Weight0, a.Bone1, a.Weight1, a.Bone2, a.Weight2, a.Bone3, a.Weight3), (b.Bone0, b.Weight0, b.Bone1, b.Weight1, b.Bone2, b.Weight2, b.Bone3, b.Weight3));
        }

        Assert.Equal(vertices[2].Normal.Y, v1.Vertices[2].Normal.Y, 0.01f);
        Assert.Equal(-1f, v1.Vertices[1].Handedness);
        Assert.Equal(new PoeBounds(0f, 10f, 0f, 10f, 0f, 0f), v1.Bounds);
        Assert.Equal([new PoeShapeRange("BodyShape", 0, 3), new PoeShapeRange("CapeShape", 3, 3)], v1.Shapes);
    }

    [Fact]
    public void V1ShapeRangesRunToTheNextShapeAndTheLastToTheEnd()
    {
        uint[] indices = [0, 1, 2, 0, 2, 3, 0, 1, 3, 1, 2, 3];
        byte[] smd = BuildV1(Vertices(), indices, [("a", 0), ("b", 0), ("c", 3)]);
        PoeSmdMesh mesh = PoeSmdWriter.Read(smd);
        Assert.Equal([new PoeShapeRange("a", 0, 0), new PoeShapeRange("b", 0, 9), new PoeShapeRange("c", 9, 3)], mesh.Shapes);
    }

    [Fact]
    public void V1WithMoreThan65535VerticesUses32BitIndices()
    {
        PoeVertex[] vertices = Enumerable.Range(0, 65537)
            .Select(i => new PoeVertex(new Vector3(i, 0f, 0f), Vector3.UnitZ, Vector3.UnitX, 1f, Vector2.Zero))
            .ToArray();
        uint[] indices = [0, 65535, 65536];
        PoeSmdMesh mesh = PoeSmdWriter.Read(BuildV1(vertices, indices, [("bigShape", 0)]));
        Assert.Equal(indices, mesh.Indices);
        Assert.Equal(65536f, mesh.Vertices[65536].Position.X);
    }

    [Fact]
    public void V1KeepsALongerSkinTrailer()
    {
        Assert.Equal(4, PoeSmdWriter.Read(Quad(trailerBytes: 896)).Vertices.Count);
    }

    [Fact]
    public void InspectReportsV1ShapeNames()
    {
        SmdValidationInfo info = PoeSmdWriter.Inspect(Quad());
        Assert.Equal(1, info.Version);
        Assert.Equal(4, info.VertexCount);
        Assert.Equal(2, info.TriangleCount);
        Assert.Equal(["BodyShape", "CapeShape"], info.Shapes.Select(s => s.Name));
    }

    [Fact]
    public void V1HasOneLevel()
    {
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(() => PoeSmdWriter.Read(Quad(), lod: 1));
        Assert.Contains("1 LOD level", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V2IsStillRefused()
    {
        byte[] smd = Quad();
        smd[0] = 2;
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("v1 and v3", ex.Message, StringComparison.Ordinal);
        Assert.Contains("got v2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1WithoutTrailerIsRejected()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(Quad(trailerBytes: 31)));
        Assert.Contains("trailer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1NameBytesMustMatchTheHeader()
    {
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("BodyShape", 0), ("CapeShape", 1)], nameBytesOverride: 2);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("the header says 2", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0u, 3u)] // past the triangle count
    [InlineData(1u, 1u)] // the first shape does not start at 0
    [InlineData(1u, 0u)] // before the previous shape
    public void V1ShapeStartsMustBeInOrderAndInRange(uint first, uint second)
    {
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("a", first), ("b", second)]);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("starts at triangle", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1ShapeStartingBeforeThePreviousOneIsRejected()
    {
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("a", 0), ("b", 2), ("c", 1)]);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("shape 2 starts at triangle 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1IndexOutOfRangeIsRejected()
    {
        byte[] smd = BuildV1(Vertices(), [0, 1, 4], [("a", 0)]);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("out of range", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(50)] // in the shape table
    [InlineData(80)] // in the names
    [InlineData(96)] // in the indices
    [InlineData(120)] // in the vertices
    public void V1CutShortIsRejected(int length)
    {
        byte[] smd = Quad();
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd.AsSpan(0, length)));
        Assert.Contains("SMD v1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1DecodesStockStyleBiasedBytes()
    {
        // One vertex written byte by byte as a stock v1 file stores it: 128 is zero, 255 is +1, 1 is -1.
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("BodyShape", 0)]);
        int vertexStart = smd.Length - 32 - (4 * 32);
        byte[] raw = [0x80, 0x80, 0xFF, 0x80, 0x01, 0x80, 0x80, 0x01];
        raw.CopyTo(smd, vertexStart + 12);
        PoeVertex v = PoeSmdWriter.Read(smd).Vertices[0];
        Assert.Equal(new Vector3(0f, 0f, 1f), v.Normal);
        Assert.Equal(new Vector3(-1f, 0f, 0f), v.Tangent);
        Assert.Equal(-1f, v.Handedness);

        raw[7] = 0xFF;
        raw.CopyTo(smd, vertexStart + 12);
        Assert.Equal(1f, PoeSmdWriter.Read(smd).Vertices[0].Handedness);
    }

    [Fact]
    public void V1WithNoTrianglesAndNoShapesIsAnEmptyMesh()
    {
        PoeSmdMesh mesh = PoeSmdWriter.Read(BuildV1(Vertices(), [], []));
        Assert.Empty(mesh.Indices);
        Assert.Empty(mesh.Shapes);
        Assert.Equal(4, mesh.Vertices.Count);
    }

    [Fact]
    public void V1WithTrianglesButNoShapesIsRejected()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(BuildV1(Vertices(), QuadIndices, [])));
        Assert.Contains("no shapes", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1ShapeWithAnEmptyNameIsRead()
    {
        PoeSmdMesh mesh = PoeSmdWriter.Read(BuildV1(Vertices(), QuadIndices, [(string.Empty, 0), ("CapeShape", 1)]));
        Assert.Equal([new PoeShapeRange(string.Empty, 0, 3), new PoeShapeRange("CapeShape", 3, 3)], mesh.Shapes);
    }

    [Fact]
    public void V1ShapeNameWithAnOddByteLengthIsRejected()
    {
        byte[] smd = Quad();
        BinaryPrimitives.WriteUInt32LittleEndian(smd.AsSpan(40), 17);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("name length 17", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void V1WithAnUnknownHeaderByteIsRejected()
    {
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("BodyShape", 0)], headerByte9: 3);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("header byte 9", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 0xFFFFFFFFu)] // triangles
    [InlineData(5, 0x80000000u)] // vertices
    public void V1WithHugeCountsIsRejectedAsBadData(int offset, uint value)
    {
        byte[] smd = Quad();
        BinaryPrimitives.WriteUInt32LittleEndian(smd.AsSpan(offset), value);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("counts out of range", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x03FFFFFFu, 2u)] // vertex bytes just under int.MaxValue
    [InlineData(70000u, 0x0AAAAAAAu)] // index bytes just under int.MaxValue (4-byte indices above 65535 vertices)
    public void V1CountsJustUnderTheLimitAreTruncatedNotOverflowed(uint vertices, uint triangles)
    {
        byte[] smd = BuildV1(Vertices(), QuadIndices, [("BodyShape", 0)]);
        BinaryPrimitives.WriteUInt32LittleEndian(smd.AsSpan(1), triangles);
        BinaryPrimitives.WriteUInt32LittleEndian(smd.AsSpan(5), vertices);
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(smd));
        Assert.Contains("Truncated", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AV1FileShorterThan45BytesIsTooShort()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Read(Quad().AsSpan(0, 44)));
        Assert.Contains("SMD too short", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateRefusesV1()
    {
        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Validate(Quad(), new byte[64]));
        Assert.Contains("Use Inspect for v1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RoundTripExpectsTheImportersExactShapeNames()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The importer keeps '_' and ignores case: Body_Shape and BodyShape differ, bodyshape repeats BodyShape.
        Assert.Equal("body_Shape", PoeGlbRoundTrip.ImporterShapeName("Body_Shape", 0, used));
        Assert.Equal("bodyShape", PoeGlbRoundTrip.ImporterShapeName("BodyShape", 1, used));
        Assert.Equal("bodyShape1", PoeGlbRoundTrip.ImporterShapeName("bodyshape", 2, used));
        Assert.Equal("bodyShape2", PoeGlbRoundTrip.ImporterShapeName("Body Shape", 3, used));
        Assert.Equal("shape4Shape", PoeGlbRoundTrip.ImporterShapeName(string.Empty, 4, used));
    }

    [Theory]
    [InlineData("body_Shape", "bodyShape", "bodyShape1", true)] // what the importer writes
    [InlineData("bodyShape", "bodyShape", "bodyShape1", false)] // the '_' dropped: not the importer
    [InlineData("body_Shape", "bodyShape", "bodyShape", false)] // the repeat not numbered
    [InlineData("body_Shape", "bodyShape", "bodyShape2", false)] // wrong number
    public void RoundTripAcceptsOnlyTheImportersExactRenames(string first, string second, string third, bool accepted)
    {
        PoeSmdMesh mesh = PoeSmdWriter.Read(BuildV1(Vertices(), [.. QuadIndices, .. QuadIndices], [("Body_Shape", 0), ("BodyShape", 2), ("BodyShape", 3)]));
        PoeGlbMeshInput a = PoeGlbMeshInput.FromSmd(mesh, []);
        string[] names = [first, second, third];
        PoeGlbMeshInput b = a with { Shapes = [.. a.Shapes.Select((s, i) => s with { Name = names[i] })] };
        List<string> problems = [], warnings = [];
        float pos = 0f, uv = 0f, nrm = 0f, w = 0f;
        PoeGlbRoundTrip.CompareMesh(a, null, b, null, problems, warnings, ref pos, ref uv, ref nrm, ref w);
        if (accepted)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Contains(" name '", Assert.Single(problems), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("bodyShape", true)] // already importer form, repeat numbered: accepted
    [InlineData("bodyShape", false, "bodyShape")] // repeat not numbered: rejected even though nothing changed
    public void RoundTripChecksNamesAlreadyInImporterForm(string first, bool accepted, string second = "bodyShape1")
    {
        PoeSmdMesh mesh = PoeSmdWriter.Read(BuildV1(Vertices(), QuadIndices, [("bodyShape", 0), ("bodyShape", 1)]));
        PoeGlbMeshInput a = PoeGlbMeshInput.FromSmd(mesh, []);
        string[] names = [first, second];
        PoeGlbMeshInput b = a with { Shapes = [.. a.Shapes.Select((s, i) => s with { Name = names[i] })] };
        List<string> problems = [], warnings = [];
        float pos = 0f, uv = 0f, nrm = 0f, w = 0f;
        PoeGlbRoundTrip.CompareMesh(a, null, b, null, problems, warnings, ref pos, ref uv, ref nrm, ref w);
        Assert.Equal(accepted ? 0 : 1, problems.Count);
        Assert.Equal(accepted, warnings.Any(x => x.StartsWith("1 shape name(s)", StringComparison.Ordinal)));
    }

    [Fact]
    public void RoundTripChecksAV1MeshWithItsRig()
    {
        var bones = new[]
        {
            new AstBone("root", -1, Matrix4x4.Identity),
            new AstBone("tip", 0, Matrix4x4.CreateTranslation(10f, 0f, 2f)),
        };
        var track = new AstBoneTrack(
            1,
            [new AstVec3Keyframe(0f, Vector3.One), new AstVec3Keyframe(10f, Vector3.One)],
            [new AstQuatKeyframe(0f, Quaternion.Identity), new AstQuatKeyframe(10f, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f))],
            [new AstVec3Keyframe(0f, new Vector3(10f, 0f, 2f)), new AstVec3Keyframe(10f, new Vector3(10f, 5f, 2f))]);
        byte[] ast = PoeAstWriter.WriteV7(bones, [new AstAnimationClip("wave", 30, (byte)'l', [track])]);
        // Stock v1 files can repeat a shape name; the importer numbers the repeat, which is a warning, not a failure.
        // Body_Shape and BodyShape stay apart (the importer keeps '_'); the second BodyShape becomes bodyShape1.
        byte[] smd = BuildV1(Vertices(), [.. QuadIndices, .. QuadIndices], [("Body_Shape", 0), ("BodyShape", 2), ("BodyShape", 3)]);
        string dir = Path.Combine(Path.GetTempPath(), "lece-smd-v1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "rig_test.smd"), smd);
            File.WriteAllBytes(Path.Combine(dir, "rig.ast"), ast);
            PoeGlbRoundTripReport report = PoeGlbRoundTrip.CheckFile(Path.Combine(dir, "rig_test.smd"));
            Assert.True(report.Status == "PASS", report.Detail);
            Assert.True(report.Stable);
            Assert.Contains("3 shape name(s)", report.Warnings, StringComparison.Ordinal);
            Assert.Contains("repeated names also numbered", report.Warnings, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
