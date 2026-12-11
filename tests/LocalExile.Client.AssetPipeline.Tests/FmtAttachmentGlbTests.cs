using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

/// <summary>.fmt attachment points travel through glTF as empty nodes named <c>attach:&lt;name&gt;:&lt;point&gt;</c>.</summary>
public sealed class FmtAttachmentGlbTests
{
    private static PoeGlbMeshInput Triangle(params PoeFmtAttachment[] attachments) => new(
        [Vector3.Zero, new Vector3(10f, 0f, 0f), new Vector3(0f, 10f, -20f)],
        [-Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitZ],
        [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
        [0, 2, 1],
        [new PoeGlbShape("triShape", "Art/a.mat", 0, 3)])
    {
        Attachments = attachments,
    };

    private static readonly PoeFmtAttachment Fire = new(1, "fire1", [new Vector3(1.5f, -2f, -30f), new Vector3(4f, 5f, -31.25f)]);
    private static readonly PoeFmtAttachment Blade = new(1, "blade", [new Vector3(0f, 0f, -7f)]);

    private static PoeFmtAssetBundle Import(byte[] glb, PoeFmtMeshOptions? options = null) =>
        GlbToFmtConverter.Convert(GlbParser.Parse(glb), options ?? new PoeFmtMeshOptions { EmitAoWrapper = false });

    private static JsonNode Json(byte[] glb) => JsonNode.Parse(glb.AsSpan(20, BitConverter.ToInt32(glb, 12)))!;

    /// <summary>Re-packs a .glb with an edited JSON chunk and its original BIN chunk.</summary>
    private static byte[] WithJson(byte[] glb, JsonNode json)
    {
        int jsonLen = BitConverter.ToInt32(glb, 12);
        byte[] bin = glb[(20 + jsonLen)..];
        byte[] text = Encoding.UTF8.GetBytes(json.ToJsonString());
        int padded = (text.Length + 3) & ~3;
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(0x46546C67u);
        w.Write(2u);
        w.Write(12 + 8 + padded + bin.Length);
        w.Write(padded);
        w.Write(0x4E4F534Au);
        w.Write(text);
        for (int i = text.Length; i < padded; i++)
        {
            w.Write((byte)' ');
        }

        w.Write(bin);
        return ms.ToArray();
    }

    private static byte[] WithExtraNodes(params JsonObject[] extra)
    {
        byte[] glb = PoeToGlbExporter.Export(Triangle()).Glb;
        JsonNode json = Json(glb);
        var nodes = json["nodes"]!.AsArray();
        var roots = json["scenes"]![0]!["nodes"]!.AsArray();
        foreach (JsonObject node in extra)
        {
            nodes.Add(node);
            roots.Add(nodes.Count - 1);
        }

        return WithJson(glb, json);
    }

    private static JsonObject Empty(string name, float x = 0f, float y = 0f, float z = 0f) =>
        new() { ["name"] = name, ["translation"] = new JsonArray(x, y, z) };

    [Fact]
    public void Export_WritesOneEmptyPerPointInGltfAxes()
    {
        PoeGlbExportResult result = PoeToGlbExporter.Export(Triangle(Fire, Blade));
        var nodes = Json(result.Glb)["nodes"]!.AsArray().Select(n => n!).ToList();
        var att = nodes.Where(n => n["name"]!.GetValue<string>().StartsWith("attach:", StringComparison.Ordinal)).ToList();
        Assert.Equal(["attach:fire1:0", "attach:fire1:1", "attach:blade:0"], att.Select(n => n["name"]!.GetValue<string>()));
        Vector3 expected = PoeToGlbExporter.PoeToGltfAxes(Fire.Points[1]);
        Assert.Equal([expected.X, expected.Y, expected.Z], att[1]["translation"]!.AsArray().Select(v => v!.GetValue<float>()));
        Assert.All(att, n => Assert.Null(n["mesh"]));
        Assert.Empty(result.Notices);
    }

    [Fact]
    public void ExportThenImport_GivesBackTheSameAttachments()
    {
        PoeFmtAssetBundle bundle = Import(PoeToGlbExporter.Export(Triangle(Fire, Blade)).Glb);
        PoeFmtMesh fmt = PoeFmtWriter.Read(bundle.Files[bundle.FmtVirtualPath]);
        Assert.Equal(2, fmt.Attachments.Count);
        Assert.Equal(["fire1", "blade"], fmt.Attachments.Select(a => a.Name));
        Assert.All(fmt.Attachments, a => Assert.Equal(GlbToFmtConverter.AttachmentFlags, a.Flags));
        Assert.Equal(Fire.Points, fmt.Attachments[0].Points);
        Assert.Equal(Blade.Points, fmt.Attachments[1].Points);
        Assert.Equal(2, bundle.Attachments.Count);
        PoeFmtWriter.Validate(bundle.Files[bundle.FmtVirtualPath], bundle.Files[bundle.FmtVirtualPath + ".header"]);
    }

    [Fact]
    public void Import_AttachmentsFollowSpanAndCentering()
    {
        // The fire point sits on the triangle's third vertex; after --span/--center it must still sit on that vertex.
        var onVertex = new PoeFmtAttachment(1, "fire", [new Vector3(0f, 10f, -20f)]);
        byte[] glb = PoeToGlbExporter.Export(Triangle(onVertex)).Glb;
        PoeFmtAssetBundle bundle = Import(glb, new PoeFmtMeshOptions { EmitAoWrapper = false, TargetLongestHorizontalSpan = 84f, CenterBase = true });
        PoeFmtMesh fmt = PoeFmtWriter.Read(bundle.Files[bundle.FmtVirtualPath]);
        Vector3 point = Assert.Single(Assert.Single(fmt.Attachments).Points);
        Assert.Contains(fmt.Vertices, v => Vector3.Distance(v.Position, point) < 1e-3f);
        Assert.NotEqual(onVertex.Points[0], point);
    }

    [Fact]
    public void Import_UsesTheWorldPositionOfAParentedEmpty()
    {
        JsonObject parent = Empty("holder", 10f, 0f, 0f);
        byte[] glb = PoeToGlbExporter.Export(Triangle()).Glb;
        JsonNode json = Json(glb);
        var nodes = json["nodes"]!.AsArray();
        var roots = json["scenes"]![0]!["nodes"]!.AsArray();
        int parentIndex = nodes.Count;
        parent["children"] = new JsonArray(parentIndex + 1);
        nodes.Add(parent);
        nodes.Add(Empty("attach:emit:0", 0f, 2f, 0f));
        roots.Add(parentIndex);

        PoeFmtAssetBundle bundle = Import(WithJson(glb, json));
        Vector3 point = Assert.Single(Assert.Single(bundle.Attachments).Points);
        Assert.Equal(GlbToPoeMeshConverter.GltfToPoeAxes(new Vector3(10f, 2f, 0f)), point);
    }

    [Fact]
    public void Import_UsesTheWorldPositionUnderARotatedScaledParent()
    {
        JsonObject parent = Empty("holder", 10f, 0f, 0f);
        parent["rotation"] = new JsonArray(0f, 0.70710678f, 0f, 0.70710678f); // 90 degrees about +Y
        parent["scale"] = new JsonArray(2f, 2f, 2f);
        byte[] glb = PoeToGlbExporter.Export(Triangle()).Glb;
        JsonNode json = Json(glb);
        var nodes = json["nodes"]!.AsArray();
        var roots = json["scenes"]![0]!["nodes"]!.AsArray();
        int parentIndex = nodes.Count;
        parent["children"] = new JsonArray(parentIndex + 1);
        nodes.Add(parent);
        nodes.Add(Empty("attach:emit:0", 0f, 2f, 1f));
        roots.Add(parentIndex);

        PoeFmtAssetBundle bundle = Import(WithJson(glb, json));
        Vector3 point = Assert.Single(Assert.Single(bundle.Attachments).Points);
        // world = T + R(S * local) = (10, 0, 0) + Ry90((0, 4, 2)) = (12, 4, 0)
        Vector3 expected = GlbToPoeMeshConverter.GltfToPoeAxes(new Vector3(12f, 4f, 0f));
        Assert.True(Vector3.Distance(expected, point) < 1e-4f, $"{point} != {expected}");
    }

    [Fact]
    public void Import_RejectsAnOverflowingScaledPosition()
    {
        byte[] glb = WithExtraNodes(Empty("attach:fire:0", float.MaxValue));
        var ex = Assert.Throws<InvalidDataException>(() => Import(glb, new PoeFmtMeshOptions { TargetLongestHorizontalSpan = 84f }));
        Assert.Contains("attach:fire:0", ex.Message);
        Assert.Contains("non-finite", ex.Message);
    }

    [Fact]
    public void Import_OrdersPointsByIndexNotByNodeOrder()
    {
        byte[] glb = WithExtraNodes(Empty("attach:trail:1", 0f, 1f, 0f), Empty("attach:trail:0", 0f, 0f, 0f), Empty("attach:trail:2", 0f, 2f, 0f));
        PoeFmtAttachment trail = Assert.Single(Import(glb).Attachments);
        Assert.Equal([0f, -1f, -2f], trail.Points.Select(p => p.Z));
    }

    [Theory]
    [InlineData("attach:fire", "must be named attach:<name>:<point>")]
    [InlineData("attach:fire:0.001", "Blender adds .001")]
    [InlineData("attach:fi re:0", "must be named attach:<name>:<point>")]
    [InlineData("attach:fire:01", "must be named attach:<name>:<point>")]
    [InlineData("attach:fire:0\n", "must be named attach:<name>:<point>")]
    public void Import_RejectsBadNodeNames(string name, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => Import(WithExtraNodes(Empty(name))));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public void Import_RejectsGapsDuplicatesAndMeshNodes()
    {
        Assert.Contains("without gaps", Assert.Throws<InvalidDataException>(() =>
            Import(WithExtraNodes(Empty("attach:fire:0"), Empty("attach:fire:2")))).Message);
        Assert.Contains("point 0 twice", Assert.Throws<InvalidDataException>(() =>
            Import(WithExtraNodes(Empty("attach:fire:0"), Empty("attach:fire:0")))).Message);
        Assert.Contains("must be empties", Assert.Throws<InvalidDataException>(() =>
            Import(WithExtraNodes(new JsonObject { ["name"] = "attach:fire:0", ["mesh"] = 0 }))).Message);
    }

    [Fact]
    public void Import_WithoutAttachmentNodes_WritesNone()
    {
        PoeFmtAssetBundle bundle = Import(WithExtraNodes(Empty("fire1"), Empty("attachment_helper")));
        Assert.Empty(bundle.Attachments);
        Assert.Empty(PoeFmtWriter.Read(bundle.Files[bundle.FmtVirtualPath]).Attachments);
    }

    [Fact]
    public void Export_RepeatedNameOrOtherFlags_IsANotice()
    {
        var second = new PoeFmtAttachment(1, "blade", [Vector3.One]);
        var flagged = new PoeFmtAttachment(3, "mid", [Vector3.One]);
        PoeGlbExportResult result = PoeToGlbExporter.Export(Triangle(Blade, second, flagged));
        Assert.Contains(result.Notices, n => n.Contains("'blade' appears more than once", StringComparison.Ordinal));
        Assert.Contains(result.Notices, n => n.Contains("'mid' has flags 3", StringComparison.Ordinal));
        Assert.Equal(2, Import(result.Glb).Attachments.Count);

        var problems = new List<string>();
        var warnings = new List<string>();
        float posErr = 0f;
        PoeGlbRoundTrip.CompareAttachments([Blade, second, flagged], Import(result.Glb).Attachments, problems, warnings, ref posErr);
        Assert.Empty(problems);
        Assert.Equal(2, warnings.Count);
        Assert.Equal(0f, posErr);
    }

    [Fact]
    public void CompareAttachments_FlagsAMovedOrMissingPoint()
    {
        var problems = new List<string>();
        float posErr = 0f;
        PoeGlbRoundTrip.CompareAttachments([Fire], [new PoeFmtAttachment(1, "fire1", [Fire.Points[0], Fire.Points[1] + Vector3.UnitX])], problems, [], ref posErr);
        Assert.Empty(problems);
        Assert.True(posErr > PoeGlbRoundTrip.PositionTolerance);

        PoeGlbRoundTrip.CompareAttachments([Fire, Blade], [Fire], problems, [], ref posErr);
        Assert.Contains("attachment count 2 -> 1", problems);
    }
}
