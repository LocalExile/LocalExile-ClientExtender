using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.Cli;

internal static class PlayerAnimationCommands
{
    public static int Run(string command, string[] args, TextWriter stdout)
    {
        try { return RunCore(command, args, stdout); }
        catch (Exception e) when (args.Contains("--json", StringComparer.Ordinal) &&
            e is IOException or InvalidDataException or ArgumentException or OverflowException or NotSupportedException
                or UnauthorizedAccessException or InvalidOperationException or JsonException or CliUsageException)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new { ok = false, error = e.Message }));
            return e is CliUsageException ? NativeModsCliApp.ExitUsageError : NativeModsCliApp.ExitFailure;
        }
    }

    private static int RunCore(string command, string[] args, TextWriter stdout)
    {
        string? input = null;
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] allowed = command switch
        {
            "verify-player-rig" => ["--amd", "--act", "--contacts", "--ao"],
            "export-character-rig" => ["--out", "--reference-clip"],
            _ => ["--rig", "--clip-name", "--contacts", "--cancel", "--action", "--out-dir", "--mod-id",
                "--glb-clip-name", "--length-ms", "--amd", "--act", "--ao"],
        };
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (!key.StartsWith('-'))
            {
                if (input != null) throw new CliUsageException($"Unexpected input '{key}' for {command}.");
                input = key;
                continue;
            }
            if (options.ContainsKey(key)) throw new CliUsageException($"Duplicate option '{key}' for {command}.");
            if (key == "--json") { options.Add(key, "true"); continue; }
            if ((key is not ("--stock" or "--ooz") && !allowed.Contains(key, StringComparer.Ordinal)) ||
                ++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new CliUsageException($"Unknown or incomplete option '{key}' for {command}.");
            options.Add(key, args[i]);
        }
        if (input == null) throw new CliUsageException($"Missing input for {command}.");
        string Required(string key) => options.GetValueOrDefault(key) ?? throw new CliUsageException($"Missing {key}.");
        using var stock = new DirectoryDat64Source(options.GetValueOrDefault("--stock") ??
            Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR") ?? ".");
        string? worker = options.GetValueOrDefault("--ooz") ?? stock.OozWorker;
        bool json = options.ContainsKey("--json");
        void Report(string message, object data) => stdout.WriteLine(json ? JsonSerializer.Serialize(data) : message);
        if (command == "verify-player-rig")
        {
            var info = PoeAstV12Patcher.Verify(File.ReadAllBytes(input), worker);
            byte[]? act = options.TryGetValue("--act", out string? actFile) ? File.ReadAllBytes(actFile) : null;
            string? ao = options.GetValueOrDefault("--ao") ?? (act != null ? ReadAo(act) : null);
            RigContacts? rig = null;
            if (options.TryGetValue("--contacts", out string? file))
            {
                var overlay = AnimationContactsExporter.Read(File.ReadAllBytes(file));
                var matches = overlay.Rigs.Where(kv => ao != null ? kv.Key.Equals(ao, StringComparison.OrdinalIgnoreCase)
                    : overlay.Rigs.Count == 1 || input.Replace('\\', '/').EndsWith(CharacterRigCatalog.Resolve(kv.Key).AstPath, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count != 1) throw new InvalidDataException("Contacts rig missing or ambiguous. Specify --ao.");
                rig = matches[0].Value;
                foreach (var (clipName, item) in rig.Clips ?? [])
                    if (item.Index is uint index ? index >= info.AnimationCount || info.AnimationNames[(int)index] != clipName
                        : !info.AnimationNames.Contains(clipName))
                        throw new InvalidDataException($"Missing or misindexed clip '{clipName}'.");
                foreach (var view in (rig.Views ?? []).Values)
                    if (!info.AnimationNames.Contains(view.Source)) throw new InvalidDataException($"Unknown view source '{view.Source}'.");
            }
            if (options.TryGetValue("--amd", out string? amd)) PoeAmdMerger.Verify(info, PoeAmdFile.Read(File.ReadAllBytes(amd)), rig);
            if (act != null) PoeActPatcher.Verify(act, ao, rig);
            Report($"Verified AST v12, {info.BoneCount} bones, {info.AnimationCount} clips. All chunks and supplied sidecars passed.",
                new { ok = true, version = info.Version, bones = info.BoneCount, clips = info.AnimationCount, ao, amd, actFile });
            return 0;
        }

        byte[] Load(string path) => File.Exists(path) ? File.ReadAllBytes(path) :
            stock.ReadStockAsset(path) ?? throw new InvalidDataException($"Missing stock asset '{path}'.");
        string target = command == "export-character-rig" ? input : Required("--rig");
        bool pathInput = target.EndsWith(".ast", StringComparison.OrdinalIgnoreCase);
        CharacterRig? catalog = pathInput ? CharacterRigCatalog.Players.FirstOrDefault(r =>
            target.Replace('\\', '/').EndsWith(r.AstPath, StringComparison.OrdinalIgnoreCase)) : CharacterRigCatalog.Resolve(target);
        byte[] ast = Load(pathInput ? target : catalog!.AstPath);
        if (command == "export-character-rig")
        {
            string output = Path.GetFullPath(Required("--out"));
            var rig = new PoeAstV12Patcher(ast, worker);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            File.WriteAllBytes(output, rig.ExportRig(options.GetValueOrDefault("--reference-clip")));
            Report($"Exported {rig.Skeleton.Bones.Count} bones to {output}.", new { ok = true, output, bones = rig.Skeleton.Bones.Count });
            return 0;
        }

        if (catalog == null && !options.ContainsKey("--act") && !File.Exists(Path.ChangeExtension(target, "act")))
        {
            var skeleton = new PoeAstV12Patcher(ast, worker).Skeleton;
            catalog = CharacterRigCatalog.Players.FirstOrDefault(r => stock.ReadStockAsset(r.AstPath) is { } bytes &&
                PoeAstWriter.Read(bytes, skipTracks: true).Bones.SequenceEqual(skeleton.Bones));
        }
        byte[] metadata = Load(options.GetValueOrDefault("--amd") ??
            (pathInput && File.Exists(Path.ChangeExtension(target, "amd")) ? Path.ChangeExtension(target, "amd") :
                catalog?.AmdPath ?? Path.ChangeExtension(target, "amd")));
        byte[] actions = Load(options.GetValueOrDefault("--act") ?? catalog?.ActPath ?? Path.ChangeExtension(target, "act"));
        string actor = options.GetValueOrDefault("--ao") ?? catalog?.AoPath ?? ReadAo(actions);
        string directory = Path.GetFullPath(Required("--out-dir"));
        string name = Required("--clip-name");
        static int Ms(string value) => int.TryParse(value, CultureInfo.InvariantCulture, out int ms)
            ? ms : throw new CliUsageException($"Invalid milliseconds '{value}'.");
        var clip = new AnimationClipPatch(name, Path.GetFileName(input),
            options.TryGetValue("--contacts", out var times) ? times.Split(',').Select(Ms).ToArray() : [],
            options.GetValueOrDefault("--glb-clip-name"), options.TryGetValue("--length-ms", out var length) ? Ms(length) : null,
            options.TryGetValue("--cancel", out var cancel) ? Ms(cancel) : null);
        var patch = new AnimationRigPatch([clip]);
        if (options.TryGetValue("--action", out var action))
        {
            if (action.Split(':') is not [var stance, var id]) throw new CliUsageException("Expected --action stance:action.");
            patch = patch with { Actions = new() { [stance] = new() { [id] = [new(name)] } } };
        }
        AnimationPatchDocument? template = null;
        if (options.TryGetValue("--mod-id", out string? mod))
        {
            template = new AnimationPatchDocument(1, mod, new() { [actor] = patch });
            template.Validate();
        }
        var result = AnimationPatchMerger.MergeRig(actor, ast, metadata, actions, () => null,
            [(patch, new Dictionary<string, GlbScene> { [clip.GlbFile] = GlbParser.ParseFile(input) })], worker);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "rig.ast"), result.Ast);
        File.WriteAllBytes(Path.Combine(directory, "rig.amd"), result.Amd);
        File.WriteAllBytes(Path.Combine(directory, Path.GetFileName(catalog?.ActPath ?? Path.ChangeExtension(actor, "act"))), result.Act);
        File.WriteAllBytes(Path.Combine(directory, AnimationContactsExporter.FileName),
            AnimationContactsExporter.Write(new(1, new() { [actor] = result.Contacts })));
        if (template != null)
        {
            string source = Path.Combine(directory, clip.GlbFile);
            StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(input), pathComparison))
                File.Copy(input, source, overwrite: true);
            File.WriteAllBytes(Path.Combine(directory, "player.animpatch.json"), template.Write());
        }
        var timing = result.Contacts.Clips![name];
        Report($"Verified {name} at index {timing.Index}, {timing.LengthMs} ms in {directory}.",
            new { ok = true, directory, name, index = timing.Index, lengthMs = timing.LengthMs });
        return 0;
    }

    private static string ReadAo(byte[] act)
    {
        if (act.Length % 2 != 0) throw new InvalidDataException("Invalid UTF-16LE ACT.");
        string[] fields = Encoding.Unicode.GetString(act).Split('"', 3);
        return fields.Length == 3 ? fields[1] : throw new InvalidDataException("Missing ACT animated_object path.");
    }
}
