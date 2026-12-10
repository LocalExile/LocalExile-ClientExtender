using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class AstTrackDecodingTests
{
    // One v8 track for bone 0: 1 scale key, 1 rotation key, 1 translation key (29-byte header + 52 bytes of keys).
    internal static byte[] BuildTrackBlob(byte version = 8, float tx = 1f, uint boneIndex = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)0); // kind
        bw.Write(boneIndex); // bone index
        bw.Write(1u); // scale keys
        bw.Write(1u); // rotation keys
        bw.Write(1u); // translation keys
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(0u);
        if (version >= 10)
        {
            bw.Write(0u); // v10+ track flags
        }

        bw.Write(0f); bw.Write(1f); bw.Write(1f); bw.Write(1f);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0.6f); bw.Write(0.8f);
        bw.Write(0f); bw.Write(tx); bw.Write(2f); bw.Write(3f);
        bw.Flush();
        return ms.ToArray();
    }

    // Minimal v8 .ast: one root bone, one clip with one track whose bundle chunk is "compressed" (opaque bytes).
    internal static byte[] BuildV8Ast(byte[] compressedChunk, int rawSize, int declaredTracks = 1, byte version = 8, int lights = 0)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(version); // v8 or v9 (same clip header)
        bw.Write((byte)1); // bones
        bw.Write((byte)0); // header unknown
        bw.Write(1u); // animations
        bw.Write((byte)lights);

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

        for (int l = 0; l < lights; l++)
        {
            // Light record: name length, fixed data (55 bytes after the length in v8, 59 in v9+), name.
            bw.Write((byte)5);
            bw.Write(new byte[version >= 9 ? 59 : 55]);
            bw.Write(Encoding.ASCII.GetBytes("light"));
        }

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

    // v12 .ast with one root bone and two clips: the first carries a second name ("idle" + "base"), the second does not.
    private static (byte[] Ast, byte[] Blob) BuildV12TwoClipAst()
    {
        byte[] first = BuildTrackBlob(12, tx: 1f);
        byte[] second = BuildTrackBlob(12, tx: 7f);
        byte[] blob = [.. first, .. second];

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write((byte)12); // version
        bw.Write((byte)1); // bones
        bw.Write((byte)0); // header unknown
        bw.Write(2u); // animations
        bw.Write((byte)0); // lights
        bw.Write((byte)0xFF); // sibling
        bw.Write((byte)0xFF); // child
        Matrix4x4 m = Matrix4x4.Identity;
        foreach (float f in new[] { m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44 })
        {
            bw.Write(f);
        }

        bw.Write((byte)4); // name length
        bw.Write((byte)0); // flags
        bw.Write(Encoding.ASCII.GetBytes("root"));

        void Clip(string name, string? secondName, byte fps, byte playback, int offset, int size)
        {
            bw.Write((byte)1); // tracks
            bw.Write((byte)0);
            bw.Write(fps);
            bw.Write(playback);
            bw.Write((byte)(secondName is null ? 0 : 1));
            bw.Write((byte)name.Length);
            bw.Write((byte)(secondName?.Length ?? 0));
            bw.Write((uint)offset);
            bw.Write((uint)size);
            bw.Write(Encoding.ASCII.GetBytes(name));
            if (secondName is not null)
            {
                bw.Write(Encoding.ASCII.GetBytes(secondName));
            }
        }

        Clip("idle", "base", 30, (byte)'l', 0, first.Length);
        Clip("run", null, 60, (byte)'o', first.Length, second.Length);

        byte[] header = new byte[64];
        BitConverter.GetBytes(blob.Length).CopyTo(header, 0);
        BitConverter.GetBytes(1).CopyTo(header, 36);
        BitConverter.GetBytes(256 * 1024).CopyTo(header, 40);
        BitConverter.GetBytes(3).CopyTo(header, 60);
        bw.Write(header);
        bw.Write(new byte[] { 9, 9, 9 });
        bw.Flush();
        return (ms.ToArray(), blob);
    }

    [Fact]
    public void Read_V12ClipWithSecondName_KeepsFollowingClipAligned()
    {
        (byte[] ast, byte[] blob) = BuildV12TwoClipAst();

        AstSkeleton skel = PoeAstWriter.Read(ast, (_, _) => blob);

        Assert.Equal(["idle", "run"], skel.Animations.Select(c => c.Name));
        AstAnimationClip run = skel.Animations[1];
        Assert.Equal(60, run.Fps);
        Assert.Equal((byte)'o', run.Playback);
        Assert.Equal(new Vector3(7f, 2f, 3f), Assert.Single(Assert.Single(run.Tracks).TranslationKeys).Value);
        Assert.Equal(new Vector3(1f, 2f, 3f), Assert.Single(Assert.Single(skel.Animations[0].Tracks).TranslationKeys).Value);
    }

    [Fact]
    public void Read_V8TrackBlobWithLeftoverBytes_Throws()
    {
        byte[] blob = [.. BuildTrackBlob(), 0, 0, 0, 0];
        byte[] ast = BuildV8Ast([9, 9, 9], blob.Length);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeAstWriter.Read(ast, (_, _) => blob));
        Assert.Contains("consumed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public void Read_WithLight_SkipsVersionSpecificLightRecord(byte version)
    {
        byte[] blob = BuildTrackBlob();
        byte[] ast = BuildV8Ast([9, 9, 9], blob.Length, version: version, lights: 2);

        AstSkeleton skel = PoeAstWriter.Read(ast, (_, _) => blob);

        Assert.Equal(2, skel.LightCount);
        Assert.Equal("idle", Assert.Single(skel.Animations).Name);
        Assert.Single(skel.Animations[0].Tracks);
    }

    [Fact]
    public void Read_LightAnimationTrack_ThrowsNotSupported()
    {
        byte[] blob = BuildTrackBlob(boneIndex: 1);
        byte[] ast = BuildV8Ast([9, 9, 9], blob.Length, version: 9, lights: 1);

        NotSupportedException ex = Assert.Throws<NotSupportedException>(() => PoeAstWriter.Read(ast, (_, _) => blob));
        Assert.Contains("animates light 0", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void IsTracksNotDecoded_GuardsNullAndClearsDecoderMissingForNonInvalidData()
    {
        Assert.Throws<ArgumentNullException>(() => PoeAstWriter.IsTracksNotDecoded(null!, out _));

        var other = new InvalidOperationException("not an InvalidDataException");
        other.Data["LocalExile.AstTracksNotDecoded"] = true;
        Assert.False(PoeAstWriter.IsTracksNotDecoded(other, out bool decoderMissing));
        Assert.False(decoderMissing);
    }

    [Theory]
    [InlineData(int.MaxValue, 1, 256 * 1024)] // decompressedSize > chunkCount * granularity (pre-alloc DoS)
    [InlineData(80, 2, 256 * 1024)]           // (chunkCount - 1) * granularity >= decompressedSize
    public void Read_V8BadBundleHeaderSizeVsGranularity_ThrowsTracksNotDecodedWithoutOverAllocating(
        int declaredSize,
        int chunkCount,
        int granularity)
    {
        byte[] ast = BuildV8Ast([1, 2, 3, 4, 5, 6, 7, 8], rawSize: 80);
        // Locate the 64-byte bundle header at the tail (64 + 8 = 72 bytes from end, enough for 2 chunk-size entries).
        int headerStart = ast.Length - 72;
        BitConverter.GetBytes(declaredSize).CopyTo(ast, headerStart);
        BitConverter.GetBytes(chunkCount).CopyTo(ast, headerStart + 36);
        BitConverter.GetBytes(granularity).CopyTo(ast, headerStart + 40);

        InvalidDataException ex = Assert.Throws<InvalidDataException>(() => PoeAstWriter.Read(ast));
        Assert.True(PoeAstWriter.IsTracksNotDecoded(ex, out bool decoderMissing));
        Assert.False(decoderMissing);
        Assert.Contains("bad bundle header", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HybridOodleDecoder_RestartsWorkerAfterUnexpectedExit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-ooz-restart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Minimal worker script: replies to one request with a constant 4-byte payload, then exits so the next call
            // hits EOF / HasExited and must restart the worker process cleanly.
            string scriptPath = Path.Combine(tempDir, "flaky_worker.mjs");
            File.WriteAllText(scriptPath, """
                import fs from 'node:fs';
                const chunks = [];
                process.stdin.on('data', (c) => {
                  chunks.push(c);
                  const buf = Buffer.concat(chunks);
                  if (buf.length < 8) return;
                  const uncomp = buf.readUInt32LE(0);
                  const compLen = buf.readUInt32LE(4);
                  if (buf.length < 8 + compLen) return;
                  const marker = buf[8];
                  if (marker === 0xFF) {
                    process.exit(1);
                  }
                  const out = Buffer.alloc(8 + uncomp);
                  out.writeUInt32LE(0, 0);
                  out.writeUInt32LE(uncomp, 4);
                  out.fill(marker, 8);
                  fs.writeSync(1, out);
                  process.exit(0);
                });
                """);

            using var decoder = new LocalExile.Client.AssetPipeline.Dat64.Bundles2Reader.HybridOodleDecoder(scriptPath);

            // First call: Kraken fails on bogus bytes, falls back to node worker which returns 4 bytes of 0x42 and exits.
            byte[] first = decoder.Decompress([0x42, 0x00, 0x00], 4);
            Assert.Equal([0x42, 0x42, 0x42, 0x42], first);

            // Second call: worker crashes immediately (0xFF) -> throws EndOfStreamException/IOException and resets worker.
            Assert.ThrowsAny<IOException>(() => decoder.Decompress([0xFF, 0x00, 0x00], 4));

            // Third call: worker restarts cleanly and succeeds!
            byte[] third = decoder.Decompress([0x55, 0x00, 0x00], 4);
            Assert.Equal([0x55, 0x55, 0x55, 0x55], third);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}