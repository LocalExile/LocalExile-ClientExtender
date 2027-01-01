using System.Numerics;
using System.Reflection;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class Batch4PipelineHardeningTests
{
    private static readonly int[] SampleJointMap = [0, 1];

    [Fact]
    public void PoeSmdWriter_ThrowsOnShapeCountExceedingUInt16()
    {
        var verts = new PoeVertex[]
        {
            new(Vector3.Zero, Vector3.UnitZ, Vector3.UnitX, 1f, Vector2.Zero, 0, 255, 0, 0),
        };
        var shapes = Enumerable.Range(0, ushort.MaxValue + 1)
            .Select(i => new PoeShapeRange($"s{i}", 0, 0))
            .ToArray();

        Assert.Throws<InvalidDataException>(() => PoeSmdWriter.Write(verts, [0, 0, 0], shapes));
    }

    [Fact]
    public void GlbToSmdConverter_MapJoint_ThrowsOnOutOfRangeJointIndex()
    {
        MethodInfo mi = typeof(GlbToSmdConverter).GetMethod("MapJoint", BindingFlags.Static | BindingFlags.NonPublic)!;
        var tie = Assert.Throws<TargetInvocationException>(() => mi.Invoke(null, [(ushort)5, SampleJointMap, 2]));
        Assert.IsType<InvalidDataException>(tie.InnerException);
    }

    [Theory]
    [InlineData(0, 4, 1, 28u)]
    [InlineData(4, -1, 1, 28u)]
    [InlineData(4, 4, 0, 28u)]
    [InlineData(4, 4, 32, 28u)]
    [InlineData(16, 16, 6, 28u)]
    [InlineData(1 << 20, 1 << 20, 1, 28u)]
    public void DdsTextureConverter_ComputeExpectedPayloadBytes_RejectsInvalidBounds(
        int width, int height, int mips, uint dxgiFormat)
    {
        MethodInfo mi = typeof(DdsTextureConverter).GetMethod(
            "ComputeExpectedPayloadBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        var tie = Assert.Throws<TargetInvocationException>(
            () => mi.Invoke(null, [width, height, mips, dxgiFormat]));
        Assert.IsType<InvalidDataException>(tie.InnerException);
    }

    [Fact]
    public void DdsTextureConverter_ComputeExpectedPayloadBytes_AcceptsValidMipChain()
    {
        MethodInfo mi = typeof(DdsTextureConverter).GetMethod(
            "ComputeExpectedPayloadBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
        // 4x4 RGBA8: 4x4*4 + 2x2*4 + 1x1*4 = 64 + 16 + 4 = 84 bytes.
        int bytes = (int)mi.Invoke(null, [4, 4, 3, 28u])!;
        Assert.Equal(84, bytes);
    }
}
