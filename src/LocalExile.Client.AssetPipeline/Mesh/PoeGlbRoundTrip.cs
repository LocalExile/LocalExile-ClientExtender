using System.Numerics;

namespace LocalExile.Client.AssetPipeline.Mesh;

/// <summary>Result of one stock → glb → PoE round trip. <see cref="Status"/> is PASS, FAIL or SKIP.</summary>
public sealed record PoeGlbRoundTripReport(
    string File,
    string Status,
    string Detail,
    int Vertices = 0,
    int Triangles = 0,
    int Bones = 0,
    int Clips = 0,
    float MaxPositionError = 0f,
    float MaxNormalAngleDegrees = 0f,
    float MaxWeightError = 0f,
    float MaxBindError = 0f,
    float MaxKeyError = 0f,
    bool Stable = false,
    float MaxUvError = 0f,
    float MaxKeyRotationDegrees = 0f,
    float MaxRestPoseError = 0f,
    string Warnings = "");

/// <summary>
/// Checks that <see cref="PoeToGlbExporter"/> and the glb importers (<see cref="GlbToSmdConverter"/>,
/// <see cref="GlbToFmtConverter"/>) are inverses on a real asset: the stock mesh is exported to glb and converted
/// back, then compared corner by corner (positions, normals, UVs, skin weights by bone name), bone by bone (parent
/// and local bind matrix) and key by key (time in seconds and value). A second export/import of the converted asset
/// must then reproduce the same <c>.smd</c>/<c>.fmt</c>/<c>.ast</c> bytes.
/// </summary>
public static class PoeGlbRoundTrip
{
    public const float PositionTolerance = 1e-5f; // relative to max(1, |position|); stock positions are float32
    public const float UvTolerance = 1e-5f;
    public const float NormalAngleToleranceDegrees = 2f; // PoE stores normals as signed bytes.
    public const float WeightTolerance = 2f / 255f;
    public const float BindTolerance = 1e-3f;
    public const float KeyTolerance = 1e-3f; // key times (s), translations (relative) and scales
    public const float KeyRotationToleranceDegrees = 0.05f;
    public const float RestPoseTolerance = 1e-3f; // |world(node TRS chain) * inverse bind - I|
    public const float StableFloatTolerance = 1e-4f; // deep rigs (80+ bones) drift ~1e-5 through world/inverse-bind products

    /// <summary>Detail prefix of SKIP reports whose rig.ast tracks could not be decoded (no Oodle decoder given).</summary>
    public const string NeedsOozPrefix = "rig.ast tracks need an Oodle decoder (--ooz): ";

    /// <summary>Round-trips every <c>.smd</c> and <c>.fmt</c> under <paramref name="corpusDirectory"/>.</summary>
    public static IReadOnlyList<PoeGlbRoundTripReport> CheckCorpus(
        string corpusDirectory,
        Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor = null)
    {
        var reports = new List<PoeGlbRoundTripReport>();
        foreach (string file in Directory.EnumerateFiles(corpusDirectory, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".smd", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".fmt", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase))
        {
            reports.Add(CheckFile(file, oodleDecompressor));
        }

        return reports;
    }

    /// <summary>Round-trips one <c>.smd</c> (with the sibling <c>rig.ast</c> when present) or <c>.fmt</c>.</summary>
    public static PoeGlbRoundTripReport CheckFile(string file, Func<ReadOnlyMemory<byte>, int, byte[]>? oodleDecompressor = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                throw new ArgumentException("File path cannot be empty.", nameof(file));
            }

            bool isSmd = file.EndsWith(".smd", StringComparison.OrdinalIgnoreCase);
            bool isFmt = file.EndsWith(".fmt", StringComparison.OrdinalIgnoreCase);
            if (!isSmd && !isFmt)
            {
                throw new ArgumentException($"Unsupported mesh extension '{Path.GetExtension(file)}' (expected .smd or .fmt).", nameof(file));
            }

            byte[] data = File.ReadAllBytes(file);
            if (data.Length == 0 || !(isSmd ? data[0] is 1 or 3 : data[0] is >= 6 and <= PoeFmtWriter.FmtVersion))
            {
                return new PoeGlbRoundTripReport(file, "SKIP", $"{(isSmd ? "SMD" : "FMT")} v{(data.Length > 0 ? data[0] : 0)} is not readable (only {(isSmd ? "v1 and v3" : "v6 to v9")}).");
            }

