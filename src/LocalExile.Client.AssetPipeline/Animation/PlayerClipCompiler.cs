using System.Numerics;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.AssetPipeline.Animation;

public static class PlayerClipCompiler
{
    private const byte Fps = 30;
    private const long MaxBlendDurationMs = 600_000;

    internal static (GlbAnimationClip Animation, int Length) Select(GlbScene scene, AnimationClipPatch patch)
    {
        var candidates = scene.Animations?.Where(a => patch.GlbClipName == null || a.Name == patch.GlbClipName).ToArray();
        if (candidates is not [var animation] || animation.Channels.Count == 0)
            throw new InvalidDataException($"'{patch.GlbFile}' must have one matching animation. Specify glbClipName for multiple actions.");
        foreach (var ch in animation.Channels)
        {
            int components = ch.Path == "rotation" ? 4 : 3;
            if (ch.Path is not ("translation" or "rotation" or "scale") || ch.Interpolation is not ("LINEAR" or "STEP") ||
                ch.InputTimes.Count == 0 || ch.OutputValues.Count != ch.InputTimes.Count * components ||
                !ch.OutputValues.All(float.IsFinite) || (uint)ch.TargetNodeIndex >= (uint)(scene.Nodes?.Count ?? 0))
                throw new InvalidDataException($"Invalid {ch.Path} channel in '{animation.Name}'. Bake TRS keys as LINEAR.");
            float last = -1;
            for (int i = 0; i < ch.InputTimes.Count; ++i)
            {
                float time = ch.InputTimes[i];
                if (!float.IsFinite(time) || time < 0 || time <= last)
                    throw new InvalidDataException($"Invalid key time for '{animation.Name}'.");
                last = time;
                if (components == 4)
                {
                    var v = ch.OutputValues;
                    int p = i * 4;
                    float norm = new Quaternion(v[p], v[p + 1], v[p + 2], v[p + 3]).LengthSquared();
                    if (!float.IsFinite(norm) || norm < 1e-12f)
                        throw new InvalidDataException($"Invalid quaternion for '{animation.Name}'.");
                }
            }
        }
        int length = patch.LengthMs ?? (animation.DurationSeconds == 0 ? 1000 / Fps : (int)Math.Round(animation.DurationSeconds * 1000d));
        long totalBlendMs = patch.BlendInMs + (long)patch.BlendOutMs;
        if (length <= 0 || totalBlendMs > length)
            throw new InvalidDataException($"Invalid length or blend duration for '{patch.Name}'.");
        if (totalBlendMs > MaxBlendDurationMs)
            throw new InvalidDataException($"Blend duration exceeds maximum supported {MaxBlendDurationMs} ms for '{patch.Name}'.");
        if (patch.MeleeWindows?.Any(w => w is not { Length: 2 } || !w.All(double.IsFinite) ||
            w[0] < 0 || w[1] < w[0] || w[1] > length) == true)
            throw new InvalidDataException($"Invalid melee windows for '{patch.Name}'.");
        AnimationContactsExporter.Validate(new(1, new() { ["rig"] = new(new() { [patch.Name] = patch.Contacts(length) }) }));
        return (animation, length);
    }

    public static AstAnimationClip Compile(AstSkeleton skeleton, GlbScene scene, AnimationClipPatch patch) =>
        Compile(skeleton, scene, patch, out _);

