using System.Globalization;
using System.Numerics;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.AssetPipeline.Animation;

public static class PoeAmdMerger
{
    internal static IEnumerable<AmdClipEvent> Events(ClipContacts clip)
    {
        for (int i = 0; i < clip.ContactsMs.Length; ++i)
        {
            var position = clip.Positions is { } ps && i < ps.Length ? new Vector3(ps[i]) : Vector3.Zero;
            yield return new("contact", clip.ContactsMs[i], position);
        }
        if (clip.CancelMs is int cancel) yield return new("lock_cancelling", cancel, Vector3.Zero);
        foreach (var (name, times) in (clip.Events ?? []).OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (name == "contact" || name == "lock_cancelling" && clip.CancelMs != null) continue;
            foreach (int time in times) yield return new(name, time, Vector3.Zero);
        }
    }

    /// <summary>Preserves existing indices. Metadata replacement requires an explicit opt-in.</summary>
    public static byte[] Append(ReadOnlySpan<byte> stock, IReadOnlyList<AstAnimationClip> clips, bool overrideStock = false)
    {
        ArgumentNullException.ThrowIfNull(clips);
        var doc = PoeAmdFile.Read(stock, out var starts, out int tail);
        if (doc.Version != 5) throw new InvalidDataException("Expected AMD version 5.");
        if (clips.Count == 0) return stock.ToArray();
        var indices = doc.Clips.Select((c, index) => (c.Name, index))
            .ToDictionary(c => c.Name, c => c.index, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Splice the original lines so even unusual spacing or number formatting survives.
        string[] original = Encoding.Unicode.GetString(stock).Split("\r\n");
        if (tail == original.Length) throw new InvalidDataException("Missing AMD BoneGroups tail.");
        var added = new List<string>();
        var replacements = new Dictionary<int, string[]>();
        foreach (var clip in clips)
        {
            if (!AnimationPatchDocument.Token(clip.Name)) throw new InvalidDataException($"Invalid clip name '{clip.Name}'.");
            bool exists = indices.TryGetValue(clip.Name, out int index);
            if (!seen.Add(clip.Name) || exists && (!overrideStock || doc.Clips[index].Name != clip.Name))
                throw new InvalidDataException($"Duplicate AMD clip '{clip.Name}'.");
            string[] lines = Encoding.Unicode.GetString(PoeAstWriter.BuildAmd([clip])).Split("\r\n")[2..^2];
            if (exists) replacements.Add(index, lines);
            else added.AddRange(lines);
        }
        original[1] = (doc.Clips.Count + clips.Count - replacements.Count).ToString(CultureInfo.InvariantCulture);
        var result = original.ToList();
        result.InsertRange(tail, added);
        starts.Add(tail);
        foreach (var (index, lines) in replacements.OrderByDescending(pair => pair.Key))
        {
            result.RemoveRange(starts[index], starts[index + 1] - starts[index]);
            result.InsertRange(starts[index], lines);
        }
        return Encoding.Unicode.GetBytes(string.Join("\r\n", result));
    }

    public static void Verify(AstValidationInfo ast, AmdDocument amd, RigContacts? contacts = null)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(amd);
        if (!ast.AnimationNames.SequenceEqual(amd.Clips.Select(c => c.Name)))
            throw new InvalidDataException("AST and AMD clip names or indices disagree.");
        static IEnumerable<(string Name, int Ms)> Sorted(IEnumerable<(string Name, int Ms)> events) =>
            events.OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Ms);

        foreach (var (name, clip) in contacts?.Clips ?? [])
        {
            var entry = clip.Index is uint index
                ? index < amd.Clips.Count ? amd.Clips[(int)index] : null
                : amd.Clips.FirstOrDefault(c => c.Name == name);
            if (entry is null || entry.Name != name || entry.LengthMs != clip.LengthMs ||
                !Sorted(entry.Events.Select(e => (e.Name, e.Ms))).SequenceEqual(Sorted(Events(clip).Select(e => (e.Name, e.Ms)))))
                throw new InvalidDataException($"AMD timing or events disagree with contacts for '{name}'.");
        }
    }
}
