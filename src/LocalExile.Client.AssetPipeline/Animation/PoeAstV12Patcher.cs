using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;
using OozSharp;

namespace LocalExile.Client.AssetPipeline.Animation;

/// <summary>Stock v12 AST with its seek table. Offsets in the clip table address the uncompressed stream.</summary>
public sealed class PoeAstV12Patcher
{
    private const int Block = 0x40000;
    private readonly int bundle;
    private readonly int rawSize;
    private readonly int[] sizes;
    private readonly List<PoeAstWriter.ClipHeader> headers;
    private readonly byte[] file;
    private readonly string? worker;
    public AstSkeleton Skeleton { get; }
    internal int PayloadOffset => bundle + 60 + 4 * sizes.Length;

    public PoeAstV12Patcher(ReadOnlySpan<byte> astBytes, string? oozWorker = null)
    {
        if (astBytes.Length < 8 || astBytes[0] != 12 || astBytes[2] > astBytes[1])
            throw new InvalidDataException("Expected an AST v12 header.");
        worker = oozWorker ?? DirectoryDat64Source.ResolveOozWorker(Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR"));
        try { Skeleton = PoeAstWriter.ReadCore(astBytes, null, true, out bundle, out headers, strict: true); }
        catch (OverflowException ex) { throw new InvalidDataException("AST count or track offset exceeds Int32.", ex); }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bone in Skeleton.Bones)
            if (string.IsNullOrWhiteSpace(bone.Name) || !names.Add(bone.Name) ||
                !Matrix4x4.Invert(bone.BindPoseLocalMatrix, out var inverse) || !float.IsFinite(inverse.GetDeterminant()))
                throw new InvalidDataException($"Invalid or duplicate AST bone '{bone.Name}'.");
        var b = astBytes[bundle..];
        if (b.Length < 60) throw new InvalidDataException("Missing AST bundle header.");
        rawSize = BinaryPrimitives.ReadInt32LittleEndian(b);
        int compressed = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(b[36..]);
        // The 12-byte bundle prefix mirrors the two 64-bit sizes. Its header length
        // includes the 8-byte codec/flags pair, the 40-byte seek header and size table.
        if (rawSize < 0 || count != (rawSize + (long)Block - 1) / Block ||
            BinaryPrimitives.ReadInt32LittleEndian(b[8..]) != 48 + 4 * count ||
            BinaryPrimitives.ReadInt64LittleEndian(b[20..]) != rawSize ||
            BinaryPrimitives.ReadInt64LittleEndian(b[28..]) != compressed ||
            BinaryPrimitives.ReadInt32LittleEndian(b[40..]) != Block ||
            compressed < 0 || 60 + count * 4 + (long)compressed != b.Length)
            throw new InvalidDataException("Inconsistent AST bundle size, seek table or EOF.");
        sizes = new int[count];
        long total = 0;
        for (int i = 0; i < count; ++i)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(b[(60 + 4 * i)..]);
            if (size < 2 || size > Block + 2) throw new InvalidDataException($"Invalid AST chunk {i} size.");
            total += sizes[i] = size;
        }
        if (total != compressed) throw new InvalidDataException("AST chunk sizes do not sum to payload length.");
        names.Clear();
        int offset = 0;
        foreach (var h in headers)
        {
            if (string.IsNullOrWhiteSpace(h.Name) || !names.Add(h.Name) || h.Fps == 0 ||
                h.Playback is not ((byte)'l' or (byte)'o' or (byte)'n') || h.BlobOffset != offset ||
                h.TrackCount == 0 || h.BlobSize < 33 * h.TrackCount || h.BlobSize > rawSize - offset)
                throw new InvalidDataException($"Invalid AST clip '{h.Name}' at track offset {offset}.");
            offset += h.BlobSize;
        }
        if (offset != rawSize) throw new InvalidDataException("AST clip table does not cover the track stream.");
        var bases = headers.ToDictionary(h => h.Name, h => h.SecondName, StringComparer.Ordinal);
        foreach (var h in headers)
            ValidateBaseChain(h.Name, h.SecondName, bases);
        file = astBytes.ToArray();
    }

    private static void ValidateBaseChain(string name, string? secondName, Dictionary<string, string?> bases)
    {
        if (secondName == null) return;
        var seen = new HashSet<string>(StringComparer.Ordinal) { name };
        for (string? cur = secondName; cur != null;)
        {
            if (!bases.TryGetValue(cur, out string? next) || !seen.Add(cur))
                throw new InvalidDataException($"Unknown or cyclic AST base clip '{cur}' referenced by '{name}'.");
            cur = next;
        }
    }

    private static byte[] Decode(Bundles2Reader.HybridOodleDecoder decoder, ReadOnlySpan<byte> chunk, int length)
    {
        try
        {
            bool stored = chunk[0] == 0xcc && chunk[1] == 6;
            if (stored && chunk.Length != length + 2) throw new InvalidDataException("Wrong stored block size.");
            var data = stored ? new Kraken().Decompress(chunk, length).ToArray() : decoder.Decompress(chunk, length);
            if (data.Length != length) throw new InvalidDataException("Wrong decoded length.");
            return data;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException($"Cannot decode AST chunk ({Convert.ToHexString(chunk[..2])}). " +
                $"For Leviathan set LOCALEXILE_OOZ_WORKER to Tools/ooz/ooz_worker.mjs. {ex.Message}", ex);
        }
    }

    internal byte[] Decompress()
    {
        using var decoder = new Bundles2Reader.HybridOodleDecoder(worker);
        var data = new byte[rawSize];
        int pos = PayloadOffset, offset = 0;
        foreach (int size in sizes)
        {
            int length = Math.Min(Block, rawSize - offset);
            Decode(decoder, file.AsSpan(pos, size), length).CopyTo(data, offset);
            pos += size;
            offset += length;
        }
        return data;
    }

    private AstAnimationClip ReadClip(int index, byte[] data)
    {
        var h = headers[index];
        int pos = 0;
        var tracks = PoeAstWriter.ReadTracks(data.AsSpan(h.BlobOffset, h.BlobSize), ref pos, h.TrackCount,
            Skeleton.Bones.Count, Skeleton.LightCount, 12, h.Name);
        if (pos != h.BlobSize) throw new InvalidDataException($"Wrong track length for '{h.Name}'.");
        var clip = Skeleton.Animations[index] with { Tracks = tracks };
        ValidateTracks(clip, Skeleton.Bones.Count);
        return clip;
    }

    private static void ValidateTracks(AstAnimationClip clip, int boneCount)
    {
        static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        var seen = new HashSet<int>();
        foreach (var track in clip.Tracks)
        {
            if ((uint)track.BoneIndex >= (uint)boneCount)
                throw new InvalidDataException($"Track bone index {track.BoneIndex} out of range in '{clip.Name}'.");
            if (!seen.Add(track.BoneIndex)) throw new InvalidDataException($"Duplicate bone track in '{clip.Name}'.");
            if (clip.SecondName == null && track.Flags != 1 &&
                track.ScaleKeys.Count + track.RotationKeys.Count + track.TranslationKeys.Count == 0)
                throw new InvalidDataException($"Empty track in '{clip.Name}'.");
            float last;
            foreach (var keys in new[] { track.ScaleKeys, track.TranslationKeys })
            {
                last = 0;
                foreach (var k in keys)
                {
                    if (!float.IsFinite(k.Frame) || k.Frame < last || !Finite(k.Value))
                        throw new InvalidDataException($"Invalid vector key in '{clip.Name}'.");
                    last = k.Frame;
                }
            }
            last = 0;
            foreach (var k in track.RotationKeys)
            {
                float norm = k.Value.LengthSquared();
                if (!float.IsFinite(k.Frame) || k.Frame < last || !float.IsFinite(norm) || norm <= 0)
                    throw new InvalidDataException($"Invalid rotation key in '{clip.Name}'.");
                last = k.Frame;
            }
        }
    }

    public static AstValidationInfo Verify(ReadOnlySpan<byte> astBytes, string? oozWorker = null)
    {
        var rig = new PoeAstV12Patcher(astBytes, oozWorker);
        byte[] data = rig.Decompress();
        for (int i = 0; i < rig.headers.Count; ++i) rig.ReadClip(i, data);
        return new(12, rig.Skeleton.Bones.Count, rig.headers.Count, rig.headers.Select(h => h.Name).ToArray());
    }

    public byte[] ExportRig(string? referenceClip = null)
    {
        int index = headers.FindIndex(h => h.Name == referenceClip);
        if (referenceClip != null && index < 0) throw new InvalidDataException($"Unknown reference clip '{referenceClip}'.");
        if (index < 0) return PoeToGlbExporter.ExportRig(Skeleton with { Animations = [] });

        byte[] data = Decompress();
        var reference = ReadClip(index, data);
        var resolved = PoeToGlbExporter.ResolveTracks(Skeleton, reference, name =>
        {
            int parent = headers.FindIndex(h => h.Name.Equals(name, StringComparison.Ordinal));
            return parent >= 0 ? ReadClip(parent, data) : throw new InvalidDataException($"Unknown base clip '{name}'.");
        });
        return PoeToGlbExporter.ExportRig(Skeleton with { Animations = [resolved] });
    }

    public byte[] Append(IReadOnlyList<AstAnimationClip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        if (clips.Count == 0) return file.ToArray();
        // Only a partial final block shares its uncompressed extent with new tracks.
        // An exactly aligned stream keeps even its last block byte for byte.
        int partial = rawSize % Block;
        int keep = sizes.Length - (partial == 0 ? 0 : 1);
        int unchanged = file.Length - PayloadOffset - (partial == 0 ? 0 : sizes[^1]);
        using var tail = new MemoryStream();
        using var tracks = new BinaryWriter(tail);
        if (partial != 0)
        {
            using var decoder = new Bundles2Reader.HybridOodleDecoder(worker);
            tracks.Write(Decode(decoder, file.AsSpan(PayloadOffset + unchanged), partial));
        }
        using var output = new MemoryStream();
        using var w = new BinaryWriter(output);
        w.Write(file, 0, 3);
        w.Write(checked(headers.Count + clips.Count));
        w.Write(file, 7, bundle - 7);
        var names = headers.Select(h => h.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bases = headers.ToDictionary(h => h.Name, h => h.SecondName, StringComparer.Ordinal);
        foreach (var clip in clips)
        {
            if (!AnimationPatchDocument.Token(clip.Name) ||
                !names.Add(clip.Name) || clip.Tracks.Count is 0 or > 255 || clip.Fps == 0 ||
                clip.Playback is not ((byte)'o' or (byte)'l' or (byte)'n'))
                throw new InvalidDataException($"Invalid or duplicate AST clip '{clip.Name}'.");
            if (clip.SecondName != null && !AnimationPatchDocument.Token(clip.SecondName))
                throw new InvalidDataException($"Invalid base clip name '{clip.SecondName}'.");
            bases.Add(clip.Name, clip.SecondName);
        }
        foreach (var clip in clips) ValidateBaseChain(clip.Name, clip.SecondName, bases);
        foreach (var clip in clips)
        {
            ValidateTracks(clip, Skeleton.Bones.Count);
            int start = checked((int)tail.Length);
            PoeAstWriter.WriteTracks(tracks, clip, Skeleton.Bones.Count, 12);
            w.Write((byte)clip.Tracks.Count);
            w.Write((byte)0);
            w.Write(clip.Fps);
            w.Write(clip.Playback);
            w.Write((byte)0);
            w.Write((byte)clip.Name.Length);
            w.Write((byte)(clip.SecondName?.Length ?? 0));
            w.Write(checked(keep * Block + start));
            w.Write(checked((int)tail.Length - start));
            w.Write(Encoding.ASCII.GetBytes(clip.Name));
            if (clip.SecondName != null) w.Write(Encoding.ASCII.GetBytes(clip.SecondName));
        }
        int length = checked((int)tail.Length);
        int added = 1 + (length - 1) / Block;
        int raw = checked(keep * Block + length);
        int compressed = checked(unchanged + length + added * 2);
        w.Write(raw);
        w.Write(compressed);
        w.Write(48 + 4 * (keep + added));
        w.Write(file, bundle + 12, 8);
        w.Write((long)raw);
        w.Write((long)compressed);
        w.Write(keep + added);
        w.Write(file, bundle + 40, 20 + keep * 4);
        for (int i = 0; i < added; ++i) w.Write(2 + Math.Min(Block, length - i * Block));
        w.Write(file, PayloadOffset, unchanged);
        // 0xcc 0x06 marks an independent stored block. Verify every emitted block even
        // when a hybrid decoder has already switched to the worker for stock chunks.
        var kraken = new Kraken();
        for (int i = 0; i < added; ++i)
        {
            int n = Math.Min(Block, length - i * Block);
            var bytes = tail.GetBuffer().AsSpan(i * Block, n);
            int start = (int)output.Position;
            w.Write((ushort)0x06cc);
            w.Write(bytes);
            if (!kraken.Decompress(output.GetBuffer().AsSpan(start, n + 2), n).Span.SequenceEqual(bytes))
                throw new InvalidDataException($"Stored Oodle chunk {keep + i} failed round trip.");
        }
        return output.ToArray();
    }
}
