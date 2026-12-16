using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;
using OozSharp;
using OozSharp.Exceptions;

namespace LocalExile.Client.AssetPipeline.Mesh;

public sealed record SpinFloatClipSpec(
    string Name,
    byte Fps,
    byte Playback,
    int TotalFrames,
    int Revolutions,
    float HoverHeight,
    float BobAmplitude,
    int BobCycles);

public sealed record AstValidationInfo(
    byte Version,
    int BoneCount,
    int AnimationCount,
    IReadOnlyList<string> AnimationNames);

/// <summary>
/// A single bone in a Path of Exile <c>.ast</c> skeleton hierarchy.
/// <see cref="BindPoseLocalMatrix"/> is the bone's local bind-pose transform in parent space
/// (DirectX / <see cref="Matrix4x4"/> row-vector layout <c>S * R * T</c>, verified against stock 3.29.3d <c>.ast</c> rigs).
/// </summary>
public sealed record AstBone(
    string Name,
    int ParentIndex,
    Matrix4x4 BindPoseLocalMatrix,
    byte Flags = 0);

public readonly record struct AstVec3Keyframe(float Frame, Vector3 Value);

public readonly record struct AstQuatKeyframe(float Frame, Quaternion Value);

public sealed record AstBoneTrack(
    int BoneIndex,
    IReadOnlyList<AstVec3Keyframe> ScaleKeys,
    IReadOnlyList<AstQuatKeyframe> RotationKeys,
    IReadOnlyList<AstVec3Keyframe> TranslationKeys,
    byte TrackKind = 0)
{
    public uint Flags { get; init; }
}

public sealed record AstAnimationClip(
    string Name,
    byte Fps,
    byte Playback,
    IReadOnlyList<AstBoneTrack> Tracks,
    float? DurationSeconds = null)
{
    public string? SecondName { get; init; }

    /// <summary>The clip's timed <c>.amd</c> events (for example <c>contact</c>), written by <see cref="PoeAstWriter.BuildAmd(IReadOnlyList{AstAnimationClip})"/>.</summary>
    public IReadOnlyList<AmdClipEvent> Events { get; init; } = [];
}

/// <summary>
/// One timed event of an <c>.amd</c> clip, written the way stock files hold it: the quoted name, the time in
/// milliseconds from the clip start, and a position <c>x y z</c> in the rig's space (stock <c>contact</c> events hold
/// the hit point; events without a place, such as <c>remove_collidability</c>, hold <c>0 0 0</c>). The layout (event
/// count, then per event the name, time and position, before the remaining per-clip fields) is the one stock
/// <c>version 5</c> files use, for example <c>Art/Particles/monster_particles/league_deepwater/octopusparasite/mb/lightning_vomit/rig.amd</c>.
/// Events are written in the order given; stock files do not always sort them by time.
/// </summary>
public sealed record AmdClipEvent(string Name, int Ms, Vector3 Position);

public sealed record AstSkeleton(
    byte Version,
    IReadOnlyList<AstBone> Bones,
    IReadOnlyList<AstAnimationClip> Animations,
    byte HeaderUnknown = 0,
    int LightCount = 0);

/// <summary>
/// Reads, writes, inspects, and validates Path of Exile 3.29.3d <c>.ast</c> skeletons (multi-bone hierarchical v7
/// uncompressed inline bone tracks — verified directly in <c>Game.exe</c> <c>0x142bf8090</c>, <c>0x142bf7a70</c>,
/// <c>0x142bf7350</c> to bypass Oodle compression — plus stock v8..v12 binary reader/inspector)
/// and matching BOM-less UTF-16LE CRLF <c>.amd</c> version 5 animation metadata files.
/// </summary>
public static class PoeAstWriter
{
    public const byte AstVersion = 7;
    private static readonly Encoding Utf16LeNoBom = new UnicodeEncoding(bigEndian: false, byteOrderMark: false);

    /// <summary>
    /// Default Maxwell spinning + floating clips (<c>happy</c>, <c>idle</c>, <c>run</c>).
    /// Note: PoE game axes use +Z DOWN, so negative Z translation lifts the pet above the ground.
    /// </summary>
    public static IReadOnlyList<SpinFloatClipSpec> DefaultSpinFloatClips { get; } =
    [
        new("happy", Fps: 30, Playback: (byte)'o', TotalFrames: 45, Revolutions: 2, HoverHeight: 34f, BobAmplitude: 14f, BobCycles: 1),
        new("idle", Fps: 30, Playback: (byte)'l', TotalFrames: 90, Revolutions: 1, HoverHeight: 28f, BobAmplitude: 10f, BobCycles: 1),
        new("run", Fps: 30, Playback: (byte)'l', TotalFrames: 60, Revolutions: 1, HoverHeight: 32f, BobAmplitude: 12f, BobCycles: 1),
    ];

