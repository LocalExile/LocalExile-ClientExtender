using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class AstTrackDecodingTests
{
    // One v8 track for bone 0: 1 scale key, 1 rotation key, 1 translation key (29-byte header + 52 bytes of keys).
    private static byte[] BuildTrackBlob()
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)0); // kind
        bw.Write(0u); // bone index
        bw.Write(1u); // scale keys
        bw.Write(1u); // rotation keys
        bw.Write(1u); // translation keys
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0f); bw.Write(1f); bw.Write(1f); bw.Write(1f);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0.6f); bw.Write(0.8f);
        bw.Write(0f); bw.Write(1f); bw.Write(2f); bw.Write(3f);
        bw.Flush();
        return ms.ToArray();
    }

    // Minimal v8 .ast: one root bone, one clip with one track whose bundle chunk is "compressed" (opaque bytes).
    private static byte[] BuildV8Ast(byte[] compressedChunk, int rawSize, int declaredTracks = 1)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)8); // version
        bw.Write((byte)1); // bones
        bw.Write((byte)0); // header unknown
        bw.Write(1u); // animations
        bw.Write((byte)0); // lights

        bw.Write((byte)0xFF); // sibling
        bw.Write((byte)0xFF); // child
        Matrix4x4 m = Matrix4x4.Identity;
        foreach (float f in new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 })
        {
            bw.Write(f);
        }

        bw.Write((byte)4); // name length
        bw.Write((byte)0); // flags (v8+)
        bw.Write(Encoding.ASCII.GetBytes("root"));

        bw.Write((byte)declaredTracks);
        bw.Write((byte)0);
        bw.Write((byte)30); // fps
        bw.Write((byte)'l');
        bw.Write((byte)4); // name length
        bw.Write(0u); // blob offset
        bw.Write((uint)rawSize); // blob size
        bw.Write(Encoding.ASCII.GetBytes("idle"));

        // PoE bundle: u32 uncompressed size at 0, chunk count at 36, granularity at 40, chunk sizes from 60.
        byte[] header = new byte[64];
        BitConverter.GetBytes(rawSize).CopyTo(header, 0);
        BitConverter.GetBytes(1).CopyTo(header, 36);
        BitConverter.GetBytes(256 * 1024).CopyTo(header, 40);
        BitConverter.GetBytes(compressedChunk.Length).CopyTo(header, 60);
        bw.Write(header);
        bw.Write(compressedChunk);
        bw.Flush();
        return ms.ToArray();
    }

    [Fact]
    public void Read_V8WithUndecodableTracks_ThrowsInsteadOfReturningEmptyClips()
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([0xDE, 0xAD, 0xBE, 0xEF, 0x01], blob.Length);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeAstWriter.Read(ast));
        Assert.True(PoeAstWriter.IsTracksNotDecoded(ex, out bool decoderMissing));
        Assert.True(decoderMissing);
        Assert.Contains("animation tracks could not be decoded", ex.Message);
        Assert.Contains("--ooz", ex.Message);
    }

    [Fact]
    public void Read_V8WithFailingCustomDecoder_Throws()
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([1, 2, 3], blob.Length);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() =>
            PoeAstWriter.Read(ast, (_, _) => throw new InvalidOperationException("decoder offline")));
        Assert.True(PoeAstWriter.IsTracksNotDecoded(ex, out bool decoderMissing));
        Assert.False(decoderMissing);
        Assert.Contains("decoder offline", ex.Message);
    }

    [Fact]
    public void Read_V8SkipTracks_ReturnsBonesAndClipHeadersWithoutDecoding()
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([0xDE, 0xAD], blob.Length);

        AstSkeleton skel = PoeAstWriter.Read(ast, skipTracks: true);
        Assert.Equal("root", Assert.Single(skel.Bones).Name);
        AstAnimationClip clip = Assert.Single(skel.Animations);
        Assert.Equal("idle", clip.Name);
        Assert.Empty(clip.Tracks);
        Assert.Equal(1, PoeAstWriter.Inspect(ast).AnimationCount);
    }

    [Fact]
    public void Read_V8WithDecoder_ReturnsTracks()
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([9, 9, 9], blob.Length);

        AstSkeleton skel = PoeAstWriter.Read(ast, (_, rawSize) =>
        {
            Assert.Equal(blob.Length, rawSize);
            return blob;
        });

        AstBoneTrack track = Assert.Single(Assert.Single(skel.Animations).Tracks);
        Assert.Equal(new Vector3(1f, 2f, 3f), Assert.Single(track.TranslationKeys).Value);
        Assert.Equal(new Quaternion(0f, 0f, 0.6f, 0.8f), Assert.Single(track.RotationKeys).Value);
    }

    [Fact]
    public void Read_V8DecoderReturnsShortChunk_Throws()
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([9, 9, 9], blob.Length);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeAstWriter.Read(ast, (_, _) => new byte[blob.Length - 10]));
        Assert.Contains("decoded to", ex.Message);
    }
}
