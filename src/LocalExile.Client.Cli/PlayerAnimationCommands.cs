using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Animation;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;

namespace LocalExile.Client.Cli;

internal static partial class PlayerAnimationCommands
{
    [GeneratedRegex("""//[^\r\n]*|"(?:[^"\\]|\\.)*"|[\w.-]+|[{}=;]""")]
    private static partial Regex ActTokens();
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
        string stockDir = options.GetValueOrDefault("--stock") is { Length: > 0 } stockOpt ? stockOpt
            : Environment.GetEnvironmentVariable("LOCALEXILE_STOCK_CLIENT_DIR") is { Length: > 0 } envStock ? envStock : ".";
        using var stock = new DirectoryDat64Source(stockDir, options.GetValueOrDefault("--ooz"));
        string? worker = stock.OozWorker;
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
                string normInput = input.Replace('\\', '/');
                var matches = overlay.Rigs.Where(kv => ao != null
                    ? kv.Key.Equals(ao, StringComparison.OrdinalIgnoreCase)
                    : overlay.Rigs.Count == 1 || CharacterRigCatalog.Players.Any(r =>
                        r.AoPath.Equals(kv.Key, StringComparison.OrdinalIgnoreCase) &&
                        normInput.EndsWith(r.AstPath, StringComparison.OrdinalIgnoreCase))).ToList();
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

        byte[] LoadStock(string path) =>
            stock.ReadStockAsset(path) ?? throw new InvalidDataException($"Missing stock asset '{path}'.");
        string target = command == "export-character-rig" ? input : Required("--rig");
        bool pathInput = target.EndsWith(".ast", StringComparison.OrdinalIgnoreCase);
        CharacterRig? catalog = pathInput ? CharacterRigCatalog.Players.FirstOrDefault(r =>
            target.Replace('\\', '/').EndsWith(r.AstPath, StringComparison.OrdinalIgnoreCase)) : CharacterRigCatalog.Resolve(target);
        bool targetOnDisk = pathInput && File.Exists(target);
        byte[] ast = !pathInput
            ? LoadStock(catalog!.AstPath)
            : targetOnDisk
                ? File.ReadAllBytes(target)
                : catalog != null && target.Replace('\\', '/').Equals(catalog.AstPath, StringComparison.OrdinalIgnoreCase)
                    ? LoadStock(catalog.AstPath)
                    : throw new FileNotFoundException($"Missing animation asset '{target}'.", target);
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
        string? targetDir = targetOnDisk ? Path.GetDirectoryName(Path.GetFullPath(target)) : null;
        byte[] metadata = options.TryGetValue("--amd", out string? amdPath) ? File.ReadAllBytes(amdPath)
            : targetOnDisk && File.Exists(Path.ChangeExtension(target, "amd")) ? File.ReadAllBytes(Path.ChangeExtension(target, "amd"))
            : catalog != null ? LoadStock(catalog.AmdPath)
            : File.ReadAllBytes(Path.ChangeExtension(target, "amd"));
        string? siblingCatalogAct = targetDir != null && catalog != null
            ? Path.Combine(targetDir, Path.GetFileName(catalog.ActPath)) : null;
        byte[] actions = options.TryGetValue("--act", out string? actPath) ? File.ReadAllBytes(actPath)
            : siblingCatalogAct != null && File.Exists(siblingCatalogAct) ? File.ReadAllBytes(siblingCatalogAct)
            : targetOnDisk && File.Exists(Path.ChangeExtension(target, "act")) ? File.ReadAllBytes(Path.ChangeExtension(target, "act"))
            : catalog != null ? LoadStock(catalog.ActPath)
            : File.ReadAllBytes(Path.ChangeExtension(target, "act"));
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
        CharacterRig? controllerRig = catalog ?? CharacterRigCatalog.Players.FirstOrDefault(r =>
            r.AoPath.Equals(actor, StringComparison.OrdinalIgnoreCase));
        var result = AnimationPatchMerger.MergeRig(actor, ast, metadata, actions,
            () => controllerRig != null ? stock.ReadStockAsset(controllerRig.ControllerPath) : null,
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
        var tokens = ActTokens().Matches(Encoding.Unicode.GetString(act))
            .Where(m => !m.Value.StartsWith("//", StringComparison.Ordinal)).Take(3).ToArray();
        return tokens.Length >= 3 && tokens[0].Value == "animated_object" && tokens[1].Value.StartsWith('"')
            ? tokens[1].Value.Trim('"')
            : throw new InvalidDataException("Missing ACT animated_object path.");
    }
}