    /// <summary>
    /// Builds a 1-bone (<c>"root"</c>) <c>.ast</c> v7 binary skeleton with smooth 360° Z-spin + sinusoidal floating hover keyframes.
    /// Preserved 100% backward-compatible with the Maxwell Pet pipeline.
    /// </summary>
    public static byte[] BuildSpinFloatAst(IReadOnlyList<SpinFloatClipSpec>? clips = null, string rootBoneName = "root")
    {
        clips ??= DefaultSpinFloatClips;
        if (clips.Count == 0)
        {
            throw new ArgumentException("AST must contain at least one animation clip.", nameof(clips));
        }

        byte[] boneNameBytes = Encoding.ASCII.GetBytes(rootBoneName);
        if (boneNameBytes.Length is 0 or > 255)
        {
            throw new ArgumentException("Root bone name must be 1..255 ASCII bytes.", nameof(rootBoneName));
        }

        AstBone[] bones = [new AstBone(rootBoneName, ParentIndex: -1, Matrix4x4.Identity)];
        var astClips = new List<AstAnimationClip>(clips.Count);

        foreach (SpinFloatClipSpec clip in clips)
        {
            int rotSteps = Math.Max(4, clip.Revolutions * 12);
            int transSteps = Math.Max(8, clip.BobCycles * 16);

            var scaleKeys = new AstVec3Keyframe[]
            {
                new(0f, Vector3.One),
                new(clip.TotalFrames, Vector3.One),
            };

            var rotKeys = new AstQuatKeyframe[rotSteps + 1];
            for (int i = 0; i <= rotSteps; i++)
            {
                float u = (float)i / rotSteps;
                float frame = u * clip.TotalFrames;
                float angle = u * clip.Revolutions * MathF.Tau;
                float half = angle * 0.5f;
                rotKeys[i] = new AstQuatKeyframe(frame, new Quaternion(0f, 0f, MathF.Sin(half), MathF.Cos(half)));
            }

            var transKeys = new AstVec3Keyframe[transSteps + 1];
            for (int i = 0; i <= transSteps; i++)
            {
                float u = (float)i / transSteps;
                float frame = u * clip.TotalFrames;
                float z = -clip.HoverHeight - (clip.BobAmplitude * MathF.Sin(u * clip.BobCycles * MathF.Tau));
                transKeys[i] = new AstVec3Keyframe(frame, new Vector3(0f, 0f, z));
            }

            astClips.Add(new AstAnimationClip(
                clip.Name,
                clip.Fps,
                clip.Playback,
                [new AstBoneTrack(0, scaleKeys, rotKeys, transKeys)],
                DurationSeconds: (float)clip.TotalFrames / Math.Max((byte)1, clip.Fps)));
        }

        return WriteV7(bones, astClips);
    }

