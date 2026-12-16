using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.AssetPipeline.Animation;

public sealed record AnimationConflict(string First, string Second, string Resource);
public sealed record AnimationRigResult(byte[] Ast, byte[] Amd, byte[] Act, byte[]? Controller, RigContacts Contacts);

public static class AnimationPatchMerger
{
    public static List<AnimationConflict> Conflicts(IEnumerable<AnimationPatchInput> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var owners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<AnimationConflict>();
        foreach (var input in inputs)
        {
            var doc = input.Document;
            doc.Validate();
            foreach (var (key, patch) in doc.Rigs)
                foreach (var rig in CharacterRigCatalog.Expand(key))
                {
                    void Claim(string resource)
                    {
                        string path = rig.AoPath + "/" + resource;
                        if (!owners.TryAdd(path, doc.ModId)) conflicts.Add(new(owners[path], doc.ModId, path));
                    }
                    foreach (var clip in patch.Clips ?? []) Claim(clip.Name);
                    foreach (var name in (patch.Views ?? []).Keys) Claim(name);
                    foreach (var (stance, actions) in patch.Actions ?? [])
                        foreach (var name in actions.Keys) Claim($"{PoeActPatcher.RootName(stance)}/{name}");
                }
        }
        return conflicts;
    }

    public static Dictionary<string, byte[]> Merge(IDat64Source stock, IReadOnlyList<AnimationPatchInput> inputs,
        string? oozWorker = null)
    {
        ArgumentNullException.ThrowIfNull(stock);
        ArgumentNullException.ThrowIfNull(inputs);
        if (Conflicts(inputs).FirstOrDefault() is { } conflict)
            throw new InvalidDataException($"Duplicate animation resource '{conflict.Resource}' in '{conflict.First}' and '{conflict.Second}'.");
        var overlays = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var contacts = new Dictionary<string, RigContacts>();
        byte[] Required(string path) => stock.ReadStockAsset(path) ?? throw new InvalidDataException($"Missing stock animation asset '{path}'.");
        var groups = from input in inputs.OrderBy(i => i.Document.ModId, StringComparer.Ordinal)
                     from kv in input.Document.Rigs.OrderBy(e => e.Key, StringComparer.Ordinal)
                     from rig in CharacterRigCatalog.Expand(kv.Key)
                     group (kv.Value, input.Scenes) by rig;
        foreach (var group in groups.OrderBy(g => g.Key.AoPath, StringComparer.Ordinal))
        {
            var rig = group.Key;
            var result = MergeRig(rig.AoPath, Required(rig.AstPath), Required(rig.AmdPath), Required(rig.ActPath),
                () => Required(rig.ControllerPath), group, oozWorker ?? (stock as DirectoryDat64Source)?.OozWorker);
            overlays.Add(rig.AstPath, result.Ast);
            overlays.Add(rig.AmdPath, result.Amd);
            overlays.Add(rig.ActPath, result.Act);
            if (result.Controller != null) overlays.Add(rig.ControllerPath, result.Controller);
            contacts.Add(rig.AoPath, result.Contacts);
        }
        if (contacts.Count > 0) overlays.Add(AnimationContactsExporter.FileName, AnimationContactsExporter.Write(new(1, contacts)));
        return overlays;
    }

    public static AnimationRigResult MergeRig(string ao, byte[] ast, byte[] amd, byte[] act, Func<byte[]?> readController,
        IEnumerable<(AnimationRigPatch Patch, IReadOnlyDictionary<string, GlbScene> Scenes)> patches, string? oozWorker = null)
    {
        ArgumentNullException.ThrowIfNull(patches);
        ArgumentNullException.ThrowIfNull(readController);
        var rig = new PoeAstV12Patcher(ast, oozWorker);
        var compiled = new List<AstAnimationClip>();
        var clips = new Dictionary<string, ClipContacts>(StringComparer.OrdinalIgnoreCase);
        var views = new Dictionary<string, ClipView>(StringComparer.OrdinalIgnoreCase);
        var windows = new Dictionary<string, double[][]>(StringComparer.OrdinalIgnoreCase);
        var actions = new Dictionary<string, Dictionary<string, ActionEntry[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (patch, scenes) in patches)
        {
            AnimationPatchDocument.ValidateRig(ao, patch);
            foreach (var c in patch.Clips ?? [])
            {
                if (!scenes.TryGetValue(c.GlbFile, out var scene))
                    throw new InvalidDataException($"Missing GLB scene '{c.GlbFile}' for clip '{c.Name}'.");
                var clip = PlayerClipCompiler.Compile(rig.Skeleton, scene, c, out int length);
                var data = c.Contacts(length, (uint)(rig.Skeleton.Animations.Count + compiled.Count));
                if (!clips.TryAdd(c.Name, data) || views.ContainsKey(c.Name))
                    throw new InvalidDataException($"Duplicate animation clip or view '{c.Name}'.");
                if (c.MeleeWindows != null) windows.Add(c.Name, c.MeleeWindows);
                compiled.Add(clip with { Events = PoeAmdMerger.Events(data).ToArray() });
            }
            foreach (var (name, view) in patch.Views ?? [])
                if (!views.TryAdd(name, view) || clips.ContainsKey(name))
                    throw new InvalidDataException($"Duplicate animation view or clip '{name}'.");
            foreach (var (stance, entries) in patch.Actions ?? [])
            {
                string canonicalStance = PoeActPatcher.RootName(stance);
                if (!actions.TryGetValue(canonicalStance, out var target))
                    actions.Add(canonicalStance, target = new(StringComparer.OrdinalIgnoreCase));
                foreach (var (name, value) in entries)
                    if (!target.TryAdd(name, value))
                        throw new InvalidDataException($"Duplicate ACT action '{canonicalStance}/{name}'.");
            }
        }
        var contacts = new RigContacts(clips, views, actions, windows);
        AnimationContactsExporter.Validate(new(1, new() { [ao] = contacts }));
        var patched = rig.Append(compiled);
        var info = PoeAstV12Patcher.Verify(patched, oozWorker);
        byte[] metadata = PoeAmdMerger.Append(amd, compiled);
        var doc = PoeAmdFile.Read(metadata);
        PoeAmdMerger.Verify(info, doc, contacts);
        var lengths = doc.Clips.ToDictionary(c => c.Name, c => c.LengthMs, StringComparer.Ordinal);
        byte[]? source = readController();
        bool isKnownPlayer = CharacterRigCatalog.Players.Any(r => r.AoPath.Equals(ao, StringComparison.OrdinalIgnoreCase));
        bool needsController = views.Count > 0 || windows.Count > 0 || (clips.Count > 0 && isKnownPlayer) ||
            actions.Values.SelectMany(a => a.Values).SelectMany(e => e)
            .Any(e => e.Animation != null && !lengths.ContainsKey(e.Animation));
        byte[]? controller = null;
        if (source != null)
        {
            var edited = PoeActPatcher.PatchController(source, contacts, lengths);
            if (!source.AsSpan().SequenceEqual(edited)) controller = edited;
        }
        else if (needsController)
        {
            throw new InvalidDataException($"Missing stock animation controller for '{ao}'.");
        }
        byte[] patchedAct = PoeActPatcher.Patch(act, contacts, ao, out var canonical);
        return new(patched, metadata, patchedAct, controller, canonical);
    }
}