    internal static AstAnimationClip Compile(AstSkeleton skeleton, GlbScene scene, AnimationClipPatch patch, out int lengthMs)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(patch);
        if (!AnimationPatchDocument.Token(patch.Name)) throw new InvalidDataException($"Invalid clip name '{patch.Name}'.");
        var (animation, length) = Select(scene, patch);
        lengthMs = length;
        var nodes = scene.Nodes!;
        var bones = skeleton.Bones;
        var names = bones.Select((b, i) => (b.Name, i)).ToDictionary(b => b.Name, b => b.i, StringComparer.OrdinalIgnoreCase);
        foreach (var root in bones.Where(b => b.ParentIndex < 0))
            if (!nodes.Any(n => n.Name.Equals(root.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException($"Missing root bone '{root.Name}' in '{patch.GlbFile}'.");
        foreach (var skin in scene.Skins ?? [])
            foreach (int index in skin.JointNodeIndices)
            {
                if ((uint)index >= (uint)nodes.Count)
                    throw new InvalidDataException($"Invalid skin joint index {index} in '{patch.GlbFile}'.");
                if (!names.ContainsKey(nodes[index].Name))
                    throw new InvalidDataException($"Unknown skin bone '{nodes[index].Name}' in '{patch.GlbFile}'.");
            }
        var channels = new Dictionary<(int, string), GlbAnimationChannel>();
        foreach (var ch in animation.Channels)
        {
            var node = nodes[ch.TargetNodeIndex];
            if (!names.TryGetValue(node.Name, out int index))
                throw new InvalidDataException($"Unknown animated bone '{node.Name}' in '{patch.GlbFile}'.");
            if (!channels.TryAdd((index, ch.Path), ch))
                throw new InvalidDataException($"Duplicate channel '{node.Name}/{ch.Path}'.");
        }

        float seconds = patch.LengthMs == null && animation.DurationSeconds == 0 ? 1f / Fps : length / 1000f;
        float end = seconds * Fps;
        float factor = animation.DurationSeconds > 0 ? seconds / animation.DurationSeconds : 1;
        if (!float.IsFinite(factor)) throw new InvalidDataException("Animation duration is too small to rescale.");
        var tracks = new List<AstBoneTrack>();
        for (int i = 0; i < bones.Count; ++i)
        {
            if (!Matrix4x4.Decompose(bones[i].BindPoseLocalMatrix, out var scale, out var rotation, out var translation))
                throw new InvalidDataException($"Cannot decompose bind transform for '{bones[i].Name}'.");
            AstVec3Keyframe[] Vec(string path, Vector3 bind)
            {
                if (!channels.TryGetValue((i, path), out var channel)) return [new(0, bind), new(end, bind)];
                var keys = path == "scale" ? GlbToAstConverter.ConvertScaleChannel(channel, Fps)
                    : GlbToAstConverter.ConvertTranslationChannel(channel, Fps, Vector3.Zero, 1);
                return Transform(keys.Take(channel.InputTimes.Count).Select(k => (Frame(k.Frame), k.Value)).ToList(),
                    channel.Interpolation, bind, Vector3.Lerp, (frame, v) => new AstVec3Keyframe(frame, v));
            }
            AstQuatKeyframe[] rot = [new(0, rotation), new(end, rotation)];
            if (channels.TryGetValue((i, "rotation"), out var channel))
                rot = Transform(GlbToAstConverter.ConvertRotationChannel(channel, Fps).Take(channel.InputTimes.Count)
                    .Select(k => (Frame(k.Frame), k.Value)).ToList(), channel.Interpolation, rotation, Quaternion.Slerp,
                    (frame, q) => new AstQuatKeyframe(frame, Quaternion.Normalize(q)));
            tracks.Add(new(i, Vec("scale", scale), rot, Vec("translation", translation)));
        }
        return new(patch.Name, Fps, (byte)(patch.Loop ? 'l' : 'o'), tracks, seconds);

        float Frame(float source) => source > 0 && source == animation.DurationSeconds * Fps ? end : source * factor;

        // Keep key times between frames. Resample blended LINEAR windows so sparse curves do not collapse,
        // and deduplicate in float32 seconds with authored keys taking precedence over generated boundaries.
        TKey[] Transform<T, TKey>(List<(float Frame, T Value)> keys, string interpolation, T bind, Func<T, T, float, T> lerp, Func<float, T, TKey> make)
        {
            float fadeIn = patch.BlendInMs == length ? end : (patch.BlendInMs / 1000f) * Fps;
            float fadeOut = patch.BlendOutMs == length ? end : (patch.BlendOutMs / 1000f) * Fps;
            float fadeOutStart = patch.BlendOutMs == length ? 0f : ((length - patch.BlendOutMs) / 1000f) * Fps;
            var bySeconds = new Dictionary<float, float>();
            void AddGenerated(float t)
            {
                float c = Math.Clamp(t, 0, end);
                bySeconds.TryAdd(c / Fps, c);
            }
            AddGenerated(0);
            AddGenerated(end);
            AddGenerated(fadeIn);
            AddGenerated(fadeOutStart);
            if (interpolation == "STEP")
            {
                for (int i = 1; i < keys.Count; ++i)
                {
                    float prevKey = keys[i - 1].Frame, frame = keys[i].Frame;
                    float prev = MathF.BitDecrement(frame / Fps) * Fps;
                    if (prev >= frame || prev / Fps >= frame / Fps) prev = MathF.BitDecrement(frame);
                    while (prev / Fps >= frame / Fps && prev > prevKey) prev = MathF.BitDecrement(prev);
                    AddGenerated(prev > prevKey ? prev : MathF.BitDecrement(frame));
                }
            }
            else
            {
                void SampleBlend(float start, float stop)
                {
                    if (stop <= start) return;
                    int first = (int)MathF.Floor(start) + 1;
                    int last = (int)MathF.Ceiling(stop) - 1;
                    if (first > last) AddGenerated((start + stop) * 0.5f);
                    else for (int f = first; f <= last; ++f) AddGenerated(f);
                }
                SampleBlend(0, fadeIn);
                SampleBlend(fadeOutStart, end);
            }
            // Authored keys override any generated boundary that rounds to the same float32 second.
            foreach (var k in keys)
            {
                float c = Math.Clamp(k.Frame, 0, end);
                bySeconds[c / Fps] = c;
            }
            var times = bySeconds.Values.Order();
            int j = 0;
            return times.Select(t =>
            {
                while (j + 1 < keys.Count && keys[j + 1].Frame <= t) ++j;
                var (f, value) = keys[j];
                if (interpolation != "STEP" && t > f && j + 1 < keys.Count)
                    value = lerp(value, keys[j + 1].Value, (t - f) / (keys[j + 1].Frame - f));
                float weight = t < fadeIn ? t / fadeIn : t > fadeOutStart ? (end - t) / fadeOut : 1;
                return make(t, weight < 1 ? lerp(bind, value, weight) : value);
            }).ToArray();
        }
    }
}
