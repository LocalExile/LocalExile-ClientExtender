using System.Numerics;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>The result of <see cref="PoeClipCopy.CopyWithContact"/>.</summary>
/// <param name="Skeleton">The rig with the new clip appended. Write it with <see cref="PoeAstWriter.WriteV7(AstSkeleton)"/>:
/// the whole rig, every stock clip included, becomes a version 7 <c>.ast</c>, which carries no lights, no bone flags,
/// no extra key sets (the fourth to sixth key arrays of a track), none of the v10+ track flags or second clip names,
/// and writes the header's unknown third byte as 0.</param>
/// <param name="Amd">The <c>.amd</c> with the new clip appended (write it with <see cref="PoeAmdFile.Write"/>).</param>
/// <param name="Index">The new clip's index in the clip list (the index a server sends to play it).</param>
/// <param name="LengthMs">The new clip's length in milliseconds (the source clip's length).</param>
/// <param name="ContactMs">The new clip's <c>contact</c> event time in milliseconds.</param>
public sealed record ClipCopyResult(AstSkeleton Skeleton, AmdDocument Amd, int Index, int LengthMs, int ContactMs);

/// <summary>
/// Copies a stock attack clip under a new name with its <c>contact</c> event moved to another point of the clip.
/// The copy keeps the clip length. Time is warped piecewise-linearly: the wind-up (start to contact) is stretched
/// or squeezed so the contact lands at the requested fraction, the follow-through fills the rest. Every key and every
/// <c>.amd</c> event moves with the same warp, so the pose at the contact stays the pose the game shows at the hit.
/// </summary>
public static class PoeClipCopy
{
    /// <summary>The <c>.amd</c> event that marks when an attack lands.</summary>
    public const string ContactEvent = "contact";