            string? ast = isSmd ? FindSiblingRigAst(file) : null;

            PoeGlbSource source;
            try
            {
                source = PoeGlbSourceLoader.Load(file, ast, oodleDecompressor: oodleDecompressor);
            }
            catch (InvalidDataException ex) when (PoeAstWriter.IsTracksNotDecoded(ex, out bool decoderMissing) && decoderMissing)
            {
                return new PoeGlbRoundTripReport(file, "SKIP", $"{NeedsOozPrefix}{ex.Message}");
            }
            catch (NotSupportedException ex)
            {
                // e.g. light animation tracks: export-glb refuses them, so there is nothing to round-trip.
                return new PoeGlbRoundTripReport(file, "SKIP", $"unsupported: {ex.Message}");
            }

            if (isFmt && data[0] < PoeFmtWriter.FmtVersion && source.Mesh.Indices.Count == 0)
            {
                return new PoeGlbRoundTripReport(file, "SKIP", "Legacy FMT has no triangles.");
            }

            return Check(file, source);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // One unreadable asset must not abort a corpus run.
            return new PoeGlbRoundTripReport(file ?? string.Empty, "FAIL", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? FindSiblingRigAst(string meshFile)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(meshFile)) ?? ".";
        string exact = Path.Combine(dir, "rig.ast");
        if (System.IO.File.Exists(exact))
        {
            return exact;
        }

        if (!Directory.Exists(dir))
        {
            return null;
        }

