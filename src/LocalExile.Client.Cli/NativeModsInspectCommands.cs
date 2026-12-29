using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Client.Waypoint;

namespace LocalExile.Client.Cli;

/// <summary>
/// Implements <c>nativemods inspect &lt;bundles2|ggpk|datc64|mesh|bank|ctl&gt;</c> developer diagnostic commands.
/// </summary>
internal static class NativeModsInspectCommands
{
    private static readonly JsonSerializerOptions JsonOutputOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage(stdout);
            return NativeModsCliApp.ExitSuccess;
        }

        string kind = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        return kind switch
        {
            "bundles2" => RunInspectBundles2(rest, stdout, stderr),
            "ggpk" => RunInspectGgpk(rest, stdout, stderr),
            "datc64" => RunInspectDatc64(rest, stdout, stderr),
            "mesh" => RunInspectMesh(rest, stdout, stderr),
            "bank" => RunInspectBank(rest, stdout, stderr),
            "ctl" => RunInspectCtl(rest, stdout, stderr, cancellationToken),
            _ => throw new CliUsageException($"Unknown inspect target '{args[0]}'. Expected one of: bundles2, ggpk, datc64, mesh, bank, ctl."),
        };
    }

    public static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: nativemods inspect <bundles2|ggpk|datc64|mesh|bank|ctl> <target> [options] [--json]");
        writer.WriteLine();
        writer.WriteLine("Targets:");
        writer.WriteLine("  bundles2 <clientOrBundles2Dir> [--prefix <path>] [--file <virtualPath>] [--limit <N>] [--json]");
        writer.WriteLine("  ggpk <Content.ggpk> [--prefix <path>] [--raw] [--file <virtualPath>] [--limit <N>] [--json]");
        writer.WriteLine("  datc64 <file.datc64> [--table <Name>] [--schema <schema.json>] [--rows <N>] [--find <text>] [--json]");
        writer.WriteLine("  mesh <file.fmt|.smd|.ast|.glb|.pet|.epk|.trl> [--header <file.header>] [--json]");
        writer.WriteLine("  bank <file.bank> [--limit <N>] [--json]");
        writer.WriteLine("  ctl [endpoint] [--port <port>] [--host <127.0.0.1>] [--token <hex>] [--token-file <path>] [--timeout-ms <ms>] [--json]");
    }

    private static int RunInspectBundles2(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? targetDir = null;
        string? prefix = null;
        string? fileQuery = null;
        int limit = 50;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--prefix" or "-p") prefix = RequireValue(args, ref i, arg);
            else if (arg is "--file" or "-f") fileQuery = RequireValue(args, ref i, arg);
            else if (arg is "--limit" or "-n") limit = ParsePositiveInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect bundles2'.");
            else if (targetDir is null) targetDir = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect bundles2'.");
        }

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new CliUsageException("Usage: nativemods inspect bundles2 <clientOrBundles2Dir> [--prefix <path>] [--file <virtualPath>] [--limit <N>] [--json]");
        }

        string resolved = NativeModsCliApp.ResolveStockRootDirectory(targetDir);
        using Bundles2Reader reader = Bundles2Reader.Open(resolved);
        return EmitArchiveInspection("bundles2", resolved, reader, reader.BundleCount, reader.FileCount, isGgpk: false, ggpkVersion: null, ggpkDirCount: null, hasEmbeddedBundles: true, rawOnly: false, prefix, fileQuery, limit, jsonOutput, stdout, stderr);
    }

    private static int RunInspectGgpk(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? ggpkPath = null;
        string? prefix = null;
        string? fileQuery = null;
        bool rawOnly = false;
        int limit = 50;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--prefix" or "-p") prefix = RequireValue(args, ref i, arg);
            else if (arg is "--file" or "-f") fileQuery = RequireValue(args, ref i, arg);
            else if (arg is "--raw") rawOnly = true;
            else if (arg is "--limit" or "-n") limit = ParsePositiveInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect ggpk'.");
            else if (ggpkPath is null) ggpkPath = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect ggpk'.");
        }

        if (string.IsNullOrWhiteSpace(ggpkPath))
        {
            throw new CliUsageException("Usage: nativemods inspect ggpk <Content.ggpk> [--prefix <path>] [--raw] [--file <virtualPath>] [--limit <N>] [--json]");
        }

        string fullPath = Path.GetFullPath(ggpkPath);
        using GgpkReader reader = GgpkReader.Open(fullPath, mountEmbeddedBundles: !rawOnly);
        return EmitArchiveInspection(
            "ggpk",
            fullPath,
            reader,
            bundleCount: reader.HasEmbeddedBundles ? null : 0,
            fileCount: reader.RawFileCount,
            isGgpk: true,
            ggpkVersion: reader.Version,
            ggpkDirCount: reader.DirectoryCount,
            hasEmbeddedBundles: reader.HasEmbeddedBundles,
            rawOnly: rawOnly,
            prefix,
            fileQuery,
            limit,
            jsonOutput,
            stdout,
            stderr);
    }

    private static int EmitArchiveInspection(
        string kind,
        string sourcePath,
        IGameArchiveReader reader,
        int? bundleCount,
        int fileCount,
        bool isGgpk,
        uint? ggpkVersion,
        int? ggpkDirCount,
        bool hasEmbeddedBundles,
        bool rawOnly,
        string? prefix,
        string? fileQuery,
        int limit,
        bool jsonOutput,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (!string.IsNullOrWhiteSpace(fileQuery))
        {
            byte[] data;
            bool found = isGgpk && rawOnly && reader is GgpkReader ggpk
                ? ggpk.TryReadRawFile(fileQuery, out data)
                : reader.TryReadFile(fileQuery, out data);

            if (!found)
            {
                stderr.WriteLine($"File '{fileQuery}' not found in {kind} archive '{sourcePath}'.");
                return NativeModsCliApp.ExitFailure;
            }

            string sha256 = Convert.ToHexStringLower(SHA256.HashData(data));
            string headHex = Convert.ToHexStringLower(data.AsSpan(0, Math.Min(16, data.Length)));
            if (jsonOutput)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    Kind = kind,
                    Source = sourcePath,
                    VirtualPath = fileQuery,
                    SizeBytes = data.Length,
                    Sha256 = sha256,
                    HeadHex = headHex,
                }, JsonOutputOptions));
            }
            else
            {
                stdout.WriteLine($"{kind.ToUpperInvariant()} File '{fileQuery}':");
                stdout.WriteLine($"  Size:   {data.Length.ToString(CultureInfo.InvariantCulture)} bytes");
                stdout.WriteLine($"  SHA256: {sha256}");
                stdout.WriteLine($"  Head:   {headHex}");
            }

            return NativeModsCliApp.ExitSuccess;
        }

        IReadOnlyList<string> paths = isGgpk && rawOnly && reader is GgpkReader ggpkReader
            ? ggpkReader.ListRawPaths(prefix)
            : reader.ListPaths(prefix);
        List<string> sample = paths.Take(limit).ToList();

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                Kind = kind,
                Source = sourcePath,
                GgpkVersion = ggpkVersion,
                DirectoryCount = ggpkDirCount,
                BundleCount = bundleCount,
                FileCount = fileCount,
                HasEmbeddedBundles = hasEmbeddedBundles,
                Prefix = prefix,
                MatchCount = paths.Count,
                Paths = sample,
            }, JsonOutputOptions));
        }
        else
        {
            if (isGgpk)
            {
                stdout.WriteLine($"GGPK v{ggpkVersion} '{sourcePath}': {ggpkDirCount} dir(s), {fileCount} raw file(s), embeddedBundles={hasEmbeddedBundles}");
            }
            else
            {
                stdout.WriteLine($"Bundles2 '{sourcePath}': {bundleCount} bundle(s), {fileCount} indexed file(s)");
            }

            stdout.WriteLine($"  Matches{(string.IsNullOrWhiteSpace(prefix) ? "" : $" (prefix='{prefix}')")}: {paths.Count} (showing {sample.Count})");
            foreach (string p in sample)
            {
                stdout.WriteLine($"    {p}");
            }
        }

        return NativeModsCliApp.ExitSuccess;
    }

    private static int RunInspectDatc64(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? datPath = null;
        string? tableName = null;
        string? schemaPath = null;
        string? findText = null;
        int sampleRows = 5;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--table" or "-t") tableName = RequireValue(args, ref i, arg);
            else if (arg is "--schema") schemaPath = RequireValue(args, ref i, arg);
            else if (arg is "--rows" or "-n") sampleRows = ParseNonNegativeInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--find") findText = RequireValue(args, ref i, arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect datc64'.");
            else if (datPath is null) datPath = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect datc64'.");
        }

        if (string.IsNullOrWhiteSpace(datPath))
        {
            throw new CliUsageException("Usage: nativemods inspect datc64 <file.datc64> [--table <Name>] [--schema <schema.json>] [--rows <N>] [--find <text>] [--json]");
        }

        string fullPath = Path.GetFullPath(datPath);
        Dat64Table table = Dat64Table.Load(fullPath);

        Dat64SchemaRegistry schema = string.IsNullOrWhiteSpace(schemaPath)
            ? Dat64SchemaRegistry.LoadDefault329()
            : Dat64SchemaRegistry.LoadFromFile(schemaPath);

        string inferredName = string.IsNullOrWhiteSpace(tableName)
            ? Path.GetFileNameWithoutExtension(fullPath)
            : tableName;
        schema.TryGetTable(inferredName, out Dat64TableSchema? tableSchema);
        bool strideMatches = tableSchema is not null && tableSchema.RowStride == table.RowStride;
        bool isAppendable = Dat64SchemaRegistry.AppendableRegistryTables.Contains(inferredName);

        var rowSamples = new List<Dictionary<string, object?>>();
        if (tableSchema is not null && strideMatches && sampleRows > 0)
        {
            for (int r = 0; r < table.RowCount && rowSamples.Count < sampleRows; r++)
            {
                var rowDict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["_row"] = r };
                bool matchedFind = string.IsNullOrWhiteSpace(findText);

                foreach (Dat64ColumnSchema col in tableSchema.Columns)
                {
                    if (col.Offset + col.Size > table.RowStride)
                    {
                        continue;
                    }

                    object? val = ReadPreviewValue(table, r, col);
                    rowDict[col.Name] = val;
                    if (!matchedFind && val is not null &&
                        val.ToString()!.Contains(findText!, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedFind = true;
                    }
                }

                if (matchedFind)
                {
                    rowSamples.Add(rowDict);
                }
            }
        }

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                Path = fullPath,
                TableName = inferredName,
                table.RowCount,
                table.RowStride,
                VariableSectionBytes = table.VariableSection.Length,
                SchemaFound = tableSchema is not null,
                SchemaStride = tableSchema?.RowStride,
                StrideMatches = strideMatches,
                IsAppendable = isAppendable,
                Columns = tableSchema?.Columns.Select(c => new { c.Name, Type = c.Type.ToString(), c.Offset, c.IsArray, c.IsInterval, c.ReferenceTable }),
                SampleRows = rowSamples,
            }, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine($"DATC64 '{inferredName}' ({fullPath}):");
            stdout.WriteLine($"  Rows:      {table.RowCount.ToString(CultureInfo.InvariantCulture)}");
            stdout.WriteLine($"  Stride:    {table.RowStride.ToString(CultureInfo.InvariantCulture)} bytes (varSection={table.VariableSection.Length.ToString(CultureInfo.InvariantCulture)} bytes)");
            stdout.WriteLine($"  Schema:    {(tableSchema is null ? "not found" : $"{tableSchema.Columns.Count} cols, stride={tableSchema.RowStride} ({(strideMatches ? "MATCH" : "MISMATCH")})")}, appendable={isAppendable}");
            if (tableSchema is not null)
            {
                foreach (Dat64ColumnSchema col in tableSchema.Columns.Take(20))
                {
                    string suffix = (col.IsArray ? "[]" : "") + (col.IsInterval ? "[2]" : "");
                    string target = col.ReferenceTable is not null ? $" -> {col.ReferenceTable}" : "";
                    stdout.WriteLine($"    +{col.Offset,3}: {col.Name} ({col.Type}{suffix}{target})");
                }

                if (tableSchema.Columns.Count > 20)
                {
                    stdout.WriteLine($"    ... (+{tableSchema.Columns.Count - 20} more columns)");
                }
            }

            if (rowSamples.Count > 0)
            {
                stdout.WriteLine($"  Sample rows ({rowSamples.Count}):");
                foreach (var row in rowSamples)
                {
                    string summary = string.Join(", ", row.Take(6).Select(kv => $"{kv.Key}={FormatCell(kv.Value)}"));
                    stdout.WriteLine($"    {summary}");
                }
            }
        }

        _ = stderr;
        return NativeModsCliApp.ExitSuccess;
    }

    private static int RunInspectMesh(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? inputPath = null;
        string? headerPath = null;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--header") headerPath = RequireValue(args, ref i, arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect mesh'.");
            else if (inputPath is null) inputPath = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect mesh'.");
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            throw new CliUsageException("Usage: nativemods inspect mesh <file.fmt|.smd|.ast|.glb|.pet|.epk|.trl> [--header <file.header>] [--json]");
        }

        string fullPath = Path.GetFullPath(inputPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Asset file not found: '{fullPath}'.", fullPath);
        }

        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(headerPath) && File.Exists(fullPath + ".header"))
        {
            headerPath = fullPath + ".header";
        }

        switch (ext)
        {
            case ".fmt":
                {
                    byte[] data = File.ReadAllBytes(fullPath);
                    FmtValidationInfo info = !string.IsNullOrWhiteSpace(headerPath)
                        ? PoeFmtWriter.Validate(data, File.ReadAllBytes(headerPath))
                        : PoeFmtWriter.Inspect(data);

                    if (jsonOutput)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(info, JsonOutputOptions));
                    }
                    else
                    {
                        stdout.WriteLine($"FMT v{info.Version} (lver={info.LodVersion}, flags=0x{info.Flags:X}): {info.VertexCount} verts, {info.TriangleCount} tris, {info.Shapes.Count} shape(s), {info.AttachmentCount} attachment(s)");
                        foreach (PoeFmtShape s in info.Shapes)
                        {
                            stdout.WriteLine($"  Shape '{s.Name}': [{s.FirstIndex}..+{s.IndexCount}) mat='{s.MaterialPath}'");
                        }
                    }

                    return NativeModsCliApp.ExitSuccess;
                }

            case ".smd":
                {
                    byte[] data = File.ReadAllBytes(fullPath);
                    SmdValidationInfo info = !string.IsNullOrWhiteSpace(headerPath) && data.Length > 0 && data[0] == 3
                        ? PoeSmdWriter.Validate(data, File.ReadAllBytes(headerPath))
                        : PoeSmdWriter.Inspect(data);

                    if (jsonOutput)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(info, JsonOutputOptions));
                    }
                    else
                    {
                        stdout.WriteLine($"SMD v{info.Version}: {info.VertexCount} verts, {info.TriangleCount} tris, {info.Shapes.Count} shape(s)");
                        foreach (PoeShapeRange s in info.Shapes)
                        {
                            stdout.WriteLine($"  Shape '{s.Name}': [{s.FirstIndex}..+{s.IndexCount})");
                        }
                    }

                    return NativeModsCliApp.ExitSuccess;
                }

            case ".ast":
                {
                    byte[] astData = File.ReadAllBytes(fullPath);
                    AstSkeleton skel;
                    string? trackError = null;
                    try
                    {
                        skel = PoeAstWriter.Read(astData);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        // Bones and clip headers are still readable when only the tracks cannot be decoded or are unsupported.
                        trackError = ex.Message;
                        skel = PoeAstWriter.Read(astData, skipTracks: true);
                    }

                    if (jsonOutput)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(new
                        {
                            skel.Version,
                            BoneCount = skel.Bones.Count,
                            AnimationCount = skel.Animations.Count,
                            skel.LightCount,
                            TrackError = trackError,
                            Bones = skel.Bones.Select((b, idx) => new { Index = idx, b.Name, b.ParentIndex }),
                            Animations = skel.Animations.Select(a => new { a.Name, a.Fps, Playback = ((char)a.Playback).ToString(), TrackCount = trackError is null ? a.Tracks.Count : (int?)null }),
                        }, JsonOutputOptions));
                    }
                    else
                    {
                        stdout.WriteLine($"AST v{skel.Version}: {skel.Bones.Count} bone(s), {skel.Animations.Count} animation(s), {skel.LightCount} light(s)");
                        if (trackError is not null)
                        {
                            stdout.WriteLine($"  Tracks not read: {trackError}");
                        }

                        foreach (AstAnimationClip anim in skel.Animations)
                        {
                            string tracks = trackError is null ? anim.Tracks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?";
                            stdout.WriteLine($"  Anim '{anim.Name}': fps={anim.Fps}, tracks={tracks}");
                        }
                    }

                    return NativeModsCliApp.ExitSuccess;
                }

            case ".glb":
                {
                    GlbScene scene = GlbParser.ParseFile(fullPath);
                    int verts = scene.Primitives.Sum(p => p.Positions.Length);
                    int tris = scene.Primitives.Sum(p => p.Indices.Length / 3);
                    if (jsonOutput)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(new
                        {
                            Format = "glb",
                            PrimitiveCount = scene.Primitives.Count,
                            VertexCount = verts,
                            TriangleCount = tris,
                            ImageCount = scene.Images.Count,
                            NodeCount = scene.Nodes?.Count ?? 0,
                            SkinCount = scene.Skins?.Count ?? 0,
                            AnimationCount = scene.Animations?.Count ?? 0,
                            Materials = scene.Materials.Select(m => new
                            {
                                m.Name,
                                m.AlphaMode,
                                m.AlphaCutoff,
                                m.DoubleSided,
                                m.BaseColorImageIndex,
                                m.NormalImageIndex,
                                m.MetallicRoughnessImageIndex,
                                m.OcclusionImageIndex,
                                m.EmissiveImageIndex,
                                m.MetallicFactor,
                                m.RoughnessFactor,
                            }),
                        }, JsonOutputOptions));
                    }
                    else
                    {
                        stdout.WriteLine($"GLB '{fullPath}': {scene.Primitives.Count} primitive(s), {verts} verts, {tris} tris, {scene.Materials.Count} material(s), {scene.Images.Count} image(s)");
                        foreach (GlbMaterial m in scene.Materials)
                        {
                            stdout.WriteLine($"  Material '{m.Name}': alpha={m.AlphaMode} (cutoff={m.AlphaCutoff:0.##}), baseColor={m.BaseColorImageIndex}, normal={m.NormalImageIndex}, mr={m.MetallicRoughnessImageIndex}, occ={m.OcclusionImageIndex}, emissive={m.EmissiveImageIndex}");
                        }
                    }

                    return NativeModsCliApp.ExitSuccess;
                }

            case ".pet" or ".epk" or ".trl":
                {
                    // as the game gets it, the same check `validate` makes
                    VfxValidationResult vfx = DualModPackageValidator.ValidateVfxAsDelivered(fullPath);
                    if (jsonOutput)
                    {
                        stdout.WriteLine(JsonSerializer.Serialize(vfx, JsonOutputOptions));
                    }
                    else
                    {
                        stdout.WriteLine($"VFX .{vfx.Format} '{fullPath}': valid={vfx.IsValid}, materials={vfx.ReferencedMaterials.Count}, errors={vfx.Errors.Count}, warnings={vfx.Warnings.Count}");
                        foreach (string m in vfx.ReferencedMaterials)
                        {
                            stdout.WriteLine($"  Material: {m}");
                        }

                        foreach (string file in vfx.ReferencedFiles)
                        {
                            stdout.WriteLine($"  File: {file}");
                        }

                        foreach (string warning in vfx.Warnings)
                        {
                            stdout.WriteLine($"  [WARN] {warning}");
                        }

                        foreach (string err in vfx.Errors)
                        {
                            stderr.WriteLine($"  [ERROR] {err}");
                        }
                    }

                    return vfx.IsValid ? NativeModsCliApp.ExitSuccess : NativeModsCliApp.ExitFailure;
                }

            default:
                throw new CliUsageException($"Unsupported mesh/VFX extension '{ext}'. Expected .fmt, .smd, .ast, .glb, .pet, .epk, or .trl.");
        }
    }

    private static int RunInspectBank(string[] args, TextWriter stdout, TextWriter stderr)
    {
        string? bankPath = null;
        int limit = 50;
        bool jsonOutput = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--limit" or "-n") limit = ParsePositiveInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect bank'.");
            else if (bankPath is null) bankPath = arg;
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect bank'.");
        }

        if (string.IsNullOrWhiteSpace(bankPath))
        {
            throw new CliUsageException("Usage: nativemods inspect bank <file.bank> [--limit <N>] [--json]");
        }

        string fullPath = Path.GetFullPath(bankPath);
        FmodBankInfo info = FmodBankInspector.InspectFile(fullPath);

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                Path = fullPath,
                info.FormatVersion,
                info.CompatVersion,
                info.BankGuid,
                info.IsStringsBank,
                info.StringTableVersion,
                info.StringTableBytes,
                EventCount = info.EventGuids.Count,
                EventGuids = info.EventGuids.Take(limit),
                info.SoundBank,
                info.TopLevelChunks,
                info.FileSizeBytes,
            }, JsonOutputOptions));
        }
        else
        {
            stdout.WriteLine($"FMOD Bank '{fullPath}' ({info.FileSizeBytes.ToString(CultureInfo.InvariantCulture)} bytes):");
            stdout.WriteLine($"  FEV Version:  {info.FormatVersion} (compat {info.CompatVersion})");
            stdout.WriteLine($"  Bank GUID:    {(info.BankGuid.HasValue ? info.BankGuid.Value.ToString("B") : "<none>")}");
            stdout.WriteLine($"  Strings Bank: {info.IsStringsBank}{(info.IsStringsBank ? $" (STDT v{info.StringTableVersion}, {info.StringTableBytes} bytes)" : "")}");
            stdout.WriteLine($"  Events:       {info.EventGuids.Count}");
            foreach (Guid g in info.EventGuids.Take(limit))
            {
                stdout.WriteLine($"    {{{g}}}");
            }

            if (info.SoundBank is { } sb)
            {
                stdout.WriteLine($"  FSB5 Audio:   v{sb.Version}, {sb.SampleCount} sample(s), mode={sb.ModeName} ({sb.Mode}), data={sb.DataBytes} bytes");
                foreach (string name in sb.SampleNames.Take(limit))
                {
                    stdout.WriteLine($"    Sample: {name}");
                }
            }
        }

        _ = stderr;
        return NativeModsCliApp.ExitSuccess;
    }

    private static int RunInspectCtl(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string endpoint = "health";
        string host = "127.0.0.1";
        int port = int.TryParse(Environment.GetEnvironmentVariable("LECE_CTL_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int envPort) && envPort > 0
            ? envPort
            : 29090;
        string? token = Environment.GetEnvironmentVariable("LECE_CTL_TOKEN");
        bool tokenFromAmbient = !string.IsNullOrWhiteSpace(token);
        string? tokenFile = null;
        int timeoutMs = 5000;
        bool jsonOutput = false;
        bool allowRemoteToken = false;
        bool endpointSet = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "--port" or "-p") port = ParsePositiveInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--host") host = RequireValue(args, ref i, arg);
            else if (arg is "--token")
            {
                token = RequireValue(args, ref i, arg);
                tokenFromAmbient = false;
            }
            else if (arg is "--token-file")
            {
                tokenFile = RequireValue(args, ref i, arg);
                tokenFromAmbient = false;
            }
            else if (arg is "--timeout-ms") timeoutMs = ParsePositiveInt(RequireValue(args, ref i, arg), arg);
            else if (arg is "--json") jsonOutput = true;
            else if (arg is "--allow-remote-token") allowRemoteToken = true;
            else if (arg.StartsWith('-')) throw new CliUsageException($"Unrecognized option '{arg}' for 'inspect ctl'.");
            else if (!endpointSet) { endpoint = arg; endpointSet = true; }
            else throw new CliUsageException($"Unexpected positional argument '{arg}' for 'inspect ctl'.");
        }

        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            token = File.ReadAllText(tokenFile).Trim();
        }
        else if (string.IsNullOrWhiteSpace(token))
        {
            string candidate = Path.Combine(Path.GetTempPath(), $"lece-ctl-{port}.token");
            if (File.Exists(candidate))
            {
                token = File.ReadAllText(candidate).Trim();
                tokenFromAmbient = !string.IsNullOrWhiteSpace(token);
            }
        }

        if (tokenFromAmbient && !string.IsNullOrWhiteSpace(token) && !allowRemoteToken && !IsLoopbackHost(host))
        {
            stderr.WriteLine(
                $"Error: Refusing to auto-send ambient control token to non-loopback host '{host}'. " +
                "Pass --allow-remote-token or provide --token/--token-file explicitly.");
            return NativeModsCliApp.ExitFailure;
        }

        string normalizedEndpoint = endpoint.TrimStart('/');
        string uri = $"http://{host}:{port}/{normalizedEndpoint}";

        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        HttpResponseMessage resp;
        try
        {
            resp = http.Send(req, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            stderr.WriteLine($"Error querying LECE control server at '{uri}': {ex.Message}");
            return NativeModsCliApp.ExitFailure;
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            stderr.WriteLine($"Timed out querying LECE control server at '{uri}': {ex.Message}");
            return NativeModsCliApp.ExitFailure;
        }

        using (resp)
        {
            string body = resp.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            int statusCode = (int)resp.StatusCode;

            if (jsonOutput)
            {
                object? parsedBody = null;
                try
                {
                    parsedBody = JsonSerializer.Deserialize<JsonElement>(body);
                }
                catch (JsonException)
                {
                    parsedBody = body;
                }

                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    Endpoint = normalizedEndpoint,
                    Uri = uri,
                    StatusCode = statusCode,
                    Success = resp.IsSuccessStatusCode,
                    Body = parsedBody,
                }, JsonOutputOptions));
            }
            else
            {
                stdout.WriteLine($"HTTP {statusCode} {uri}");
                stdout.WriteLine(TryPrettyPrintJson(body));
            }

            return resp.IsSuccessStatusCode ? NativeModsCliApp.ExitSuccess : NativeModsCliApp.ExitFailure;
        }
    }

    internal static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string trimmed = host.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 2)
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    private static object? ReadPreviewValue(Dat64Table table, int row, Dat64ColumnSchema col)
    {
        if (col.IsArray)
        {
            ulong count = table.ReadUInt64(row, col.Offset);
            return $"[{count} item(s)]";
        }

        if (col.IsInterval)
        {
            return col.Type switch
            {
                Dat64ColumnType.I8 => ToPairString(table.ReadSByteInterval(row, col.Offset)),
                Dat64ColumnType.U8 => ToPairString(table.ReadByteInterval(row, col.Offset)),
                Dat64ColumnType.I16 => ToPairString(table.ReadInt16Interval(row, col.Offset)),
                Dat64ColumnType.U16 => ToPairString(table.ReadUInt16Interval(row, col.Offset)),
                Dat64ColumnType.I32 => ToPairString(table.ReadInt32Interval(row, col.Offset)),
                Dat64ColumnType.U32 => ToPairString(table.ReadUInt32Interval(row, col.Offset)),
                Dat64ColumnType.I64 => ToPairString(table.ReadInt64Interval(row, col.Offset)),
                Dat64ColumnType.U64 => ToPairString(table.ReadUInt64Interval(row, col.Offset)),
                Dat64ColumnType.F32 => ToPairString(table.ReadSingleInterval(row, col.Offset)),
                Dat64ColumnType.F64 => ToPairString(table.ReadDoubleInterval(row, col.Offset)),
                Dat64ColumnType.String => $"[{table.ReadString(row, col.Offset)}, {table.ReadString(row, col.Offset + 8)}]",
                _ => "[interval]",
            };
        }

        return col.Type switch
        {
            Dat64ColumnType.String => table.ReadString(row, col.Offset),
            Dat64ColumnType.Bool => table.ReadBool(row, col.Offset),
            Dat64ColumnType.I8 => table.ReadSByte(row, col.Offset),
            Dat64ColumnType.U8 => table.ReadByte(row, col.Offset),
            Dat64ColumnType.I16 => table.ReadInt16(row, col.Offset),
            Dat64ColumnType.U16 => table.ReadUInt16(row, col.Offset),
            Dat64ColumnType.I32 or Dat64ColumnType.EnumRow => table.ReadInt32(row, col.Offset),
            Dat64ColumnType.U32 => table.ReadUInt32(row, col.Offset),
            Dat64ColumnType.I64 => table.ReadInt64(row, col.Offset),
            Dat64ColumnType.U64 => table.ReadUInt64(row, col.Offset),
            Dat64ColumnType.F32 => table.ReadSingle(row, col.Offset),
            Dat64ColumnType.F64 => table.ReadDouble(row, col.Offset),
            Dat64ColumnType.Row => table.ReadRow(row, col.Offset),
            Dat64ColumnType.ForeignRow => table.ReadForeignRow(row, col.Offset),
            _ => null,
        };
    }

    private static string ToPairString<T>((T Min, T Max) pair) => $"[{pair.Min}, {pair.Max}]";

    private static string FormatCell(object? value) => value switch
    {
        null => "null",
        string s => s.Length > 48 ? $"\"{s[..45]}...\"" : $"\"{s}\"",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
    };

    private static string TryPrettyPrintJson(string raw)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, JsonOutputOptions);
        }
        catch (JsonException)
        {
            return raw;
        }
    }

    private static string RequireValue(string[] args, ref int index, string flagName)
    {
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            throw new CliUsageException($"Option '{flagName}' requires a value.");
        }

        index++;
        return args[index];
    }

    private static int ParsePositiveInt(string raw, string flagName)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v <= 0)
        {
            throw new CliUsageException($"Option '{flagName}' requires a positive integer (got '{raw}').");
        }

        return v;
    }

    private static int ParseNonNegativeInt(string raw, string flagName)
    {
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) || v < 0)
        {
            throw new CliUsageException($"Option '{flagName}' requires a non-negative integer (got '{raw}').");
        }

        return v;
    }
}
