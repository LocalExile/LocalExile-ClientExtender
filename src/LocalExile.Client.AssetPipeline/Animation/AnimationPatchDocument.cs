using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.AssetPipeline.Animation;

public sealed record AnimationClipPatch(string Name, string GlbFile, int[] ContactsMs, string? GlbClipName = null,
    int? LengthMs = null, int? CancelMs = null, float[][]? Positions = null, Dictionary<string, int[]>? Events = null,
    double[][]? MeleeWindows = null, bool Loop = false, int BlendInMs = 0, int BlendOutMs = 0)
{
    internal ClipContacts Contacts(int length, uint? index = null) => new(length, ContactsMs, Positions, Events, index, CancelMs);
}

public sealed record AnimationRigPatch(AnimationClipPatch[]? Clips = null, Dictionary<string, ClipView>? Views = null,
    Dictionary<string, Dictionary<string, ActionEntry[]>>? Actions = null);

public sealed record AnimationPatchDocument(int SchemaVersion, string ModId, Dictionary<string, AnimationRigPatch> Rigs)
{
    public byte[] Write() => JsonSerializer.SerializeToUtf8Bytes(this, AnimationContactsExporter.Json);

    public static AnimationPatchDocument Parse(ReadOnlySpan<byte> json)
    {
        AnimationPatchDocument? doc;
        try { doc = JsonSerializer.Deserialize<AnimationPatchDocument>(json, AnimationContactsExporter.Json); }
        catch (JsonException e) { throw new InvalidDataException($"Malformed animation patch: {e.Message}", e); }
        if (doc is null) throw new InvalidDataException("Empty animation patch.");
        doc.Validate();
        return doc;
    }

    public void Validate()
    {
        if (SchemaVersion != 1 || string.IsNullOrWhiteSpace(ModId) || Rigs is not { Count: > 0 })
            throw new InvalidDataException("Animation patch requires schemaVersion 1, modId and rigs.");
        foreach (var (key, rig) in Rigs)
        {
            CharacterRigCatalog.Expand(key);
            ValidateRig(key, rig);
        }
    }

    internal static void ValidateRig(string key, AnimationRigPatch rig)
    {
        if (rig == null || (rig.Clips?.Length ?? 0) + (rig.Views?.Count ?? 0) + (rig.Actions?.Count ?? 0) == 0)
            throw new InvalidDataException($"Empty animation rig '{key}'.");
        var clips = new Dictionary<string, ClipContacts>(StringComparer.OrdinalIgnoreCase);
        var windows = new Dictionary<string, double[][]>();
        foreach (var c in rig.Clips ?? [])
        {
            if (c is null || !Token(c.Name) || !clips.TryAdd(c.Name, c.Contacts(c.LengthMs ?? int.MaxValue)) ||
                c.BlendInMs < 0 || c.BlendOutMs < 0 || (long)c.BlendInMs + c.BlendOutMs > c.LengthMs ||
                c.Events?.Keys.Any(n => n.Any(ch => char.IsControl(ch) || ch == '"')) == true)
                throw new InvalidDataException($"Invalid or duplicate animation clip '{c?.Name}'.");
            ValidatePath(c.GlbFile, ".glb");
            if (c.MeleeWindows != null)
            {
                if (c.LengthMs is int len && c.MeleeWindows.Any(w => w is { Length: 2 } && w[1] > len))
                    throw new InvalidDataException($"Melee window exceeds lengthMs for animation clip '{c.Name}'.");
                windows.Add(c.Name, c.MeleeWindows);
            }
        }
        AnimationContactsExporter.Validate(new(1, new() { [key] = new(clips, rig.Views, rig.Actions, windows) }));
        var seenViews = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, view) in rig.Views ?? [])
            if (!Token(name) || !Token(view.Source) || !seenViews.Add(name) || clips.ContainsKey(name))
                throw new InvalidDataException($"Invalid or duplicate view '{name}'.");
        var seenActions = new HashSet<(string, string)>(new StanceActionComparer());
        foreach (var (stance, actions) in rig.Actions ?? [])
            foreach (var (action, entries) in actions)
                if (!Token(stance) || !Token(action) || !seenActions.Add((PoeActPatcher.RootName(stance), action)) ||
                    entries.Any(e => !Token(e.Animation ?? e.Alias!)))
                    throw new InvalidDataException($"Invalid or duplicate action '{stance}/{action}'.");
    }

    private sealed class StanceActionComparer : IEqualityComparer<(string Stance, string Action)>
    {
        public bool Equals((string Stance, string Action) x, (string Stance, string Action) y) =>
            string.Equals(x.Stance, y.Stance, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Action, y.Action, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Stance, string Action) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Stance),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Action));
    }

    internal static bool Token(string? value) => value is { Length: > 0 and <= 255 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    public static string ValidatePath(string? path, string extension)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ||
            path.Contains(':', StringComparison.Ordinal) || path.Any(char.IsControl) ||
            path.Replace('\\', '/').Split('/').Any(p => p is "" or "." or ".." || p != p.Trim() || p.EndsWith('.')))
            throw new InvalidDataException($"Unsafe animation input path '{path}', expected a relative {extension} file.");
        return path.Replace('\\', '/');
    }
}

/// <summary>One validated patch with its GLBs resolved relative to the patch file.</summary>
public sealed record AnimationPatchInput(AnimationPatchDocument Document, IReadOnlyDictionary<string, GlbScene> Scenes)
{
    public static AnimationPatchInput Load(string root, string relative, string modId, ICollection<string>? inputs = null)
    {
        if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Missing or linked animation payload '{root}'.");
        string Resolve(string rel)
        {
            string current = root;
            string[] segments = rel.Split('/');
            for (int i = 0; i < segments.Length; ++i)
            {
                string? path = DirectoryDat64Source.FindLooseEntry(current, segments[i], directories: i < segments.Length - 1);
                if (path == null || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Missing or linked animation input '{rel}'.");
                current = path;
            }
            inputs?.Add(current);
            return current;
        }
        string patch = AnimationPatchDocument.ValidatePath(relative, ".animpatch.json");
        var doc = AnimationPatchDocument.Parse(File.ReadAllBytes(Resolve(patch)));
        if (doc.ModId != modId) throw new InvalidDataException($"Animation patch '{relative}' modId must match '{modId}'.");
        var scenes = new Dictionary<string, GlbScene>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in doc.Rigs.Values.SelectMany(r => r.Clips ?? []))
        {
            if (!scenes.TryGetValue(c.GlbFile, out var scene))
            {
                string rel = patch[..(patch.LastIndexOf('/') + 1)] + c.GlbFile.Replace('\\', '/');
                scene = GlbParser.ParseFile(Resolve(rel));
                scenes.Add(c.GlbFile, scene);
            }
            PlayerClipCompiler.Select(scene, c);
        }
        return new(doc, scenes);
    }
}