    /// <summary>
    /// Appends a copy of <paramref name="sourceClip"/> named <paramref name="newClip"/> whose contact lands at
    /// <paramref name="contactFraction"/> of the clip. The new name must sort (ordinal) after every existing clip, so the
    /// copy is appended and every stock clip keeps its index.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The fraction is not between 0 and 1, or the contact would round to the
    /// start or the end of the clip.</exception>
    /// <exception cref="ArgumentException">The rig and <c>.amd</c> do not match, a name is not allowed, or the source clip
    /// has no single contact event inside it, no key time, or keys that end more than a frame away from its
    /// <c>.amd</c> length.</exception>
    public static ClipCopyResult CopyWithContact(
        AstSkeleton skeleton,
        AmdDocument amd,
        string sourceClip,
        string newClip,
        double contactFraction)
    {
        ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(amd);
        ArgumentNullException.ThrowIfNull(sourceClip);
        ArgumentNullException.ThrowIfNull(newClip);

        if (skeleton.LightCount > 0)
        {
            throw new ArgumentException(
                $"The rig has {skeleton.LightCount} light(s); a version 7 .ast is written without lights, so this rig cannot be copied.",
                nameof(skeleton));
        }

        if (!skeleton.Animations.Select(a => a.Name).SequenceEqual(amd.Clips.Select(c => c.Name), StringComparer.Ordinal))
        {
            throw new ArgumentException("The .ast and .amd list different clips (names or order); they must come from the same rig.", nameof(amd));
        }

        if (!(contactFraction > 0 && contactFraction < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(contactFraction), contactFraction, "The contact fraction must be between 0 and 1.");
        }

        if (newClip.Length is 0 or > 255 || newClip.Any(ch => ch is < '!' or > '~' or '"'))
        {
            throw new ArgumentException($"The new clip name '{newClip}' must be 1..255 printable ASCII characters without spaces or quotes.", nameof(newClip));
        }

        if (amd.Clips.Any(c => string.Equals(c.Name, newClip, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"The rig already has a clip named '{newClip}'.", nameof(newClip));
        }

        string? last = amd.Clips.Count > 0 ? amd.Clips[^1].Name : null;
        if (amd.Clips.Any(c => string.CompareOrdinal(c.Name, newClip) > 0))
        {
            throw new ArgumentException(
                $"The new clip name '{newClip}' must sort after every clip of the rig (last is '{last}'), so stock clips keep their indices; start it with 'zz_'.",
                nameof(newClip));
        }

        int src = amd.Clips.ToList().FindIndex(c => string.Equals(c.Name, sourceClip, StringComparison.Ordinal));
        if (src < 0)
        {
            throw new ArgumentException($"The rig has no clip named '{sourceClip}'.", nameof(sourceClip));
        }

        AmdClip meta = amd.Clips[src];
        AmdEvent[] contacts = [.. meta.Events.Where(e => e.Name == ContactEvent)];
        if (contacts.Length != 1 || contacts[0].Ms <= 0 || contacts[0].Ms >= meta.LengthMs)
        {
            throw new ArgumentException(
                $"Clip '{sourceClip}' needs exactly one '{ContactEvent}' event inside the clip; it has {contacts.Length} ({string.Join(", ", contacts.Select(c => $"{c.Ms} ms"))}, length {meta.LengthMs} ms).",
                nameof(sourceClip));
        }

        AstAnimationClip clip = skeleton.Animations[src];
        float frames = clip.Tracks.SelectMany(t => LastFrames(t)).DefaultIfEmpty(0f).Max();
        if (clip.Fps == 0 || !float.IsFinite(frames) || frames <= 0f)
        {
            throw new ArgumentException($"Clip '{sourceClip}' has no keys after frame 0, so there is no time to warp.", nameof(sourceClip));
        }

        // Keys warp by their frame, events by their ms: both must describe the same clip length, or the pose at the new
        // contact is not the pose of the stock hit.
        double keysMs = frames * 1000.0 / clip.Fps;
        if (Math.Abs(keysMs - meta.LengthMs) > 1000.0 / clip.Fps)
        {
            throw new ArgumentException(
                $"Clip '{sourceClip}' keys end at {keysMs:0.#} ms ({frames:0.##} frames at {clip.Fps} fps) but its .amd length is {meta.LengthMs} ms; they must agree within a frame.",
                nameof(sourceClip));
        }

        double from = (double)contacts[0].Ms / meta.LengthMs;
        float sourceFrame = (float)(frames * from);
        float targetFrame = (float)(frames * contactFraction);
        float WarpFrame(float f) => (float)(Warp((double)f / frames, from, contactFraction) * frames);
        int WarpMs(int ms) => (int)Math.Round(Warp((double)ms / meta.LengthMs, from, contactFraction) * meta.LengthMs);

        // A segment spanning the change in speed needs a key at the contact. Moving just
        // its endpoints would leave e.g. a two-key translation completely unchanged.
        List<T> WarpKeys<T>(IReadOnlyList<T> keys, Func<T, float> frame, Func<T, float, T> retime, Func<T, T, float, T> interpolate)
        {
            var result = new List<T>(keys.Count + 1);
            for (int i = 0; i < keys.Count; i++)
            {
                float current = frame(keys[i]);
                float previous = i == 0 ? current : frame(keys[i - 1]);
                if (!float.IsFinite(current) || previous > current)
                {
                    throw new ArgumentException($"Clip '{sourceClip}' needs finite keys in frame order.", nameof(skeleton));
                }

                if (sourceFrame != targetFrame && previous < sourceFrame && sourceFrame < current)
                {
                    float t = (sourceFrame - previous) / (current - previous);
                    result.Add(retime(interpolate(keys[i - 1], keys[i], t), targetFrame));
                }

                result.Add(retime(keys[i], current == sourceFrame ? targetFrame : WarpFrame(current)));
            }

            return result;
        }

        List<AstVec3Keyframe> WarpVector(IReadOnlyList<AstVec3Keyframe> keys) =>
            WarpKeys(keys, k => k.Frame, (k, f) => k with { Frame = f },
                (a, b, t) => new AstVec3Keyframe(0, Vector3.Lerp(a.Value, b.Value, t)));

        AstBoneTrack[] tracks = [.. clip.Tracks.Select(t => t with
        {
            ScaleKeys = WarpVector(t.ScaleKeys),
            RotationKeys = WarpKeys(t.RotationKeys, k => k.Frame, (k, f) => k with { Frame = f },
                (a, b, u) => new AstQuatKeyframe(0, Quaternion.Slerp(a.Value, b.Value, u))),
            TranslationKeys = WarpVector(t.TranslationKeys),
        })];
        AmdEvent[] events = [.. meta.Events.Select(e => e with { Ms = WarpMs(e.Ms) })];
        int contactMs = events.Single(e => e.Name == ContactEvent).Ms;
        if (contactMs <= 0 || contactMs >= meta.LengthMs)
        {
            throw new ArgumentOutOfRangeException(
                nameof(contactFraction), contactFraction, $"The contact would land at {contactMs} ms, outside the {meta.LengthMs} ms clip.");
        }

        // In-memory GLB conversions also carry typed events. Keep BuildAmd on the copied
        // skeleton consistent with the standalone .amd, which retains the stock text.
        AstAnimationClip copy = clip with
        {
            Name = newClip,
            Tracks = tracks,
            Events = [.. clip.Events.Select(e => e with { Ms = WarpMs(e.Ms) })],
        };
        AstSkeleton outSkeleton = skeleton with { Animations = [.. skeleton.Animations, copy] };
        AmdDocument outAmd = amd with { Clips = [.. amd.Clips, meta with { Name = newClip, Events = events }] };
        return new ClipCopyResult(outSkeleton, outAmd, amd.Clips.Count, meta.LengthMs, contactMs);
    }

    /// <summary>
    /// Maps normalised time <paramref name="u"/> in [0, 1]: [0, <paramref name="from"/>] onto [0, <paramref name="to"/>]
    /// and [<paramref name="from"/>, 1] onto [<paramref name="to"/>, 1]. Keeps key order for 0 &lt; from, to &lt; 1.
    /// </summary>
    internal static double Warp(double u, double from, double to) =>
        u <= from ? u * to / from : to + ((u - from) * (1 - to) / (1 - from));

    private static IEnumerable<float> LastFrames(AstBoneTrack t)
    {
        if (t.ScaleKeys.Count > 0)
        {
            yield return t.ScaleKeys[^1].Frame;
        }

        if (t.RotationKeys.Count > 0)
        {
            yield return t.RotationKeys[^1].Frame;
        }

        if (t.TranslationKeys.Count > 0)
        {
            yield return t.TranslationKeys[^1].Frame;
        }
    }
}