        return Directory.EnumerateFiles(dir)
            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "rig.ast", StringComparison.OrdinalIgnoreCase));
    }

    private static PoeGlbRoundTripReport Check(string file, PoeGlbSource source)
    {
        var problems = new List<string>();
        PoeGlbMeshInput stock = source.Mesh;
        AstSkeleton? stockSkel = source.Skeleton;

        var warnings = new List<string>();
        if (stockSkel is null && file.EndsWith(".smd", StringComparison.OrdinalIgnoreCase))
        {
            // Without the skeleton the skinned mesh goes through the static .fmt path, so only geometry is compared.
            warnings.Add("no sibling rig.ast: weights, bones and clips not checked (mesh only)");
        }

        // Material sourcing problems (no/ambiguous/broken .sm, unreadable texture) mean the file was checked without them.
        warnings.AddRange(source.Notices.Where(n => n.StartsWith("No .sm given", StringComparison.Ordinal)
            || n.StartsWith("Skipped '", StringComparison.Ordinal)
            || n.StartsWith("Material '", StringComparison.Ordinal)));

        (PoeGlbMeshInput back, AstSkeleton? backSkel, _, _, GlbScene scene) = ExportAndImport(stock, stockSkel, source.BaseColorPngByMaterial, source.AlphaMaskMaterials);

        float posErr = 0f, uvErr = 0f, nrmErr = 0f, wErr = 0f, bindErr = 0f, keyErr = 0f, rotErr = 0f;
        float restErr = RestPoseError(scene);
        CompareMesh(stock, stockSkel, back, backSkel, problems, warnings, ref posErr, ref uvErr, ref nrmErr, ref wErr);
        CompareAttachments(stock.Attachments, back.Attachments, problems, warnings, ref posErr);
        if (stockSkel is not null)
        {
            CompareSkeleton(stockSkel, backSkel!, problems, warnings, ref bindErr, ref keyErr, ref rotErr);
        }

        // The converted asset must be a fixed point of export + import. The first import re-quantizes stock normals
        // (signed bytes, not always unit length) and derives tangents from them, so compare the second and third cycles.
        (PoeGlbMeshInput back2, AstSkeleton? backSkel2, byte[] meshBytes2, byte[]? astBytes2, _) = ExportAndImport(back, backSkel, null);
        (_, AstSkeleton? backSkel3, byte[] meshBytes3, byte[]? astBytes3, _) = ExportAndImport(back2, backSkel2, null);
        int meshDiff = FirstDifference(meshBytes2, meshBytes3);
        bool stable = meshDiff < 0;
        if (meshDiff >= 0)
        {
            problems.Add($"third export/import changed the mesh bytes ({meshBytes2.Length} -> {meshBytes3.Length}, first difference at byte {meshDiff})");
        }

        string astNote = string.Empty;
        if (astBytes2 is not null && FirstDifference(astBytes2, astBytes3!) >= 0)
        {
            // Bind matrices pass through inverse bind matrices and TRS decomposition, so the last float bits may drift.
            var driftProblems = new List<string>();
            float driftBind = 0f, driftKey = 0f, driftRot = 0f;
            CompareSkeleton(backSkel2!, backSkel3!, driftProblems, [], ref driftBind, ref driftKey, ref driftRot);
            if (driftProblems.Count > 0 || ExceedsTolerance(driftBind, StableFloatTolerance) || ExceedsTolerance(driftKey, StableFloatTolerance) || ExceedsTolerance(driftRot, KeyRotationToleranceDegrees))
            {
                stable = false;
                problems.Add($"third export/import changed the .ast beyond float rounding (bind {driftBind:G3}, keys {driftKey:G3}{(driftProblems.Count > 0 ? "; " + driftProblems[0] : string.Empty)})");
            }
            else
            {
                astNote = $".ast stable within {MathF.Max(driftBind, driftKey):G2} (float rounding)";
            }
        }

        AppendToleranceProblems(posErr, uvErr, nrmErr, wErr, bindErr, keyErr, rotErr, restErr, problems);

        return new PoeGlbRoundTripReport(
            file,
            problems.Count == 0 ? "PASS" : "FAIL",
            problems.Count == 0
                ? string.Join("; ", new[] { source.LodCount > 1 ? $"LOD 0 of {source.LodCount}" : string.Empty, astNote }.Where(s => s.Length > 0))
                : string.Join("; ", problems.Take(5)),
            stock.Positions.Count,
            stock.Indices.Count / 3,
            stockSkel?.Bones.Count ?? 0,
            stockSkel?.Animations.Count ?? 0,
            posErr,
            nrmErr,
            wErr,
            bindErr,
            keyErr,
            stable,
            uvErr,
            rotErr,
            restErr,
            string.Join("; ", warnings));
    }

    /// <summary>
    /// Attachment points must come back with the same names, order and points (folded into the position error).
    /// Names export-glb cannot carry (a repeated name; a name with other characters) are warnings.
    /// </summary>
    internal static void CompareAttachments(
        IReadOnlyList<PoeFmtAttachment> stock,
        IReadOnlyList<PoeFmtAttachment> back,
        List<string> problems,
        List<string> warnings,
        ref float posErr)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var expected = new List<PoeFmtAttachment>();
        foreach (PoeFmtAttachment att in stock)
        {
            if (!GlbToFmtConverter.IsValidAttachmentName(att.Name) || !seen.Add(att.Name))
            {
                warnings.Add($"attachment '{att.Name}' not carried by glTF (repeated name or unsupported characters)");
                continue;
            }

            if (att.Flags != GlbToFmtConverter.AttachmentFlags)
            {
                warnings.Add($"attachment '{att.Name}' flags {att.Flags} come back as {GlbToFmtConverter.AttachmentFlags}");
            }

            expected.Add(att);
        }

        if (expected.Count != back.Count)
        {
            problems.Add($"attachment count {expected.Count} -> {back.Count}");
            return;
        }

        for (int i = 0; i < expected.Count; i++)
        {
            if (!string.Equals(expected[i].Name, back[i].Name, StringComparison.Ordinal) || expected[i].Points.Count != back[i].Points.Count)
            {
                problems.Add($"attachment {i} '{expected[i].Name}' ({expected[i].Points.Count} pt) came back as '{back[i].Name}' ({back[i].Points.Count} pt)");
                continue;
            }

            for (int p = 0; p < expected[i].Points.Count; p++)
            {
                Vector3 a = expected[i].Points[p];
                posErr = MathF.Max(posErr, Vector3.Distance(a, back[i].Points[p]) / MathF.Max(1f, a.Length()));
            }
        }
    }

    internal static bool ExceedsTolerance(float err, float tolerance) => !float.IsFinite(err) || err > tolerance;

    internal static void AppendToleranceProblems(
        float posErr,
        float uvErr,
        float nrmErr,
        float wErr,
        float bindErr,
        float keyErr,
        float rotErr,
        float restErr,
        List<string> problems)
    {
        if (ExceedsTolerance(posErr, PositionTolerance)) problems.Add($"position error {posErr:G4}");
        if (ExceedsTolerance(uvErr, UvTolerance)) problems.Add($"UV error {uvErr:G4}");
        if (ExceedsTolerance(nrmErr, NormalAngleToleranceDegrees)) problems.Add($"normal error {nrmErr:G4}°");
        if (ExceedsTolerance(wErr, WeightTolerance)) problems.Add($"weight error {wErr:G4}");
        if (ExceedsTolerance(bindErr, BindTolerance)) problems.Add($"bind matrix error {bindErr:G4}");
        if (ExceedsTolerance(keyErr, KeyTolerance)) problems.Add($"keyframe error {keyErr:G4}");
        if (ExceedsTolerance(rotErr, KeyRotationToleranceDegrees)) problems.Add($"rotation key error {rotErr:G4}°");
        if (ExceedsTolerance(restErr, RestPoseTolerance)) problems.Add($"glTF rest pose does not match the inverse bind matrices (error {restErr:G4})");
    }

    private static (PoeGlbMeshInput Mesh, AstSkeleton? Skeleton, byte[] MeshBytes, byte[]? AstBytes, GlbScene Scene) ExportAndImport(
        PoeGlbMeshInput mesh,
        AstSkeleton? skeleton,
        IReadOnlyDictionary<string, byte[]>? pngs,
        IReadOnlySet<string>? alphaMask = null)
    {
        byte[] glb = PoeToGlbExporter.Export(mesh, skeleton, pngs, alphaMask).Glb;
        GlbScene scene = GlbParser.Parse(glb);
        if (skeleton is null)
        {
            PoeFmtAssetBundle fmt = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions { EmitAoWrapper = false, DoubleSidedAlphaBackFaces = false });
            byte[] fmtBytes = fmt.Files[fmt.FmtVirtualPath];
            return (PoeGlbMeshInput.FromFmt(PoeFmtWriter.Read(fmtBytes)), null, fmtBytes, null, scene);
        }

        byte fps = skeleton.Animations.Count > 0 && skeleton.Animations[0].Fps > 0 ? skeleton.Animations[0].Fps : (byte)30;
        PoeSmdAssetBundle smd = GlbToSmdConverter.Convert(scene, new PoeSmdMeshOptions { AnimationFps = fps, EmitAoWrapper = false, DoubleSidedAlphaBackFaces = false });
        byte[] smdBytes = smd.Files[smd.SmdVirtualPath];
        byte[] astBytes = smd.Files[smd.AstVirtualPath];
        return (PoeGlbMeshInput.FromSmd(PoeSmdWriter.Read(smdBytes), smd.MaterialPaths), PoeAstWriter.Read(astBytes), smdBytes, astBytes, scene);
    }

    internal static void CompareMesh(
        PoeGlbMeshInput a,
        AstSkeleton? aSkel,
        PoeGlbMeshInput b,
        AstSkeleton? bSkel,
        List<string> problems,
        List<string> warnings,
        ref float posErr,
        ref float uvErr,
        ref float nrmErr,
        ref float wErr)
    {
        List<PoeGlbShape> aShapes = [.. a.Shapes.Where(s => s.IndexCount > 0)];
        if (aShapes.Count != b.Shapes.Count)
        {
            problems.Add($"shape count {aShapes.Count} -> {b.Shapes.Count}");
            return;
        }

        int materialLosses = 0, renamedShapes = 0;
        // The importer renames shapes (and numbers names that stock v1 files repeat); only its exact rename is accepted.
        var importerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int s = 0; s < aShapes.Count; s++)
        {
            PoeGlbShape sa = aShapes[s], sb = b.Shapes[s];
            string importerName = ImporterShapeName(sa.Name, s, importerNames);
            if (sb.Name != importerName)
            {
                problems.Add($"shape {s} name '{sa.Name}' -> '{sb.Name}' (the importer writes '{importerName}')");
            }
            else if (sa.Name != sb.Name)
            {
                renamedShapes++;
            }

            if (sa.MaterialPath is not null && !string.Equals(sa.MaterialPath, sb.MaterialPath, StringComparison.OrdinalIgnoreCase))
            {
                materialLosses++;
            }

            if (sa.IndexCount != sb.IndexCount)
            {
                problems.Add($"shape {s} index count {sa.IndexCount} -> {sb.IndexCount}");
                continue;
            }

            for (int k = 0; k < sa.IndexCount; k++)
            {
                int va = (int)a.Indices[(int)sa.FirstIndex + k];
                int vb = (int)b.Indices[(int)sb.FirstIndex + k];
                posErr = MathF.Max(posErr, Vector3.Distance(a.Positions[va], b.Positions[vb]) / MathF.Max(1f, a.Positions[va].Length()));
                uvErr = MathF.Max(uvErr, Vector2.Distance(a.Uvs[va], b.Uvs[vb]));
                nrmErr = MathF.Max(nrmErr, AngleDegrees(a.Normals[va], b.Normals[vb]));
                if (aSkel is not null && bSkel is not null)
                {
                    wErr = MathF.Max(wErr, WeightError(Influences(a, va, aSkel), Influences(b, vb, bSkel)));
                }
            }
        }

        if (renamedShapes > 0)
        {
            warnings.Add($"{renamedShapes} shape name(s) come back lower-cased/sanitised by the importer (repeated names also numbered)");
        }

        if (materialLosses > 0)
        {
            warnings.Add($"{materialLosses} shape material path(s) not carried back (the importers name new materials)");
        }
    }

    /// <summary>
    /// The shape name the importer writes for <paramref name="name"/>: export-glb drops the "Shape" suffix, the
    /// importer sanitises the rest (lower case, letters, digits and '_'), adds "Shape" back and numbers a name it has
    /// already used (<see cref="PoeMeshHelpers.MakeUniqueShapeName"/>). <paramref name="used"/> carries the names so far.
    /// </summary>
    internal static string ImporterShapeName(string name, int index, HashSet<string> used)
    {
        string matName = name.EndsWith("Shape", StringComparison.OrdinalIgnoreCase) && name.Length > 5 ? name[..^5] : name;
        return PoeMeshHelpers.MakeUniqueShapeName(PoeMeshHelpers.SanitizeIdentifier(matName, $"shape{index}") + "Shape", used);
    }

    private static Dictionary<string, float> Influences(PoeGlbMeshInput m, int v, AstSkeleton skel)
    {
        var (b0, b1, b2, b3) = m.Bones![v];
        var (w0, w1, w2, w3) = m.Weights![v];
        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        float sum = w0 + w1 + w2 + w3;
        if (sum <= 0f)
        {
            result[skel.Bones[0].Name] = 1f;
            return result;
        }

        foreach ((byte bone, byte w) in new[] { (b0, w0), (b1, w1), (b2, w2), (b3, w3) })
        {
            if (w > 0)
            {
                string name = skel.Bones[bone].Name;
                result[name] = result.GetValueOrDefault(name) + (w / sum);
            }
        }

        return result;
    }

    private static float WeightError(Dictionary<string, float> a, Dictionary<string, float> b)
    {
        float err = 0f;
        foreach (string name in a.Keys.Union(b.Keys))
        {
            err = MathF.Max(err, MathF.Abs(a.GetValueOrDefault(name) - b.GetValueOrDefault(name)));
        }

        return err;
    }

    private static void CompareSkeleton(
        AstSkeleton a,
        AstSkeleton b,
        List<string> problems,
        List<string> warnings,
        ref float bindErr,
        ref float keyErr,
        ref float rotErr)
    {
        int playbackLosses = 0, fpsLosses = 0;
        var bIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < b.Bones.Count; i++)
        {
            bIndex[b.Bones[i].Name] = i;
        }

        if (a.Bones.Count != b.Bones.Count)
        {
            problems.Add($"bone count {a.Bones.Count} -> {b.Bones.Count}");
        }

        foreach (AstBone bone in a.Bones)
        {
            if (!bIndex.TryGetValue(bone.Name, out int j))
            {
                problems.Add($"bone '{bone.Name}' missing after round trip");
                continue;
            }

            string? parentA = bone.ParentIndex >= 0 ? a.Bones[bone.ParentIndex].Name : null;
            string? parentB = b.Bones[j].ParentIndex >= 0 ? b.Bones[b.Bones[j].ParentIndex].Name : null;
            if (parentA != parentB)
            {
                problems.Add($"bone '{bone.Name}' parent '{parentA}' -> '{parentB}'");
            }

            bindErr = MathF.Max(bindErr, MatrixError(bone.BindPoseLocalMatrix, b.Bones[j].BindPoseLocalMatrix));
        }

        if (a.Animations.Count != b.Animations.Count)
        {
            problems.Add($"clip count {a.Animations.Count} -> {b.Animations.Count}");
            return;
        }

        for (int c = 0; c < a.Animations.Count; c++)
        {
            AstAnimationClip ca = a.Animations[c], cb = b.Animations[c];
            if (ca.Name != cb.Name)
            {
                problems.Add($"clip {c} name '{ca.Name}' -> '{cb.Name}'");
            }

            if (ca.Playback != cb.Playback)
            {
                playbackLosses++;
            }

            if (ca.Fps != cb.Fps)
            {
                fpsLosses++;
            }

            var tracksB = cb.Tracks.ToDictionary(t => b.Bones[t.BoneIndex].Name, StringComparer.Ordinal);
            foreach (AstBoneTrack ta in ca.Tracks)
            {
                if (!tracksB.TryGetValue(a.Bones[ta.BoneIndex].Name, out AstBoneTrack? tb))
                {
                    problems.Add($"clip '{ca.Name}' lost the track of bone '{a.Bones[ta.BoneIndex].Name}'");
                    continue;
                }

                keyErr = MathF.Max(keyErr, VecKeyError(ta.TranslationKeys, ca.Fps, tb.TranslationKeys, cb.Fps, relative: true));
                keyErr = MathF.Max(keyErr, VecKeyError(ta.ScaleKeys, ca.Fps, tb.ScaleKeys, cb.Fps, relative: false));
                keyErr = MathF.Max(keyErr, KeyTimeError(ta.RotationKeys.Select(k => k.Frame).ToList(), ca.Fps, tb.RotationKeys.Select(k => k.Frame).ToList(), cb.Fps));
                rotErr = MathF.Max(rotErr, QuatKeyAngleDegrees(ta.RotationKeys, tb.RotationKeys));
            }
        }

        if (playbackLosses > 0)
        {
            warnings.Add($"{playbackLosses} clip playback mode(s) not carried back (glTF extras poe_playback)");
        }

        if (fpsLosses > 0)
        {
            // Key times still match (they are compared in seconds); only the stored frame rate differs.
            warnings.Add($"{fpsLosses} clip fps value(s) not carried back (glTF extras poe_fps; convert-glb-smd uses one --fps)");
        }
    }

    // A stock channel with no keys is filled with bind keys by the importer, and a single key is
    // duplicated one frame later; both are expected, so only keys present in the stock channel are compared.
    internal static float VecKeyError(IReadOnlyList<AstVec3Keyframe> a, byte fpsA, IReadOnlyList<AstVec3Keyframe> b, byte fpsB, bool relative)
    {
        if (a.Count == 0)
        {
            return 0f;
        }

        if (a.Count == 1 ? b.Count is not (1 or 2) : b.Count != a.Count)
        {
            return float.PositiveInfinity;
        }

        float err = 0f;
        for (int i = 0; i < a.Count; i++)
        {
            err = MathF.Max(err, MathF.Abs((a[i].Frame / Fps(fpsA)) - (b[i].Frame / Fps(fpsB))));
            float d = Vector3.Distance(a[i].Value, b[i].Value);
            err = MathF.Max(err, relative ? d / MathF.Max(1f, a[i].Value.Length()) : d);
        }

        if (a.Count == 1 && b.Count == 2)
        {
            float d = Vector3.Distance(a[0].Value, b[1].Value);
            err = MathF.Max(err, relative ? d / MathF.Max(1f, a[0].Value.Length()) : d);
        }

        return err;
    }

    internal static float KeyTimeError(List<float> a, byte fpsA, List<float> b, byte fpsB)
    {
        if (a.Count == 0)
        {
            return 0f;
        }

        if (a.Count == 1 ? b.Count is not (1 or 2) : b.Count != a.Count)
        {
            return float.PositiveInfinity;
        }

        float err = 0f;
        for (int i = 0; i < a.Count; i++)
        {
            err = MathF.Max(err, MathF.Abs((a[i] / Fps(fpsA)) - (b[i] / Fps(fpsB))));
        }

        return err;
    }

    /// <summary>Largest rotation angle (degrees) between matching rotation keys; key counts are checked by <see cref="KeyTimeError"/>.</summary>
    internal static float QuatKeyAngleDegrees(IReadOnlyList<AstQuatKeyframe> a, IReadOnlyList<AstQuatKeyframe> b)
    {
        if (a.Count == 0)
        {
            return 0f;
        }

        if (a.Count == 1 ? b.Count is not (1 or 2) : b.Count != a.Count)
        {
            return float.PositiveInfinity;
        }

        float err = 0f;
        for (int i = 0; i < a.Count; i++)
        {
            err = MathF.Max(err, RotationAngleDegrees(a[i].Value, b[i].Value));
        }

        if (a.Count == 1 && b.Count == 2)
        {
            err = MathF.Max(err, RotationAngleDegrees(a[0].Value, b[1].Value));
        }

        return err;
    }

    /// <summary>Angle of the rotation taking <paramref name="a"/> to <paramref name="b"/> (q and -q are the same rotation).</summary>
    public static float RotationAngleDegrees(Quaternion a, Quaternion b)
    {
        Quaternion d = Quaternion.Conjugate(Quaternion.Normalize(a)) * Quaternion.Normalize(b);
        // atan2 of the vector part keeps precision for tiny angles, where acos(dot) loses it in float.
        double v = Math.Sqrt(((double)d.X * d.X) + ((double)d.Y * d.Y) + ((double)d.Z * d.Z));
        return (float)(2.0 * Math.Atan2(v, Math.Abs((double)d.W)) * (180.0 / Math.PI));
    }

    /// <summary>
    /// The skin's rest pose as a viewer sees it: for each joint, the world matrix built from the node
    /// translation/rotation/scale chain times its inverse bind matrix must be the identity.
    /// </summary>
    public static float RestPoseError(GlbScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.Skins is not { Count: > 0 } skins || scene.Nodes is null)
        {
            return 0f;
        }

        float err = 0f;
        foreach (GlbSkin skin in skins)
        {
            bool hasIbms = skin.InverseBindMatrices is { Count: > 0 };
            if (hasIbms && skin.InverseBindMatrices.Count < skin.JointNodeIndices.Count)
            {
                throw new InvalidDataException(
                    $"Skin '{skin.Name}' has {skin.InverseBindMatrices.Count} inverseBindMatrices for {skin.JointNodeIndices.Count} joints.");
            }

            for (int j = 0; j < skin.JointNodeIndices.Count; j++)
            {
                int nodeIndex = skin.JointNodeIndices[j];
                if ((uint)nodeIndex >= (uint)scene.Nodes.Count)
                {
                    throw new InvalidDataException(
                        $"Skin '{skin.Name}' joint {j} references node {nodeIndex} beyond {scene.Nodes.Count} nodes.");
                }

                Matrix4x4 world = scene.Nodes[nodeIndex].WorldMatrix;
                Matrix4x4 ibm = hasIbms ? skin.InverseBindMatrices[j] : Matrix4x4.Identity;
                Matrix4x4 p = ibm * world;
                float scale = MathF.Max(1f, new Vector3(world.M41, world.M42, world.M43).Length());
                for (int r = 0; r < 4; r++)
                {
                    for (int c = 0; c < 4; c++)
                    {
                        float diff = MathF.Abs(p[r, c] - (r == c ? 1f : 0f));
                        err = MathF.Max(err, r == 3 ? diff / scale : diff);
                    }
                }
            }
        }

        return err;
    }

    private static int FirstDifference(byte[] a, byte[] b)
    {
        int common = a.AsSpan().CommonPrefixLength(b);
        return common == a.Length && common == b.Length ? -1 : common;
    }

    private static float Fps(byte fps) => fps > 0 ? fps : 30f;

    internal static float MatrixError(Matrix4x4 a, Matrix4x4 b)
    {
        float scale = MathF.Max(1f, new Vector3(a.M41, a.M42, a.M43).Length());
        float rot = 0f;
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 3; c++)
            {
                rot = MathF.Max(rot, MathF.Abs(a[r, c] - b[r, c]));
            }
        }

        float trans = new Vector3(a.M41 - b.M41, a.M42 - b.M42, a.M43 - b.M43).Length() / scale;
        return MathF.Max(rot, trans);
    }

    private static float AngleDegrees(Vector3 a, Vector3 b)
    {
        if (a.LengthSquared() < 1e-12f || b.LengthSquared() < 1e-12f)
        {
            return 0f;
        }

        float dot = Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1f, 1f);
        return MathF.Acos(dot) * (180f / MathF.PI);
    }
}