    /// <summary>
    /// Writes a multi-bone hierarchical <c>.ast</c> version 7 skeleton with arbitrary bone tree and multi-clip keyframe tracks.
    /// </summary>
    public static byte[] WriteV7(AstSkeleton skeleton)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        return WriteV7(skeleton.Bones, skeleton.Animations);
    }

    /// <summary>
    /// Writes a multi-bone hierarchical <c>.ast</c> version 7 skeleton with arbitrary bone tree and multi-clip keyframe tracks.
    /// </summary>
    public static byte[] WriteV7(IReadOnlyList<AstBone> bones, IReadOnlyList<AstAnimationClip> animations)
    {
        ArgumentNullException.ThrowIfNull(bones);
        ArgumentNullException.ThrowIfNull(animations);

        if (bones.Count is 0 or > 254)
        {
            throw new ArgumentException($"AST bone count must be 1..254 (got {bones.Count}).", nameof(bones));
        }

        if (animations.Count == 0)
        {
            throw new ArgumentException("AST must contain at least one animation clip.", nameof(animations));
        }

        // Convert ParentIndex forest into PoE's Left-Child Right-Sibling (LCRS) byte pointers (0xFF = none).
        (byte[] siblings, byte[] children) = BuildLcrsPointers(bones);

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        // Header (8 bytes): version(1)=7, bone_count(1), unk(1)=0, anim_count(4), light_count(1)=0
        bw.Write(AstVersion);
        bw.Write((byte)bones.Count);
        bw.Write((byte)0);
        bw.Write((uint)animations.Count);
        bw.Write((byte)0);

        // Bones (v7: sibling(1), child(1), matrix[16](64), nameLen(1), name[nameLen]) -> 67 + nameLen bytes each
        for (int b = 0; b < bones.Count; b++)
        {
            AstBone bone = bones[b];
            byte[] boneNameBytes = Encoding.ASCII.GetBytes(bone.Name);
            if (boneNameBytes.Length is 0 or > 255)
            {
                throw new ArgumentException($"Bone[{b}] name '{bone.Name}' must be 1..255 ASCII bytes.", nameof(bones));
            }

            bw.Write(siblings[b]);
            bw.Write(children[b]);
            WriteMatrix4x4(bw, bone.BindPoseLocalMatrix);
            bw.Write((byte)boneNameBytes.Length);
            bw.Write(boneNameBytes);
        }

        // Animations (v7: 5-byte anim header + ASCII name + inline bone tracks, ZERO Oodle!)
        foreach (AstAnimationClip clip in animations)
        {
            byte[] animNameBytes = Encoding.ASCII.GetBytes(clip.Name);
            if (animNameBytes.Length is 0 or > 255)
            {
                throw new ArgumentException($"Animation name '{clip.Name}' must be 1..255 ASCII bytes.", nameof(animations));
            }

            if (clip.Fps == 0)
            {
                throw new ArgumentException($"Animation '{clip.Name}' FPS must be > 0.", nameof(animations));
            }

            if (clip.Playback is not ((byte)'l' or (byte)'n' or (byte)'o'))
            {
                throw new ArgumentException($"Animation '{clip.Name}' playback must be 'l', 'o', or 'n' (got 0x{clip.Playback:X2}).", nameof(animations));
            }

            if (clip.Tracks.Count > byte.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(animations), $"Animation '{clip.Name}' track count {clip.Tracks.Count} exceeds 255.");
            }

            // 5-byte anim header (0x142bf7ac7): trackCount(1), unk(1), fps(1), playback(1), nameLen(1)
            bw.Write((byte)clip.Tracks.Count);
            bw.Write((byte)0);
            bw.Write(clip.Fps);
            bw.Write(clip.Playback);
            bw.Write((byte)animNameBytes.Length);
            bw.Write(animNameBytes);

            WriteTracks(bw, clip, bones.Count, AstVersion);
        }

        bw.Flush();
        return ms.ToArray();
    }

    internal static void WriteTracks(BinaryWriter bw, AstAnimationClip clip, int boneCount, byte version)
    {
        foreach (AstBoneTrack track in clip.Tracks)
        {
            if ((uint)track.BoneIndex >= (uint)boneCount)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(clip),
                    $"Animation '{clip.Name}' track bone index {track.BoneIndex} out of range [0..{boneCount - 1}].");
            }

            // v10+ adds a flags word after the six key counts.
            // kind(1), boneIndex(4), 6 x keyCount(4)
            bw.Write(track.TrackKind);
            bw.Write((uint)track.BoneIndex);
            bw.Write((uint)track.ScaleKeys.Count);
            bw.Write((uint)track.RotationKeys.Count);
            bw.Write((uint)track.TranslationKeys.Count);
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(0u);

            if (version >= 10) bw.Write(track.Flags);

            foreach (AstVec3Keyframe sk in track.ScaleKeys)
            {
                WriteVec3Key(bw, sk.Frame, sk.Value);
            }

            foreach (AstQuatKeyframe rk in track.RotationKeys)
            {
                WriteQuatKey(bw, rk.Frame, rk.Value.X, rk.Value.Y, rk.Value.Z, rk.Value.W);
            }

            foreach (AstVec3Keyframe tk in track.TranslationKeys)
            {
                WriteVec3Key(bw, tk.Frame, tk.Value);
            }
        }
    }

    /// <summary>
    /// Computes world-space bind matrices (<c>World[i] = Local[i] * World[parent]</c>) from a bone hierarchy.
    /// </summary>
    public static Matrix4x4[] ComputeWorldBindMatrices(IReadOnlyList<AstBone> bones)
    {
        ArgumentNullException.ThrowIfNull(bones);
        Matrix4x4[] world = new Matrix4x4[bones.Count];
        bool[] computed = new bool[bones.Count];

        Matrix4x4 Resolve(int index, int depth)
        {
            if (depth > bones.Count)
            {
                throw new InvalidDataException($"Cycle detected in AST bone hierarchy at bone {index}.");
            }

            if (computed[index])
            {
                return world[index];
            }

            AstBone bone = bones[index];
            Matrix4x4 m = bone.ParentIndex >= 0
                ? bone.BindPoseLocalMatrix * Resolve(bone.ParentIndex, depth + 1)
                : bone.BindPoseLocalMatrix;
            world[index] = m;
            computed[index] = true;
            return m;
        }

        for (int i = 0; i < bones.Count; i++)
        {
            Resolve(i, 0);
        }

        return world;
    }

    /// <summary>
    /// Computes inverse bind matrices (<c>Inverse(WorldBind[i])</c>) for skinning verification.
    /// </summary>
    public static Matrix4x4[] ComputeInverseBindMatrices(IReadOnlyList<AstBone> bones)
    {
        Matrix4x4[] worlds = ComputeWorldBindMatrices(bones);
        Matrix4x4[] inv = new Matrix4x4[worlds.Length];
        for (int i = 0; i < worlds.Length; i++)
        {
            inv[i] = Matrix4x4.Invert(worlds[i], out Matrix4x4 m) ? m : Matrix4x4.Identity;
        }

        return inv;
    }

    /// <summary>
    /// Constructs <see cref="AstBone"/> local bind-pose matrices from inverse bind matrices and parent indices:
    /// <c>World[i] = Inverse(InvBind[i])</c>, <c>Local[i] = World[i] * InvBind[parent]</c>.
    /// </summary>
    public static AstBone[] BuildBonesFromInverseBindMatrices(
        IReadOnlyList<string> names,
        IReadOnlyList<int> parentIndices,
        IReadOnlyList<Matrix4x4> inverseBindMatrices)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(parentIndices);
        ArgumentNullException.ThrowIfNull(inverseBindMatrices);
        if (names.Count != parentIndices.Count || names.Count != inverseBindMatrices.Count)
        {
            throw new ArgumentException("Bone names, parent indices, and inverse bind matrices must have equal length.");
        }

        var worldBind = new Matrix4x4[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            worldBind[i] = Matrix4x4.Invert(inverseBindMatrices[i], out Matrix4x4 w) ? w : Matrix4x4.Identity;
        }

        var bones = new AstBone[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            int p = parentIndices[i];
            Matrix4x4 local = p >= 0 ? worldBind[i] * inverseBindMatrices[p] : worldBind[i];
            bones[i] = new AstBone(names[i], p, local);
        }

        return bones;
    }

    /// <summary>
    /// Builds a matching <c>.amd</c> version 5 animation metadata file (BOM-less UTF-16LE CRLF, matching stock <c>rig.amd</c>).
    /// </summary>
    public static byte[] BuildAmd(IReadOnlyList<SpinFloatClipSpec>? clips = null)
    {
        clips ??= DefaultSpinFloatClips;
        var entries = clips.Select(c => (
            c.Name,
            c.Playback,
            DurationMs: (int)MathF.Round((float)c.TotalFrames / Math.Max((byte)1, c.Fps) * 1000f),
            Events: (IReadOnlyList<AmdClipEvent>)[])).ToList();
        return BuildAmdCore(entries);
    }

    /// <summary>
    /// Builds a matching <c>.amd</c> version 5 animation metadata file (BOM-less UTF-16LE CRLF) from multi-bone <see cref="AstAnimationClip"/> definitions.
    /// </summary>
    public static byte[] BuildAmd(IReadOnlyList<AstAnimationClip> clips)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var entries = new List<(string Name, byte Playback, int DurationMs, IReadOnlyList<AmdClipEvent> Events)>(clips.Count);
        foreach (AstAnimationClip clip in clips)
        {
            float durationSec;
            if (clip.DurationSeconds.HasValue && clip.DurationSeconds.Value > 0f)
            {
                durationSec = clip.DurationSeconds.Value;
            }
            else
            {
                float maxFrame = 0f;
                foreach (AstBoneTrack t in clip.Tracks)
                {
                    if (t.ScaleKeys.Count > 0) maxFrame = MathF.Max(maxFrame, t.ScaleKeys[^1].Frame);
                    if (t.RotationKeys.Count > 0) maxFrame = MathF.Max(maxFrame, t.RotationKeys[^1].Frame);
                    if (t.TranslationKeys.Count > 0) maxFrame = MathF.Max(maxFrame, t.TranslationKeys[^1].Frame);
                }

                durationSec = maxFrame / Math.Max((byte)1, clip.Fps);
            }

            int durationMs = Math.Max(1, (int)MathF.Round(durationSec * 1000f));
            entries.Add((clip.Name, clip.Playback, durationMs, clip.Events ?? []));
        }

        return BuildAmdCore(entries);
    }

    /// <summary>
    /// Round-trip parses and validates a version 7 <c>.ast</c> file against <c>Game.exe</c>'s exact byte consumption rules.
    /// </summary>
    public static AstValidationInfo ValidateV7(ReadOnlySpan<byte> astBytes)
    {
        if (astBytes.Length < 8)
        {
            throw new InvalidDataException($"AST file too short ({astBytes.Length} bytes).");
        }

        if (astBytes[0] != AstVersion)
        {
            throw new InvalidDataException($"Expected AST v{AstVersion}, got v{astBytes[0]}.");
        }

        AstSkeleton skeleton = Read(astBytes);
        return new AstValidationInfo(
            skeleton.Version,
            skeleton.Bones.Count,
            skeleton.Animations.Count,
            [.. skeleton.Animations.Select(a => a.Name)]);
    }

    /// <summary>
    /// Full binary reader for PoE 3.29.3d <c>.ast</c> skeletons.
    /// Supports v7 (inline uncompressed tracks, exact round-trip) as well as stock v8..v12
    /// (extended bone flags, Oodle-bundled animation track blobs decompressed via Kraken or an optional custom decompressor).
    /// When v8+ tracks exist but cannot be decoded (e.g. Leviathan chunks without <paramref name="oodleDecompressor"/>),
    /// throws <see cref="InvalidDataException"/> instead of returning clips without tracks.
    /// Pass <paramref name="skipTracks"/> to skip decompressing v8+ track bundles and read only bones and animation headers
    /// (v7 tracks are inline and always read).
    /// </summary>
    public static AstSkeleton Read(
        ReadOnlySpan<byte> astBytes,
        Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor = null,
        bool skipTracks = false) =>
        ReadCore(astBytes, oodleDecompressor, skipTracks, out _, out _);

    internal readonly record struct ClipHeader(string Name, string? SecondName, int TrackCount, byte Fps, byte Playback, int BlobOffset, int BlobSize);

    internal static AstSkeleton ReadCore(ReadOnlySpan<byte> astBytes,
        Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor, bool skipTracks,
        out int bundleOffset, out List<ClipHeader> animMetas, bool strict = false)
    {
        bundleOffset = 0;
        animMetas = [];
        if (astBytes.Length < 8)
        {
            throw new InvalidDataException($"AST file too short ({astBytes.Length} bytes).");
        }

        byte version = astBytes[0];
        if (version is < 7 or > 12)
        {
            throw new InvalidDataException($"Unsupported AST version v{version} (supported: v7..v12).");
        }

        int boneCount = astBytes[1];
        byte headerUnk = astBytes[2];
        if (boneCount < 1)
        {
            throw new InvalidDataException("AST must have at least 1 bone.");
        }

        int animCount = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(astBytes.Slice(3, 4)));
        int lightCount = astBytes[7];
        int pos = 8;

        byte[] siblings = new byte[boneCount];
        byte[] children = new byte[boneCount];
        Matrix4x4[] matrices = new Matrix4x4[boneCount];
        string[] boneNames = new string[boneCount];
        byte[] boneFlags = new byte[boneCount];

        int boneHeaderSize = version >= 8 ? 68 : 67;
        for (int b = 0; b < boneCount; b++)
        {
            if (pos + boneHeaderSize > astBytes.Length)
            {
                throw new InvalidDataException($"AST truncated in bone {b}.");
            }

            siblings[b] = astBytes[pos];
            children[b] = astBytes[pos + 1];
            matrices[b] = ReadMatrix4x4(astBytes.Slice(pos + 2, 64));
            byte nameLen = astBytes[pos + 66];
            if (version >= 8)
            {
                boneFlags[b] = astBytes[pos + 67];
            }

            pos += boneHeaderSize;
            if (pos + nameLen > astBytes.Length)
            {
                throw new InvalidDataException($"AST truncated in bone {b} name.");
            }

            boneNames[b] = Encoding.ASCII.GetString(astBytes.Slice(pos, nameLen));
            pos += nameLen;
        }

        int[] parentIndices = ReconstructParentIndices(siblings, children, strict);
        var bones = new AstBone[boneCount];
        for (int b = 0; b < boneCount; b++)
        {
            bones[b] = new AstBone(boneNames[b], parentIndices[b], matrices[b], boneFlags[b]);
        }

        for (int l = 0; l < lightCount; l++)
        {
            if (pos >= astBytes.Length)
            {
                throw new InvalidDataException($"AST truncated in light {l}.");
            }

            byte nameLen = astBytes[pos];
            // Light record = name length byte + fixed data + name. Stock files: the name starts at +56 in v8 and at +60 in v9..v12
            // (checked on ~140 stock .ast with lights).
            pos += (version >= 9 ? 60 : 0x38) + nameLen;
            if (pos > astBytes.Length)
            {
                throw new InvalidDataException($"AST truncated in light {l} payload.");
            }
        }

        if (animCount > (astBytes.Length - pos) / 5) throw new InvalidDataException("Truncated AST clip table.");
        var animations = new List<AstAnimationClip>(animCount);
        if (version == 7)
        {
            for (int a = 0; a < animCount; a++)
            {
                if (pos + 5 > astBytes.Length)
                {
                    throw new InvalidDataException($"AST truncated in animation {a} header.");
                }

                int trackCount = astBytes[pos];
                byte fps = astBytes[pos + 2];
                byte playback = astBytes[pos + 3];
                int nameLen = astBytes[pos + 4];
                pos += 5;

                if (fps == 0 || (playback != (byte)'l' && playback != (byte)'n' && playback != (byte)'o'))
                {
                    throw new InvalidDataException($"Invalid animation {a} header (fps={fps}, playback=0x{playback:X2}).");
                }

                if (pos + nameLen > astBytes.Length)
                {
                    throw new InvalidDataException($"AST truncated in animation {a} name.");
                }

                string name = Encoding.ASCII.GetString(astBytes.Slice(pos, nameLen));
                pos += nameLen;

                List<AstBoneTrack> tracks = ReadTracks(astBytes, ref pos, trackCount, boneCount, lightCount, version, name);
                animations.Add(new AstAnimationClip(name, fps, playback, tracks));
            }

            if (pos != astBytes.Length)
            {
                throw new InvalidDataException($"AST trailing bytes mismatch: consumed {pos} of {astBytes.Length} bytes.");
            }
        }
        else
        {
            // v8..v12: animation headers precede a single Oodle-compressed PoE bundle containing all track blobs.
            animMetas.Capacity = animCount;
            for (int a = 0; a < animCount; a++)
            {
                int trackCount;
                byte fps;
                byte playback;
                int nameLen;
                int secondNameLen = 0;
                int blobOffset;
                int blobSize;

                if (version <= 9)
                {
                    if (pos + 13 > astBytes.Length)
                    {
                        throw new InvalidDataException($"AST v{version} truncated in animation {a} header.");
                    }

                    trackCount = astBytes[pos];
                    fps = astBytes[pos + 2];
                    playback = astBytes[pos + 3];
                    nameLen = astBytes[pos + 4];
                    blobOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(astBytes.Slice(pos + 5, 4)));
                    blobSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(astBytes.Slice(pos + 9, 4)));
                    pos += 13;
                }
                else
                {
                    if (pos + 15 > astBytes.Length)
                    {
                        throw new InvalidDataException($"AST v{version} truncated in animation {a} header.");
                    }

                    trackCount = astBytes[pos];
                    fps = astBytes[pos + 2];
                    playback = astBytes[pos + 3];
                    nameLen = astBytes[pos + 5];
                    // Byte 6 is the length of a second name that follows the clip name (the clip it is based on,
                    // e.g. "hit_reaction_bwd_01" + "hit_reaction"). Byte 4 is not a reliable flag for it (stock files have 124 with no second name).
                    secondNameLen = astBytes[pos + 6];

                    blobOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(astBytes.Slice(pos + 7, 4)));
                    blobSize = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(astBytes.Slice(pos + 11, 4)));
                    pos += 15;
                }

                if (pos + nameLen + secondNameLen > astBytes.Length)
                {
                    throw new InvalidDataException($"AST v{version} truncated in animation {a} name.");
                }

                string name = Encoding.ASCII.GetString(astBytes.Slice(pos, nameLen));
                string? secondName = secondNameLen == 0 ? null : Encoding.ASCII.GetString(astBytes.Slice(pos + nameLen, secondNameLen));
                pos += nameLen + secondNameLen;
                animMetas.Add(new(name, secondName, trackCount, fps, playback, blobOffset, blobSize));
            }

            bundleOffset = pos;
            bool decodeTracks = !skipTracks && animMetas.Exists(m => m.TrackCount > 0);
            byte[]? decompressedBlob = decodeTracks ? DecompressAstBundle(astBytes[pos..], oodleDecompressor, version) : null;
            foreach (var meta in animMetas)
            {
                List<AstBoneTrack> tracks = [];
                if (decompressedBlob is not null && meta.TrackCount > 0)
                {
                    if ((long)meta.BlobOffset + meta.BlobSize > decompressedBlob.Length)
                    {
                        throw new InvalidDataException(
                            $"AST v{version} animation '{meta.Name}' track blob [{meta.BlobOffset}..+{meta.BlobSize}) is outside the decoded bundle ({decompressedBlob.Length} bytes).");
                    }

                    int localPos = 0;
                    ReadOnlySpan<byte> slice = decompressedBlob.AsSpan(meta.BlobOffset, meta.BlobSize);
                    tracks = ReadTracks(slice, ref localPos, meta.TrackCount, boneCount, lightCount, version, meta.Name);
                    if (localPos != meta.BlobSize)
                    {
                        throw new InvalidDataException(
                            $"AST v{version} animation '{meta.Name}' consumed {localPos} of {meta.BlobSize} track blob bytes.");
                    }
                }

                animations.Add(new AstAnimationClip(meta.Name, meta.Fps, meta.Playback, tracks) { SecondName = meta.SecondName });
            }
        }

        return new AstSkeleton(version, bones, animations, headerUnk, lightCount);
    }

    /// <summary>
    /// Inspects any PoE 3.29.3d <c>.ast</c> file (v7..v12) and returns summary metadata.
    /// </summary>
    public static AstValidationInfo Inspect(ReadOnlySpan<byte> astBytes)
    {
        AstSkeleton skeleton = Read(astBytes, skipTracks: true);
        return new AstValidationInfo(
            skeleton.Version,
            skeleton.Bones.Count,
            skeleton.Animations.Count,
            [.. skeleton.Animations.Select(a => a.Name)]);
    }

    internal static List<AstBoneTrack> ReadTracks(
        ReadOnlySpan<byte> data,
        ref int pos,
        int trackCount,
        int boneCount,
        int lightCount,
        byte version,
        string animName)
    {
        int headerBytes = version <= 9 ? 29 : 33;
        var tracks = new List<AstBoneTrack>(trackCount);

        for (int t = 0; t < trackCount; t++)
        {
            if (pos + headerBytes > data.Length)
            {
                throw new InvalidDataException($"AST truncated in animation '{animName}' track {t} header.");
            }

            byte kind = data[pos];
            uint boneIdx = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 1, 4));
            if (boneIdx >= (uint)boneCount)
            {
                // Seen in stock files with lights (e.g. a light_attachment rig): indices past the bones animate lights.
                if (boneIdx < (uint)(boneCount + lightCount))
                {
                    throw new NotSupportedException(
                        $"AST animation '{animName}' animates light {boneIdx - boneCount} (track index {boneIdx}); light animation tracks are not supported.");
                }

                throw new InvalidDataException($"Track bone index {boneIdx} out of range (boneCount={boneCount}).");
            }

            uint c0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 5, 4));
            uint c1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 9, 4));
            uint c2 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 13, 4));
            uint c3 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 17, 4));
            uint c4 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 21, 4));
            uint c5 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 25, 4));
            // Note: v10+ track headers include an extra 4-byte field at offset +29 (track flags, not a keyframe array count).
            uint flags = version >= 10 ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 29, 4)) : 0;
            pos += headerBytes;

            long trackDataBytes = 16L * (c0 + (long)c2 + c3 + c5) + 20L * (c1 + (long)c4);
            if (pos + trackDataBytes > data.Length)
            {
                throw new InvalidDataException($"AST truncated in animation '{animName}' track {t} keyframes.");
            }

            var scaleKeys = new AstVec3Keyframe[c0];
            for (int i = 0; i < scaleKeys.Length; i++)
            {
                scaleKeys[i] = ReadVec3Key(data.Slice(pos, 16));
                pos += 16;
            }

            var rotKeys = new AstQuatKeyframe[c1];
            for (int i = 0; i < rotKeys.Length; i++)
            {
                rotKeys[i] = ReadQuatKey(data.Slice(pos, 20));
                pos += 20;
            }

            var transKeys = new AstVec3Keyframe[c2];
            for (int i = 0; i < transKeys.Length; i++)
            {
                transKeys[i] = ReadVec3Key(data.Slice(pos, 16));
                pos += 16;
            }

            pos += checked((int)((c3 * 16u) + (c4 * 20u) + (c5 * 16u)));
            tracks.Add(new AstBoneTrack(checked((int)boneIdx), scaleKeys, rotKeys, transKeys, kind) { Flags = flags });
        }

        return tracks;
    }

    private const string TracksNotDecodedKey = "LocalExile.AstTracksNotDecoded";

    /// <summary>
    /// True when <paramref name="ex"/> says the v8+ animation track bundle could not be decompressed;
    /// <paramref name="decoderMissing"/> is true when only the built-in Kraken decoder was tried, so an Oodle
    /// decompressor may succeed. (<see cref="InvalidDataException"/> is sealed, so the marker lives in Data.)
    /// </summary>
    public static bool IsTracksNotDecoded(Exception ex, out bool decoderMissing)
    {
        ArgumentNullException.ThrowIfNull(ex);
        if (ex is not InvalidDataException || !ex.Data.Contains(TracksNotDecodedKey))
        {
            decoderMissing = false;
            return false;
        }

        decoderMissing = ex.Data[TracksNotDecodedKey] is true;
        return true;
    }

    private static InvalidDataException TracksNotDecoded(bool decoderMissing, string message, Exception? inner = null)
    {
        var ex = new InvalidDataException(message, inner);
        ex.Data[TracksNotDecodedKey] = decoderMissing;
        return ex;
    }

    private static byte[] DecompressAstBundle(
        ReadOnlySpan<byte> bundle,
        Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor,
        byte version)
    {
        string prefix = $"AST v{version} animation tracks could not be decoded";
        if (bundle.Length < 64)
        {
            throw TracksNotDecoded(decoderMissing: false, $"{prefix}: track bundle is {bundle.Length} bytes (need at least 64).");
        }

        int decompressedSize = BinaryPrimitives.ReadInt32LittleEndian(bundle[..4]);
        int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(36, 4));
        int granularity = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(40, 4));
        if (decompressedSize <= 0 || chunkCount <= 0 || granularity <= 0 ||
            60 + ((long)chunkCount * 4) > bundle.Length ||
            (long)(chunkCount - 1) * granularity >= decompressedSize ||
            (long)chunkCount * granularity < decompressedSize)
        {
            throw TracksNotDecoded(
                decoderMissing: false,
                $"{prefix}: bad bundle header (size={decompressedSize}, chunks={chunkCount}, granularity={granularity}).");
        }

        int chunkBegin = 60 + (chunkCount * 4);
        long expectedChunkCursor = chunkBegin;
        for (int idx = 0; idx < chunkCount; idx++)
        {
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(60 + (idx * 4), 4));
            if (chunkSize < 0 || expectedChunkCursor + chunkSize > bundle.Length)
            {
                throw TracksNotDecoded(decoderMissing: false, $"{prefix}: chunk {idx} is out of range.");
            }

            expectedChunkCursor += chunkSize;
        }

        byte[] output = new byte[decompressedSize];
        int decompOffset = 0;
        Kraken? kraken = oodleDecompressor is null ? new Kraken() : null;

        for (int idx = 0; idx < chunkCount; idx++)
        {
            int chunkSize = BinaryPrimitives.ReadInt32LittleEndian(bundle.Slice(60 + (idx * 4), 4));
            int decompChunkSize = idx == chunkCount - 1 ? decompressedSize - decompOffset : granularity;
            if (chunkSize < 0 || (long)chunkBegin + chunkSize > bundle.Length || decompChunkSize < 0 || (long)decompOffset + decompChunkSize > output.Length)
            {
                throw TracksNotDecoded(decoderMissing: false, $"{prefix}: chunk {idx} is out of range.");
            }

            ReadOnlySpan<byte> comp = bundle.Slice(chunkBegin, chunkSize);
            if (chunkSize == decompChunkSize)
            {
                comp.CopyTo(output.AsSpan(decompOffset, decompChunkSize));
            }
            else
            {
                byte[] raw;
                try
                {
                    raw = oodleDecompressor is not null
                        ? oodleDecompressor(comp.ToArray(), decompChunkSize)
                        : kraken!.Decompress(comp, decompChunkSize).ToArray();
                }
                catch (Exception ex) when (ex is DecoderException or ArgumentException or IndexOutOfRangeException or InvalidDataException or InvalidOperationException or IOException or NotImplementedException or NotSupportedException)
                {
                    string hint = oodleDecompressor is null
                        ? " The built-in Kraken decoder cannot decode Selkie/Leviathan chunks; pass an Oodle decompressor (AssetPipeline CLI: --ooz <ooz_worker.mjs>)."
                        : string.Empty;
                    throw TracksNotDecoded(oodleDecompressor is null, $"{prefix}: chunk {idx}: {ex.Message.TrimEnd('.')}.{hint}", ex);
                }

                if (raw.Length < decompChunkSize)
                {
                    throw TracksNotDecoded(decoderMissing: false, $"{prefix}: chunk {idx} decoded to {raw.Length} bytes, expected {decompChunkSize}.");
                }

                raw.AsSpan(0, decompChunkSize).CopyTo(output.AsSpan(decompOffset, decompChunkSize));
            }

            decompOffset += decompChunkSize;
            chunkBegin += chunkSize;
        }

        return output;
    }

    private static (byte[] Siblings, byte[] Children) BuildLcrsPointers(IReadOnlyList<AstBone> bones)
    {
        int n = bones.Count;
        byte[] siblings = new byte[n];
        byte[] children = new byte[n];
        Array.Fill(siblings, (byte)0xFF);
        Array.Fill(children, (byte)0xFF);

        var roots = new List<int>();
        var childLists = new List<int>[n];
        for (int i = 0; i < n; i++)
        {
            childLists[i] = [];
        }

        for (int i = 0; i < n; i++)
        {
            int parent = bones[i].ParentIndex;
            if (parent < 0)
            {
                roots.Add(i);
            }
            else if (parent >= n || parent == i)
            {
                throw new ArgumentException($"Bone[{i}] '{bones[i].Name}' has invalid parent index {parent}.", nameof(bones));
            }
            else
            {
                childLists[parent].Add(i);
            }
        }

        if (roots.Count == 0)
        {
            throw new ArgumentException("AST skeleton must have at least one root bone (ParentIndex == -1).", nameof(bones));
        }

        if (roots[0] != 0)
        {
            throw new ArgumentException("AST bone 0 must be a root bone (ParentIndex == -1).", nameof(bones));
        }

        for (int i = 0; i + 1 < roots.Count; i++)
        {
            siblings[roots[i]] = (byte)roots[i + 1];
        }

        for (int p = 0; p < n; p++)
        {
            List<int> ch = childLists[p];
            if (ch.Count == 0)
            {
                continue;
            }

            children[p] = (byte)ch[0];
            for (int i = 0; i + 1 < ch.Count; i++)
            {
                siblings[ch[i]] = (byte)ch[i + 1];
            }
        }

        // Verify no disconnected cycle exists (every bone must be reachable from bone 0).
        int[] verifiedParents = ReconstructParentIndices(siblings, children);
        for (int i = 0; i < n; i++)
        {
            if (verifiedParents[i] != bones[i].ParentIndex)
            {
                throw new ArgumentException($"AST bone hierarchy contains a cycle or unreachable bone at index {i}.", nameof(bones));
            }
        }

        return (siblings, children);
    }

    private static int[] ReconstructParentIndices(byte[] siblings, byte[] children, bool strict = false)
    {
        int n = siblings.Length;
        int[] parents = new int[n];
        bool[] visited = new bool[n];
        Array.Fill(parents, -1);

        void Walk(int idx, int parent)
        {
            while (idx != 0xFF)
            {
                if (idx >= n || visited[idx])
                {
                    if (strict) throw new InvalidDataException($"AST invalid or repeated bone link {idx}.");
                    break;
                }

                visited[idx] = true;
                parents[idx] = parent;
                if (children[idx] != 0xFF)
                {
                    Walk(children[idx], idx);
                }

                idx = siblings[idx];
            }
        }

        Walk(0, -1);
        if (strict && visited.Contains(false)) throw new InvalidDataException("AST contains unreachable bones.");
        return parents;
    }

    /// <summary>
    /// Throws <see cref="ArgumentException"/> for an event the game's <c>.amd</c> reader would misread: a name with a
    /// quote or line break, a time outside the clip, or a non-finite position.
    /// </summary>
    public static void ValidateAmdEvent(string clipName, int clipLengthMs, AmdClipEvent amdEvent)
    {
        ArgumentNullException.ThrowIfNull(amdEvent);
        if (string.IsNullOrEmpty(amdEvent.Name) || amdEvent.Name.AsSpan().IndexOfAny("\"\r\n") >= 0)
        {
            throw new ArgumentException($"Clip '{clipName}': an event name must be non-empty without quotes or line breaks (got '{amdEvent.Name}').", nameof(amdEvent));
        }

        if (amdEvent.Ms < 0 || amdEvent.Ms > clipLengthMs)
        {
            throw new ArgumentException($"Clip '{clipName}': event '{amdEvent.Name}' at {amdEvent.Ms} ms is outside the clip (0..{clipLengthMs} ms).", nameof(amdEvent));
        }

        Vector3 p = amdEvent.Position;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
        {
            throw new ArgumentException($"Clip '{clipName}': event '{amdEvent.Name}' has a non-finite position.", nameof(amdEvent));
        }
    }

    // Plain decimals like stock files (no exponent); rounding first turns float residues such as -1E-07 into 0, and
    // + 0.0 turns -0 into 0.
    private static string FormatAmdNumber(float v) =>
        (Math.Round((double)v, 5) + 0.0).ToString("0.#####", CultureInfo.InvariantCulture);

    private static byte[] BuildAmdCore(List<(string Name, byte Playback, int DurationMs, IReadOnlyList<AmdClipEvent> Events)> clips)
    {
        var sb = new StringBuilder();
        sb.Append("version 5\r\n");
        sb.Append(clips.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");

        foreach (var clip in clips)
        {
            string playbackWord = clip.Playback switch
            {
                (byte)'o' => "once",
                (byte)'n' => "loopnoint",
                (byte)'l' => "loop",
                _ => throw new ArgumentException($"Invalid playback for '{clip.Name}'.", nameof(clips)),
            };
            sb.Append('"').Append(clip.Name).Append("\"\r\n");
            sb.Append('\t').Append(playbackWord).Append("\r\n");
            sb.Append('\t').Append(clip.DurationMs.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            sb.Append('\t').Append(clip.Events.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            foreach (AmdClipEvent e in clip.Events)
            {
                ValidateAmdEvent(clip.Name, clip.DurationMs, e);
                sb.Append("\t\"").Append(e.Name).Append("\"\r\n");
                sb.Append("\t\t").Append(e.Ms.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("\t\t")
                    .Append(FormatAmdNumber(e.Position.X)).Append(' ')
                    .Append(FormatAmdNumber(e.Position.Y)).Append(' ')
                    .Append(FormatAmdNumber(e.Position.Z)).Append("\r\n");
            }

            sb.Append("\t0\r\n");
            sb.Append("\t0\r\n");
            sb.Append("\r\n");
        }

        sb.Append("BoneGroups 0\r\n");
        return Utf16LeNoBom.GetBytes(sb.ToString());
    }

    private static void WriteMatrix4x4(BinaryWriter bw, Matrix4x4 m)
    {
        bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.M13); bw.Write(m.M14);
        bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.M23); bw.Write(m.M24);
        bw.Write(m.M31); bw.Write(m.M32); bw.Write(m.M33); bw.Write(m.M34);
        bw.Write(m.M41); bw.Write(m.M42); bw.Write(m.M43); bw.Write(m.M44);
    }

    private static Matrix4x4 ReadMatrix4x4(ReadOnlySpan<byte> buf) => new(
        BinaryPrimitives.ReadSingleLittleEndian(buf[0..4]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[4..8]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[8..12]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[12..16]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[16..20]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[20..24]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[24..28]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[28..32]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[32..36]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[36..40]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[40..44]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[44..48]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[48..52]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[52..56]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[56..60]),
        BinaryPrimitives.ReadSingleLittleEndian(buf[60..64]));

    private static void WriteVec3Key(BinaryWriter bw, float frame, Vector3 value)
    {
        bw.Write(frame);
        bw.Write(value.X);
        bw.Write(value.Y);
        bw.Write(value.Z);
    }

    private static AstVec3Keyframe ReadVec3Key(ReadOnlySpan<byte> buf) => new(
        BinaryPrimitives.ReadSingleLittleEndian(buf[0..4]),
        new Vector3(
            BinaryPrimitives.ReadSingleLittleEndian(buf[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[12..16])));

    private static void WriteQuatKey(BinaryWriter bw, float frame, float x, float y, float z, float w)
    {
        bw.Write(frame);
        bw.Write(x);
        bw.Write(y);
        bw.Write(z);
        bw.Write(w);
    }

    private static AstQuatKeyframe ReadQuatKey(ReadOnlySpan<byte> buf) => new(
        BinaryPrimitives.ReadSingleLittleEndian(buf[0..4]),
        new Quaternion(
            BinaryPrimitives.ReadSingleLittleEndian(buf[4..8]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[8..12]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[12..16]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[16..20])));
}
