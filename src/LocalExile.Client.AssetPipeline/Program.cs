using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.AssetPipeline.Minimap;
using LocalExile.Client.AssetPipeline.UI;

namespace LocalExile.Client.AssetPipeline;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        try
        {
            string cmd = args[0].ToLowerInvariant();
            Dictionary<string, string> opts = ParseOptions(args[1..]);
            if (opts.ContainsKey("--textures") && cmd is not ("convert-glb-fmt" or "convert-glb-smd"))
            {
                throw new ArgumentException("--textures is only supported by convert-glb-fmt and convert-glb-smd.");
            }

            if ((opts.ContainsKey("--bc7") || opts.ContainsKey("--max-texture-size")) && !opts.ContainsKey("--textures"))
            {
                throw new ArgumentException("--bc7 and --max-texture-size need convert-glb-fmt or convert-glb-smd with --textures.");
            }

            return cmd switch
            {
                "build-maxwell" => RunBuildMaxwell(opts),
                "verify-maxwell" => RunVerifyMaxwell(opts),
                "build-siphon" => RunBuildSiphon(opts),
                "verify-siphon" => RunVerifySiphon(opts),
                "build-currency" => RunBuildCurrency(opts),
                "convert-dds" => RunConvertDds(opts),
                "ui-sprite" => RunUiSprite(opts),
                "ui-border" => RunUiBorder(opts),
                "build-minimap" => RunBuildMinimap(opts),
                "convert-glb" => RunConvertGlb(opts),
                "convert-glb-fmt" => RunConvertGlbFmt(opts),
                "convert-glb-smd" => RunConvertGlbSmd(opts),
                "export-glb" => RunExportGlb(opts),
                "copy-clip" => RunCopyClip(opts),
                "roundtrip-check" => RunRoundtripCheck(opts),
                "inspect-mesh" => RunInspectMesh(opts),
                "convert-audio" => RunConvertAudio(opts),
                "patch-dat" => RunPatchDat(opts),
                "merge-dat-patches" => RunMergeDatPatches(opts),
                _ => UnknownCommand(cmd),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or JsonException)
        {
            Report(Console.Error, $"ERROR: {ex.Message}");
            return 2;
        }
    }

    private static int RunBuildMaxwell(Dictionary<string, string> opts)
    {
        string zipPath = RequireOption(opts, "--zip");
        string audioPath = RequireOption(opts, "--audio");
        string clientDir = RequireOption(opts, "--client");
        string outDir = RequireOption(opts, "--out");

        if (!File.Exists(zipPath)) throw new FileNotFoundException($"Maxwell zip not found: '{zipPath}'.", zipPath);
        if (!File.Exists(audioPath)) throw new FileNotFoundException($"Maxwell audio not found: '{audioPath}'.", audioPath);

        // 1. Read GLB + embedded textures from zip
        byte[] glbBytes;
        byte[]? zipBodyTex = null;
        byte[]? zipWhiskersTex = null;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            ZipArchiveEntry glbEntry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"No .glb entry found in '{zipPath}'.");
            glbBytes = ReadEntryBytes(glbEntry);

            ZipArchiveEntry? tex0 = archive.GetEntry("textures/gltf_embedded_0.jpeg");
            ZipArchiveEntry? tex1 = archive.GetEntry("textures/gltf_embedded_1.png");
            if (tex0 is not null) zipBodyTex = ReadEntryBytes(tex0);
            if (tex1 is not null) zipWhiskersTex = ReadEntryBytes(tex1);
        }

        GlbScene scene = GlbParser.Parse(glbBytes);
        PoePetAssetBundle bundle = GlbToPoeMeshConverter.Convert(scene, new PoePetMeshOptions());
        ValidateMaxwellTextures(bundle);

        // 2. Convert textures to PoE 3.29 .dds + .dds.header
        // CRITICAL: Always prefer the GLB's own embedded images for 3D mesh albedo textures!
        // Sketchfab zip archives often include separate loose textures/gltf_embedded_* files that are
        // vertically inverted relative to the GLB's embedded images & TEXCOORD_0 UVs.
        (byte[] bodyRaw, string bodyExt) = ResolveGlbMaterialImage(scene, bundle, 0, zipBodyTex, ".jpeg", "body");
        (byte[] whiskersRaw, string whiskersExt) = ResolveGlbMaterialImage(scene, bundle, 1, zipWhiskersTex, ".png", "whiskers");

        RgbaImage bodyImg = RgbaImage.DecodeBytesWithImageMagick(bodyRaw, bodyExt);
        RgbaImage whiskersImg = RgbaImage.DecodeBytesWithImageMagick(whiskersRaw, whiskersExt);
        RgbaImage flatNormalImg = RgbaImage.CreateFlatNormalGlossAo(64, 64);

        // For the 2D Cosmetics Pet Slot icon, prefer the upright portrait texture from the zip if present.
        RgbaImage iconSourceImg = zipBodyTex is not null
            ? RgbaImage.DecodeBytesWithImageMagick(zipBodyTex, ".jpeg")
            : bodyImg;
        RgbaImage iconImg = iconSourceImg.ResizeBilinear(156, 156);

        DdsOutput bodyDds = DdsTextureConverter.ConvertFromRgba(bodyImg, PoeDdsFormat.Bc1);
        DdsOutput whiskersDds = DdsTextureConverter.ConvertFromRgba(whiskersImg, PoeDdsFormat.Rgba8);
        DdsOutput normalDds = DdsTextureConverter.ConvertFromRgba(flatNormalImg, PoeDdsFormat.Rgba8);
        DdsOutput iconDds = DdsTextureConverter.ConvertFromRgba(iconImg, PoeDdsFormat.Rgba8);

        var datSpec = new PetMtxPatchSpec();
        var pairs = new Dictionary<string, DdsOutput>(StringComparer.OrdinalIgnoreCase)
        {
            [bundle.TextureAlbedoPaths[0]] = bodyDds,
            [bundle.TextureAlbedoPaths[1]] = whiskersDds,
            [bundle.FlatNormalTexturePath] = normalDds,
            [datSpec.IconDdsPath] = iconDds,
        };
        // 3. Transcode looping audio (.opus -> 48kHz stereo Vorbis .ogg)
        const string audioVirtualPath = "Audio/Mods/Maxwell/stock_market.ogg";

        // 4. Extract baseline stock .datc64 tables (read-only from Client/Bundles2/ or pre-extracted dat dir) and append Maxwell rows
        (byte[] stockMtxTypes, byte[] stockMtxGs, byte[] stockPet) = LoadStockDatTables(clientDir);
        PatchedPetMtxResult datResult = MaxwellDatPatcher.AppendPetMtx(stockMtxTypes, stockMtxGs, stockPet, datSpec);

        // 5. Verify the complete new overlay before replacing anything.
        string stagedRoot = Directory.CreateTempSubdirectory("lece-maxwell-").FullName;
        OggVorbisInfo oggInfo;
        try
        {
            foreach (var (path, data) in bundle.Files)
            {
                WriteVirtualFile(stagedRoot, path, data);
            }
            foreach (var (path, pair) in pairs)
            {
                DdsTextureConverter.WritePair(ResolveVirtualPath(stagedRoot, path), pair);
            }
            oggInfo = AudioTranscoder.TranscodeToOggVorbis(audioPath, ResolveVirtualPath(stagedRoot, audioVirtualPath));
            WriteVirtualFile(stagedRoot, "Data/MtxTypes.datc64", datResult.MtxTypesBytes);
            WriteVirtualFile(stagedRoot, "Data/MtxTypeGameSpecific.datc64", datResult.MtxTypeGameSpecificBytes);
            WriteVirtualFile(stagedRoot, "Data/Pet.datc64", datResult.PetBytes);
            VerifyMaxwellDirectory(stagedRoot, datSpec);
            WriteAllOrNothing(
                outDir,
                Directory.GetFiles(stagedRoot, "*", SearchOption.AllDirectories)
                    .Select(p => (ResolveVirtualPath(outDir, Path.GetRelativePath(stagedRoot, p)), File.ReadAllBytes(p))).ToArray(),
                // Files already in --out stay after the merge; verify-maxwell reads them too, so verify before releasing the rollback backups.
                verifyAfterMove: () => VerifyMaxwellDirectory(outDir, datSpec));
        }
        finally
        {
            TryDeleteTempDirectory(stagedRoot);
        }

        Console.WriteLine($"Built & verified Maxwell 3.29.3d asset overlay at '{outDir}':");
        Console.WriteLine($"  Mesh: {bundle.VertexCount} verts, {bundle.TriangleCount} tris, shapes=[{string.Join(", ", bundle.ShapeNames)}]");
        Console.WriteLine($"  Textures: body={bodyDds.Width}x{bodyDds.Height} BC1 ({bodyDds.MipCount} mips), whiskers={whiskersDds.Width}x{whiskersDds.Height} RGBA8 ({whiskersDds.MipCount} mips), icon={iconDds.Width}x{iconDds.Height} RGBA8");
        Console.WriteLine($"  Audio: {audioVirtualPath} ({oggInfo.SampleRate}Hz, {oggInfo.Channels}ch Vorbis, {oggInfo.FileSizeBytes} bytes)");
        Console.WriteLine($"  Dat64: MtxTypes[{datResult.MtxTypesRowIndex}] HASH32=0x{datResult.MtxHash32:X8}, MtxTypeGS[{datResult.MtxTypeGameSpecificRowIndex}], Pet[{datResult.PetRowIndex}] HASH32=0x{datResult.PetHash32:X8} HASH16=0x{datResult.PetHash16:X4}");
        return 0;
    }

    private static int RunVerifyMaxwell(Dictionary<string, string> opts)
    {
        string dir = RequireOption(opts, "--dir");
        VerifyMaxwellDirectory(dir, new PetMtxPatchSpec());
        Console.WriteLine($"Verified all Maxwell 3.29.3d assets in '{dir}' cleanly.");
        return 0;
    }

    public static void VerifyMaxwellDirectory(string rootDir, PetMtxPatchSpec spec)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDir);
        ArgumentNullException.ThrowIfNull(spec);

        // 1. Verify .datc64 tables
        Dat64Table mtxTypes = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/MtxTypes.datc64"));
        Dat64Table mtxGs = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/MtxTypeGameSpecific.datc64"));
        Dat64Table pet = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/Pet.datc64"));

        int mtxRow = mtxTypes.FindRowByString(MaxwellDatPatcher.MtxTypesIdOffset, spec.MtxTypeId);
        int petRow = pet.FindRowByString(MaxwellDatPatcher.PetIdOffset, spec.PetId);
        if (mtxRow < 0 || petRow < 0)
        {
            throw new InvalidDataException($"Appended Maxwell rows missing (MtxTypes row={mtxRow}, Pet row={petRow}).");
        }

        ulong gsRow = pet.ReadForeignRow(petRow, MaxwellDatPatcher.PetMtxGsKeyOffset)
            ?? throw new InvalidDataException("Pet.MtxTypeGameSpecificKey is null.");
        MaxwellDatPatcher.VerifyAppendedPetMtx(mtxTypes, mtxGs, pet, spec, mtxRow, checked((int)gsRow), petRow);

        // 2. Verify mesh & animation binaries
        byte[] smd = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.smd"));
        byte[] smdHdr = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.smd.header"));
        PoeSmdWriter.Validate(smd, smdHdr);

        byte[] ast = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.ast"));
        AstValidationInfo astInfo = PoeAstWriter.ValidateV7(ast);
        if (!astInfo.AnimationNames.Contains("idle") || !astInfo.AnimationNames.Contains("run") || !astInfo.AnimationNames.Contains("happy"))
        {
            throw new InvalidDataException("AST missing required pet animations (idle, run, happy).");
        }

        // 3. Verify text metadata files (.ot, .ao, .act, .sm, .amd, .mat)
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot"), expectBom: true, mustContain: "extends \"Metadata/Pet/Pet\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao"), expectBom: true, mustContain: "Art/Models/Mods/Maxwell/maxwell.ast");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.act"), expectBom: true, mustContain: "Idle = \"idle\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.sm"), expectBom: false, mustContain: "SkinnedMeshData \"Art/Models/Mods/Maxwell/maxwell.smd\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.amd"), expectBom: false, mustContain: "\"idle\"");

        var matNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string matFile in Directory.EnumerateFiles(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/textures"))
            .Where(path => Path.GetExtension(path).Equals(".mat", StringComparison.OrdinalIgnoreCase)))
        {
            if (!matNames.Add(Path.GetFileName(matFile)))
            {
                throw new InvalidDataException($"Ambiguous material file name '{matFile}'.");
            }

            byte[] matBytes = File.ReadAllBytes(ResolveVirtualPath(rootDir, Path.GetRelativePath(rootDir, matFile)));
            if (matBytes.Length >= 2 && matBytes[0] == 0xFF && matBytes[1] == 0xFE)
            {
                throw new InvalidDataException($"Unexpected UTF-16LE BOM in '{matFile}'.");
            }

            string matText = Encoding.Unicode.GetString(matBytes);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(matText, new JsonDocumentOptions { AllowDuplicateProperties = false });
                if (doc.RootElement.GetProperty("version").GetInt32() != 4)
                {
                    throw new InvalidDataException($"Unexpected .mat version in '{matFile}'.");
                }

                foreach (JsonElement texEl in doc.RootElement.GetProperty("textures").EnumerateArray())
                {
                    string fmt = texEl.GetProperty("format").GetString() ?? string.Empty;
                    if (fmt is not ("DXT1" or "BC1" or "DXT5" or "BC3" or "BC4" or "BC5" or "BC7" or "Uncompressed"))
                    {
                        throw new InvalidDataException($"Invalid PoE 3.29 .mat texture format '{fmt}' in '{matFile}'.");
                    }

                    string filename = texEl.GetProperty("filename").GetString() ?? string.Empty;
                    string fullTexPath = ResolveVirtualPath(rootDir, filename);
                    if (!File.Exists(fullTexPath) || !File.Exists(ResolveVirtualPath(rootDir, filename + ".header")))
                    {
                        throw new FileNotFoundException($"Material '{matFile}' references missing texture '{filename}' (or its .header).", fullTexPath);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new InvalidDataException($"Invalid material JSON in '{matFile}': {ex.Message}", ex);
            }
        }

        // 4. Verify all .dds + .dds.header pairs
        foreach (string ddsPath in EnumerateOverlayDds(rootDir))
        {
            string hdrPath = ResolveVirtualPath(rootDir, Path.GetRelativePath(rootDir, ddsPath) + ".header");
            if (!File.Exists(hdrPath))
            {
                throw new FileNotFoundException($"Missing streaming header '{hdrPath}'.", hdrPath);
            }

            DdsTextureConverter.Validate(File.ReadAllBytes(ddsPath), File.ReadAllBytes(hdrPath));
        }

        // 5. Verify looping audio .ogg
        byte[] ogg = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Audio/Mods/Maxwell/stock_market.ogg"));
        OggVorbisInfo oggInfo = AudioTranscoder.ValidateOggVorbis(ogg);
        if (oggInfo.Channels != 2 || (oggInfo.SampleRate != 48000 && oggInfo.SampleRate != 44100))
        {
            throw new InvalidDataException($"Unexpected OGG format: {oggInfo.SampleRate}Hz {oggInfo.Channels}ch.");
        }
    }

    private static int RunBuildSiphon(Dictionary<string, string> opts)
    {
        string emptyIconPath = RequireOption(opts, "--empty-icon");
        string chargedIconPath = RequireOption(opts, "--charged-icon");
        string clientDir = RequireOption(opts, "--client");
        string outDir = RequireOption(opts, "--out");
        string? baseOverlayDir = opts.GetValueOrDefault("--base-overlay");
        int iconSize = opts.TryGetValue("--icon-size", out string? sizeStr)
            ? int.Parse(sizeStr, System.Globalization.CultureInfo.InvariantCulture)
            : 78;

        if (!File.Exists(emptyIconPath)) throw new FileNotFoundException($"Empty Siphon Orb icon not found: '{emptyIconPath}'.", emptyIconPath);
        if (!File.Exists(chargedIconPath)) throw new FileNotFoundException($"Charged Siphon Orb icon not found: '{chargedIconPath}'.", chargedIconPath);

        IReadOnlyList<CurrencyItemPatchSpec> specs = CurrencyDatPatcher.CreateSiphonOrbSpecs(emptyIconPath, chargedIconPath);
        PatchedCurrencyResult result = BuildCurrencyOverlay(specs, clientDir, outDir, baseOverlayDir, iconSize);
        VerifyCurrencyDirectory(outDir, specs);

        Console.WriteLine($"Built & verified Orb of Siphoning 3.29.3d asset overlay at '{outDir}':");
        foreach (PatchedCurrencyEntry e in result.Entries)
        {
            Console.WriteLine(
                $"  {e.Spec.DisplayName}: BIT[{e.BaseItemTypesRowIndex}] HASH32=0x{e.BaseItemHash32:X8}, IVI[{e.ItemVisualIdentityRowIndex}] HASH16=0x{e.VisualIdentityHash16:X4}, CUR[{e.CurrencyItemsRowIndex}] Stack={e.Spec.StackSize}, It={e.ItVirtualPath}, Icon={e.Spec.IconDdsPath} ({iconSize}x{iconSize} RGBA8)");
        }

        return 0;
    }

    private static int RunVerifySiphon(Dictionary<string, string> opts)
    {
        string dir = RequireOption(opts, "--dir");
        IReadOnlyList<CurrencyItemPatchSpec> specs = CurrencyDatPatcher.CreateSiphonOrbSpecs();
        VerifyCurrencyDirectory(dir, specs);
        Console.WriteLine($"Verified all Orb of Siphoning 3.29.3d assets in '{dir}' cleanly.");
        return 0;
    }

    private static int RunBuildCurrency(Dictionary<string, string> opts)
    {
        string specPath = RequireOption(opts, "--spec");
        string clientDir = RequireOption(opts, "--client");
        string outDir = RequireOption(opts, "--out");
        string? baseOverlayDir = opts.GetValueOrDefault("--base-overlay");
        int iconSize = opts.TryGetValue("--icon-size", out string? sizeStr)
            ? int.Parse(sizeStr, System.Globalization.CultureInfo.InvariantCulture)
            : 78;

        if (!File.Exists(specPath)) throw new FileNotFoundException($"Currency spec JSON not found: '{specPath}'.", specPath);

        string json = File.ReadAllText(specPath);
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        IReadOnlyList<CurrencyItemPatchSpec> specs;
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                specs = JsonSerializer.Deserialize<List<CurrencyItemPatchSpec>>(json, jsonOpts)
                    ?? throw new InvalidDataException("Currency spec array deserialized to null.");
            }
            else
            {
                CurrencyItemPatchSpec single = JsonSerializer.Deserialize<CurrencyItemPatchSpec>(json, jsonOpts)
                    ?? throw new InvalidDataException("Currency spec object deserialized to null.");
                specs = [single];
            }
        }

        string specDir = Path.GetDirectoryName(Path.GetFullPath(specPath)) ?? Environment.CurrentDirectory;
        var resolvedSpecs = specs.Select(s =>
            string.IsNullOrWhiteSpace(s.SourceIconPath) || Path.IsPathRooted(s.SourceIconPath)
                ? s
                : s with { SourceIconPath = Path.GetFullPath(Path.Combine(specDir, s.SourceIconPath)) }).ToList();

        PatchedCurrencyResult result = BuildCurrencyOverlay(resolvedSpecs, clientDir, outDir, baseOverlayDir, iconSize);
        VerifyCurrencyDirectory(outDir, resolvedSpecs, requireIcons: resolvedSpecs.All(s => !string.IsNullOrWhiteSpace(s.SourceIconPath)));

        Console.WriteLine($"Built & verified {result.Entries.Count} custom currency item(s) into '{outDir}':");
        foreach (PatchedCurrencyEntry e in result.Entries)
        {
            Console.WriteLine($"  {e.Spec.DisplayName}: BIT[{e.BaseItemTypesRowIndex}] HASH32=0x{e.BaseItemHash32:X8}, IVI[{e.ItemVisualIdentityRowIndex}] HASH16=0x{e.VisualIdentityHash16:X4}, CUR[{e.CurrencyItemsRowIndex}]");
        }

        return 0;
    }

    public static PatchedCurrencyResult BuildCurrencyOverlay(
        IReadOnlyList<CurrencyItemPatchSpec> specs,
        string clientDir,
        string outDir,
        string? baseOverlayDir = null,
        int iconSize = 78)
    {
        ArgumentNullException.ThrowIfNull(specs);
        Directory.CreateDirectory(outDir);

        (byte[] stockBit, byte[] stockIvi, byte[] stockCur) = LoadCurrencyDatTables(clientDir, baseOverlayDir);
        PatchedCurrencyResult result = CurrencyDatPatcher.AppendCurrencies(stockBit, stockIvi, stockCur, specs);

        WriteVirtualFile(outDir, "Data/BaseItemTypes.datc64", result.BaseItemTypesBytes);
        WriteVirtualFile(outDir, "Data/ItemVisualIdentity.datc64", result.ItemVisualIdentityBytes);
        WriteVirtualFile(outDir, "Data/CurrencyItems.datc64", result.CurrencyItemsBytes);

        foreach (PatchedCurrencyEntry entry in result.Entries)
        {
            WriteVirtualFile(outDir, entry.ItVirtualPath, entry.ItFileBytes);

            if (!string.IsNullOrWhiteSpace(entry.Spec.SourceIconPath))
            {
                DdsOutput iconDds = DdsTextureConverter.ConvertCurrencyIconFile(
                    entry.Spec.SourceIconPath,
                    targetWidth: iconSize,
                    targetHeight: iconSize,
                    format: PoeDdsFormat.Rgba8,
                    removeBlackBackground: true);
                DdsTextureConverter.Validate(iconDds.DdsBytes, iconDds.HeaderBytes);
                WriteVirtualPair(outDir, entry.Spec.IconDdsPath, iconDds);
            }
        }

        return result;
    }

    public static void VerifyCurrencyDirectory(
        string rootDir,
        IReadOnlyList<CurrencyItemPatchSpec> specs,
        bool requireIcons = true)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootDir);
        ArgumentNullException.ThrowIfNull(specs);

        Dat64Table bit = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/BaseItemTypes.datc64"));
        Dat64Table ivi = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/ItemVisualIdentity.datc64"));
        Dat64Table cur = Dat64Table.Load(ResolveVirtualPath(rootDir, "Data/CurrencyItems.datc64"));

        var entries = new List<PatchedCurrencyEntry>(specs.Count);
        foreach (CurrencyItemPatchSpec spec in specs)
        {
            int bitRow = bit.FindRowByString(CurrencyDatPatcher.BitIdOffset, spec.BaseItemTypeId);
            int iviRow = ivi.FindRowByString(CurrencyDatPatcher.IviIdOffset, spec.VisualIdentityId);
            if (bitRow < 0 || iviRow < 0)
            {
                throw new InvalidDataException(
                    $"Appended currency rows missing for '{spec.BaseItemTypeId}' (BIT row={bitRow}, IVI row={iviRow}).");
            }

            int curRow = -1;
            for (int r = 0; r < cur.RowCount; r++)
            {
                if (cur.ReadForeignRow(r, CurrencyDatPatcher.CurBaseItemTypesKeyOffset) == (ulong)bitRow)
                {
                    curRow = r;
                    break;
                }
            }

            if (curRow < 0)
            {
                throw new InvalidDataException($"Appended CurrencyItems row missing for '{spec.BaseItemTypeId}' (BIT row={bitRow}).");
            }

            ushort hash16 = ivi.ReadUInt16(iviRow, CurrencyDatPatcher.IviHash16Offset);
            if (spec.VisualIdentityHash16.HasValue && hash16 != spec.VisualIdentityHash16.Value)
            {
                throw new InvalidDataException(
                    $"ItemVisualIdentity[{iviRow}].HASH16 mismatch for '{spec.VisualIdentityId}': expected 0x{spec.VisualIdentityHash16.Value:X4}, got 0x{hash16:X4}.");
            }

            string itFullPath = ResolveVirtualPath(rootDir, spec.ItVirtualPath);
            VerifyUtf16TextFile(itFullPath, expectBom: true, mustContain: $"extends \"{spec.InheritsFrom}\"");
            if (spec.SupportsStoredMods)
            {
                VerifyUtf16TextFile(itFullPath, expectBom: true, mustContain: "LocalStats");
                VerifyUtf16TextFile(itFullPath, expectBom: true, mustContain: spec.StatDescriptionList);
            }

            if (requireIcons)
            {
                string ddsFullPath = ResolveVirtualPath(rootDir, spec.IconDdsPath);
                string hdrFullPath = ResolveVirtualPath(rootDir, spec.IconDdsPath + ".header");
                if (!File.Exists(ddsFullPath) || !File.Exists(hdrFullPath))
                {
                    throw new FileNotFoundException($"Missing currency icon DDS or .header for '{spec.BaseItemTypeId}' at '{ddsFullPath}'.", ddsFullPath);
                }

                DdsValidationInfo info = DdsTextureConverter.Validate(File.ReadAllBytes(ddsFullPath), File.ReadAllBytes(hdrFullPath));
                if (info.DxgiFormat != 28u || info.PoeHeaderFormat != 21u)
                {
                    throw new InvalidDataException(
                        $"Currency icon '{spec.IconDdsPath}' expected RGBA8 (DXGI 28 / PoE 21), got DXGI {info.DxgiFormat} / PoE {info.PoeHeaderFormat}.");
                }
            }

            entries.Add(new PatchedCurrencyEntry(
                spec,
                bitRow,
                iviRow,
                curRow,
                spec.BaseItemHash32,
                hash16,
                spec.ItVirtualPath,
                File.ReadAllBytes(itFullPath)));
        }

        CurrencyDatPatcher.VerifyAppendedCurrencies(bit, ivi, cur, entries);
    }

    private static int RunConvertDds(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");

        string? preset = opts.GetValueOrDefault("--preset")?.Trim().ToLowerInvariant();
        int? width = null;
        int? height = null;
        ImageFitMode fit = ImageFitMode.Stretch;
        string defaultFormat = "bc1";

        if (!string.IsNullOrEmpty(preset))
        {
            switch (preset)
            {
                case "loading-screen":
                    // Stock 3.29.3d loading screens are 2844x1600 DX10 DXGI_FORMAT_BC1_UNORM (12 mips).
                    width = 2844;
                    height = 1600;
                    fit = ImageFitMode.Cover;
                    defaultFormat = "bc1";
                    break;
                default:
                    throw new ArgumentException($"Unsupported preset '{preset}' (use loading-screen).");
            }
        }

        if (opts.TryGetValue("--width", out string? widthStr))
        {
            if (!int.TryParse(widthStr, CultureInfo.InvariantCulture, out int parsedW)
                || parsedW <= 0
                || parsedW > 16384)
            {
                throw new ArgumentException($"Invalid --width '{widthStr}' (expected integer 1..16384).");
            }

            width = parsedW;
        }

        if (opts.TryGetValue("--height", out string? heightStr))
        {
            if (!int.TryParse(heightStr, CultureInfo.InvariantCulture, out int parsedH)
                || parsedH <= 0
                || parsedH > 16384)
            {
                throw new ArgumentException($"Invalid --height '{heightStr}' (expected integer 1..16384).");
            }

            height = parsedH;
        }

        if (opts.TryGetValue("--fit", out string? fitStr))
        {
            fit = fitStr.Trim().ToLowerInvariant() switch
            {
                "cover" => ImageFitMode.Cover,
                "contain" => ImageFitMode.Contain,
                "stretch" => ImageFitMode.Stretch,
                _ => throw new ArgumentException($"Unsupported --fit '{fitStr}' (use cover|contain|stretch)."),
            };
        }

        string fmtStr = opts.GetValueOrDefault("--format", defaultFormat).ToLowerInvariant();
        PoeDdsFormat fmt = fmtStr switch
        {
            "bc1" or "dxt1" => PoeDdsFormat.Bc1,
            "bc1-srgb" or "dxt1-srgb" => PoeDdsFormat.Bc1Srgb,
            "bc3" or "dxt5" => PoeDdsFormat.Bc3,
            "bc3-srgb" or "dxt5-srgb" => PoeDdsFormat.Bc3Srgb,
            "bc4" => PoeDdsFormat.Bc4,
            "bc5" => PoeDdsFormat.Bc5,
            "bc7" => PoeDdsFormat.Bc7,
            "bc7-srgb" => PoeDdsFormat.Bc7Srgb,
            "rgba8" or "rgba" => PoeDdsFormat.Rgba8,
            "rgba8-srgb" or "rgba-srgb" => PoeDdsFormat.Rgba8Srgb,
            _ => throw new ArgumentException($"Unsupported DDS format '{fmtStr}' (use bc1|bc1-srgb|bc3|bc3-srgb|bc4|bc5|bc7|bc7-srgb|rgba8|rgba8-srgb)."),
        };

        DdsOutput dds = DdsTextureConverter.ConvertImageFile(input, fmt, width, height, fit);
        DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        DdsTextureConverter.WritePair(output, dds);
        Console.WriteLine($"Wrote {output} + .header ({dds.Width}x{dds.Height}, {dds.MipCount} mips, {fmt}).");
        return 0;
    }

    private static int RunUiSprite(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");
        string texture = RequireOption(opts, "--texture");
        string name = RequireOption(opts, "--name");
        PoeDdsFormat format = ParseUiSpriteFormat(opts.GetValueOrDefault("--format", "rgba8"));
        string? jsonOut = opts.GetValueOrDefault("--json-out");

        if (opts.ContainsKey("--border-slice"))
        {
            UiBorderBuildResult border = UiSpriteBuilder.BuildBorderFromGridFile(input, texture, name, format);
            WriteUiBorderOutputs(output, border, format, jsonOut);
            return 0;
        }

        UiSpriteBuildResult result = UiSpriteBuilder.BuildSpriteFile(input, texture, name, format);
        DdsTextureConverter.WritePair(output, result.Dds);
        Console.WriteLine($"Wrote {output} + .header ({result.Dds.Width}x{result.Dds.Height}, {result.Dds.MipCount} mips, {format}).");
        string json = UiSpriteBuilder.SerializePatchEntry(result.Patch);
        Console.WriteLine("nativeClient.spritePatches entry:");
        Console.WriteLine(json);
        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            WriteJsonFile(jsonOut, json);
        }

        return 0;
    }

    private static int RunUiBorder(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");
        string texture = RequireOption(opts, "--texture");
        string name = RequireOption(opts, "--name");
        PoeDdsFormat format = ParseUiSpriteFormat(opts.GetValueOrDefault("--format", "rgba8"));
        string? jsonOut = opts.GetValueOrDefault("--json-out");

        UiBorderBuildResult border;
        if (File.Exists(input))
        {
            border = UiSpriteBuilder.BuildBorderFromGridFile(input, texture, name, format);
        }
        else
        {
            string[] paths = input.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (paths.Length != 8)
            {
                throw new FileNotFoundException(
                    $"Border input '{input}' is neither an existing 3x3 grid image nor a comma-separated list of 8 border slot images.",
                    input);
            }

            border = UiSpriteBuilder.BuildBorderFromFiles(paths, texture, name, format);
        }

        WriteUiBorderOutputs(output, border, format, jsonOut);
        return 0;
    }

    private static void WriteUiBorderOutputs(string output, UiBorderBuildResult border, PoeDdsFormat format, string? jsonOut)
    {
        DdsTextureConverter.WritePair(output, border.Dds);
        Console.WriteLine($"Wrote {output} + .header ({border.Dds.Width}x{border.Dds.Height}, {border.Dds.MipCount} mips, {format}).");
        string json = UiSpriteBuilder.SerializePatches(border.Patches);
        Console.WriteLine("nativeClient.spritePatches entries:");
        Console.WriteLine(json);
        Console.WriteLine("border snippet:");
        Console.WriteLine(border.BorderSnippet);
        if (!string.IsNullOrWhiteSpace(jsonOut))
        {
            WriteJsonFile(jsonOut, json);
        }
    }

    private static void WriteJsonFile(string path, string json)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, json + Environment.NewLine);
    }

    private static PoeDdsFormat ParseUiSpriteFormat(string format)
    {
        string fmtStr = format.ToLowerInvariant();
        return fmtStr switch
        {
            "rgba8" or "rgba" => PoeDdsFormat.Rgba8,
            "rgba8-srgb" or "rgba-srgb" => PoeDdsFormat.Rgba8Srgb,
            "bc3" or "dxt5" => PoeDdsFormat.Bc3,
            "bc3-srgb" or "dxt5-srgb" => PoeDdsFormat.Bc3Srgb,
            "bc7" => PoeDdsFormat.Bc7,
            "bc7-srgb" => PoeDdsFormat.Bc7Srgb,
            _ => throw new ArgumentException($"Unsupported UI sprite DDS format '{format}' (use rgba8 (default) | bc3 | bc7, optionally with -srgb)."),
        };
    }

    private static int RunBuildMinimap(Dictionary<string, string> opts)
    {
        string manifestPath = RequireOption(opts, "--manifest");
        string outDir = RequireOption(opts, "--out");
        if (!File.Exists(manifestPath)) throw new FileNotFoundException($"Minimap manifest not found: '{manifestPath}'.", manifestPath);
        string baseDir = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"'{manifestPath}' is not valid JSON: {ex.Message}", ex);
        }

        using var _ = doc;
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("tiles", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException($"'{manifestPath}' needs a \"tiles\" array of {{ \"tdt\": \"Metadata/....tdt\", \"images\": [\"tile.png\"] }}.");
        }

        var tiles = new List<MinimapTileImages>();
        int index = 0;
        foreach (JsonElement t in list.EnumerateArray())
        {
            string where = $"Minimap manifest tile #{index++}";
            if (t.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{where} must be an object with \"tdt\" and \"images\".");
            string tdt = t.TryGetProperty("tdt", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
            if (tdt.Length == 0) throw new InvalidDataException($"{where}: \"tdt\" must be a .tdt path string.");
            where += $" ('{tdt}')";
            if (!t.TryGetProperty("images", out JsonElement imgs) || imgs.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException($"{where} needs an \"images\" array (1 image, or 4 for rotation 0..3).");
            }

            var images = new List<RgbaImage>();
            int k = 0;
            foreach (JsonElement i in imgs.EnumerateArray())
            {
                string file = i.ValueKind == JsonValueKind.String ? i.GetString()! : "";
                if (file.Length == 0) throw new InvalidDataException($"{where}: images[{k}] must be a file path string.");
                k++;
                images.Add(RgbaImage.DecodeFile(Path.IsPathRooted(file) ? file : Path.Combine(baseDir, file)));
            }

            tiles.Add(new MinimapTileImages(tdt, images));
        }

        if (tiles.Count == 0) throw new InvalidDataException($"'{manifestPath}' lists no tiles.");
        foreach (MinimapPackOutput pack in MinimapAtlasBuilder.Build(tiles))
        {
            WriteVirtualFile(outDir, pack.PackPath, pack.PackBytes);
            foreach (var (path, image) in pack.Pages)
            {
                WriteVirtualPair(outDir, path, DdsTextureConverter.ConvertFromRgba(image, PoeDdsFormat.Bc3Srgb, generateMipmaps: false));
            }

            Console.WriteLine($"Wrote {pack.PackPath} ({pack.Pages.Count} page(s): {string.Join(", ", pack.Pages.Select(pg => $"{pg.Path} {pg.Image.Width}x{pg.Image.Height}"))}).");
        }

        return 0;
    }

    private static int RunConvertGlb(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string outDir = RequireOption(opts, "--out");
        GlbScene scene = GlbParser.ParseFile(input);
        PoePetAssetBundle bundle = GlbToPoeMeshConverter.Convert(scene);
        foreach (var (vp, data) in bundle.Files)
        {
            WriteVirtualFile(outDir, vp, data);
        }

        Console.WriteLine($"Converted '{input}' -> {bundle.Files.Count} files in '{outDir}' ({bundle.VertexCount} verts, {bundle.TriangleCount} tris).");
        return 0;
    }

    internal static void WriteVirtualPair(string root, string path, DdsOutput pair)
    {
        WriteAllOrNothing(root,
        [
            (ResolveVirtualPath(root, path), pair.DdsBytes),
            (ResolveVirtualPath(root, path + ".header"), pair.HeaderBytes),
        ]);
    }

    internal static IEnumerable<string> EnumerateOverlayDds(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out string? dir))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(dir))
            {
                if (!OperatingSystem.IsWindows() && Path.GetFileName(entry).Contains('\\'))
                {
                    throw new InvalidDataException("Overlay file names cannot contain literal backslashes.");
                }

                string path = ResolveVirtualPath(root, Path.GetRelativePath(root, entry));
                if (Directory.Exists(path))
                {
                    pending.Push(path);
                }
                else if (path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                {
                    yield return path;
                }
            }
        }
    }

    internal static void ValidateMaxwellTextures(PoePetAssetBundle bundle)
    {
        if (bundle.MaterialBindings is not { Count: 2 } bindings ||
            bindings.Any(b => b.EmissivePath is not null || !string.Equals(b.NormalPath, bundle.FlatNormalTexturePath, StringComparison.OrdinalIgnoreCase)) ||
            !string.Equals(bindings[0].AlphaMode, "OPAQUE", StringComparison.OrdinalIgnoreCase) ||
            !(string.Equals(bindings[1].AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(bindings[1].AlphaMode, "BLEND", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("build-maxwell requires an opaque body and alpha whiskers, with only albedo maps and a shared flat normal.");
        }
    }

    internal static void TryDeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Must not replace the error in flight or fail a build that is already in place.
            Report(Console.Error, $"WARNING: could not delete the temporary folder '{path}': {ex.Message}");
        }
    }

    /// <summary>--name / --object-name become one file-name segment of the output paths.</summary>
    private static string ReadName(Dictionary<string, string> opts, string key, string fallback)
    {
        string name = opts.GetValueOrDefault(key, fallback);
        GlbTextureWriter.ValidatePortableSegment(name, key);
        return name;
    }

    private static float? ReadSpan(Dictionary<string, string> opts)
    {
        if (!opts.TryGetValue("--span", out string? text))
        {
            return null;
        }

        if (!float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value)
            || !float.IsFinite(value) || value <= 0)
        {
            throw new InvalidDataException("--span must be a positive finite number.");
        }

        return value;
    }

    private static int ReadMaxTextureSize(Dictionary<string, string> opts)
    {
        if (!opts.TryGetValue("--max-texture-size", out string? text))
        {
            return 0;
        }

        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int value)
            || value < 4 || value > GlbTextureWriter.MaxImageDimension)
        {
            throw new InvalidDataException($"--max-texture-size must be between 4 and {GlbTextureWriter.MaxImageDimension}.");
        }

        return value;
    }

    private static int RunConvertGlbFmt(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string outDir = RequireOption(opts, "--out");
        string modelName = ReadName(opts, "--name", Path.GetFileNameWithoutExtension(input));
        string artBase = GlbTextureWriter.VirtualPath(opts.GetValueOrDefault("--art-base", $"Art/Models/Mods/{modelName}").TrimEnd('/', '\\'));
        string metaBase = GlbTextureWriter.VirtualPath(opts.GetValueOrDefault("--meta-base", $"Metadata/Props/Mods/{modelName}").TrimEnd('/', '\\'));
        string objectName = ReadName(opts, "--object-name", modelName);
        float? span = ReadSpan(opts);
        bool emitAo = !opts.ContainsKey("--no-ao");
        bool centerBase = opts.ContainsKey("--center") || span.HasValue;
        int maxTextureSize = ReadMaxTextureSize(opts);

        GlbScene scene = GlbParser.ParseFile(input);
        PoeFmtAssetBundle bundle = GlbToFmtConverter.Convert(scene, new PoeFmtMeshOptions
        {
            ArtBasePath = artBase,
            MetadataBasePath = metaBase,
            ModelBaseName = modelName,
            ObjectBaseName = objectName,
            TargetLongestHorizontalSpan = span,
            CenterBase = centerBase,
            EmitAoWrapper = emitAo,
            Bc7Textures = opts.ContainsKey("--bc7"),
        });

        WriteBundle(outDir, bundle.Files, opts.ContainsKey("--textures") ? BuildMaterialTextures(scene, bundle.MaterialBindings, bundle.FlatNormalTexturePath, maxTextureSize) : null, bundle.MaterialBindings, bundle.FlatNormalTexturePath);

        Report(Console.Out,
            $"Converted '{input}' -> {bundle.Files.Count} static mesh file(s) in '{outDir}': " +
            $"{bundle.FmtVirtualPath} ({bundle.VertexCount} verts, {bundle.TriangleCount} tris, {bundle.Shapes.Count} shape(s)" +
            (bundle.Attachments.Count > 0 ? $", attachments [{string.Join(", ", bundle.Attachments.Select(a => $"{a.Name} ({a.Points.Count} pt)"))}]" : string.Empty) + ").");
        return 0;
    }

    private static int RunConvertGlbSmd(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string outDir = RequireOption(opts, "--out");
        string modelName = ReadName(opts, "--name", Path.GetFileNameWithoutExtension(input));
        string artBase = GlbTextureWriter.VirtualPath(opts.GetValueOrDefault("--art-base", $"Art/Models/Mods/{modelName}").TrimEnd('/', '\\'));
        string metaBase = GlbTextureWriter.VirtualPath(opts.GetValueOrDefault("--meta-base", $"Metadata/Models/Mods/{modelName}").TrimEnd('/', '\\'));
        string objectName = ReadName(opts, "--object-name", modelName);
        if (!byte.TryParse(opts.GetValueOrDefault("--fps", "30"), System.Globalization.CultureInfo.InvariantCulture, out byte fps) || fps == 0)
        {
            throw new InvalidDataException("--fps must be between 1 and 255.");
        }

        float? span = ReadSpan(opts);
        bool emitAo = !opts.ContainsKey("--no-ao");
        bool centerBase = opts.ContainsKey("--center") || span.HasValue;
        int maxTextureSize = ReadMaxTextureSize(opts);
        AstSkeleton? bindTo = null;
        string? bindAst = null;
        string? bindAmd = null;
        if (opts.TryGetValue("--bind-to", out string? bindFile))
        {
            if (opts.ContainsKey("--clips"))
            {
                throw new ArgumentException("--bind-to uses the stock rig and cannot be combined with --clips.");
            }

            bindAst = RequireOption(opts, "--bind-ast-path").Replace('\\', '/');
            bindAmd = opts.TryGetValue("--bind-amd-path", out string? amdOpt) ? amdOpt.Replace('\\', '/') : Path.ChangeExtension(bindAst, ".amd");
            if (centerBase)
            {
                throw new ArgumentException("--bind-to cannot be combined with --span or --center: the mesh must stay on the stock skeleton.");
            }

            bindTo = PoeAstWriter.Read(File.ReadAllBytes(bindFile), skipTracks: true);
        }
        else if (opts.ContainsKey("--bind-ast-path") || opts.ContainsKey("--bind-amd-path"))
        {
            throw new ArgumentException("--bind-ast-path and --bind-amd-path need --bind-to.");
        }
        Dictionary<string, GlbClipSettings> clipSettings = opts.TryGetValue("--clips", out string? clipsPath)
            ? GlbClipSettingsJson.Parse(File.ReadAllText(clipsPath))
            : [];

        GlbScene scene = GlbParser.ParseFile(input);
        PoeSmdAssetBundle bundle = GlbToSmdConverter.Convert(scene, new PoeSmdMeshOptions
        {
            ArtBasePath = artBase,
            MetadataBasePath = metaBase,
            ModelBaseName = modelName,
            ObjectBaseName = objectName,
            AnimationFps = fps,
            TargetLongestHorizontalSpan = span,
            CenterBase = centerBase,
            EmitAoWrapper = emitAo,
            BindSkeleton = bindTo,
            BindAstPath = bindAst,
            BindAmdPath = bindAmd,
            ClipSettings = clipSettings,
            Bc7Textures = opts.ContainsKey("--bc7"),
        });

        WriteBundle(outDir, bundle.Files, opts.ContainsKey("--textures") ? BuildMaterialTextures(scene, bundle.MaterialBindings, bundle.FlatNormalTexturePath, maxTextureSize) : null, bundle.MaterialBindings, bundle.FlatNormalTexturePath);

        Report(Console.Out,
            $"Converted '{input}' -> {bundle.Files.Count} skinned mesh file(s) in '{outDir}': " +
            $"{bundle.SmdVirtualPath} ({bundle.VertexCount} verts, {bundle.TriangleCount} tris, {bundle.BoneCount} bone(s), {bundle.AnimationNames.Count} clip(s)).");
        return 0;
    }

    private static int RunExportGlb(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");
        int lod = 0;
        if (opts.TryGetValue("--lod", out string? lodStr)
            && (!int.TryParse(lodStr, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out lod)))
        {
            throw new ArgumentException($"--lod must be a LOD number (0, 1, ...), got '{lodStr}'.");
        }

        using Bundles2Reader.HybridOodleDecoder? decoder = OpenOozDecoder(opts);
        PoeGlbSource source = PoeGlbSourceLoader.Load(
            input,
            opts.GetValueOrDefault("--ast"),
            opts.GetValueOrDefault("--sm"),
            opts.GetValueOrDefault("--root"),
            lod,
            decoder is null ? null : (comp, rawSize) => decoder.Decompress(comp.Span, rawSize));
        PoeGlbExportResult result = PoeToGlbExporter.Export(source.Mesh, source.Skeleton, source.BaseColorPngByMaterial, source.AlphaMaskMaterials);

        string? dir = Path.GetDirectoryName(Path.GetFullPath(output));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(output, result.Glb);
        foreach (string notice in source.Notices.Concat(result.Notices))
        {
            Console.WriteLine($"NOTE: {notice}");
        }

        Console.WriteLine(
            $"Exported '{input}' -> '{output}': {source.Mesh.Positions.Count} verts, {source.Mesh.Indices.Count / 3} tris, " +
            $"{source.Mesh.Shapes.Count} shape(s), {source.Skeleton?.Bones.Count ?? 0} bone(s), " +
            $"{source.Skeleton?.Animations.Count ?? 0} clip(s), {source.BaseColorPngByMaterial.Count} texture(s), LOD {source.Lod}/{source.LodCount}.");
        return 0;
    }

    private static int RunCopyClip(Dictionary<string, string> opts)
    {
        string astPath = RequireOption(opts, "--ast");
        string amdPath = RequireOption(opts, "--amd");
        string source = RequireOption(opts, "--from");
        string name = RequireOption(opts, "--name");
        string contact = RequireOption(opts, "--contact");
        string outDir = RequireOption(opts, "--out");
        if (!double.TryParse(contact, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out double fraction))
        {
            throw new ArgumentException($"--contact must be a fraction of the clip such as 0.85, got '{contact}'.");
        }

        AstSkeleton skeleton = ReadAst(File.ReadAllBytes(astPath), opts);
        AmdDocument amd = PoeAmdFile.Read(File.ReadAllBytes(amdPath));
        ClipCopyResult result = PoeClipCopy.CopyWithContact(skeleton, amd, source, name, fraction);

        Directory.CreateDirectory(outDir);
        string outAst = Path.Combine(outDir, Path.GetFileName(astPath));
        string outAmd = Path.Combine(outDir, Path.GetFileName(amdPath));
        if (string.Equals(Path.GetFullPath(outAst), Path.GetFullPath(astPath), StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFullPath(outAmd), Path.GetFullPath(amdPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("--out must not be the folder of the input files (they would be overwritten).");
        }

        File.WriteAllBytes(outAst, PoeAstWriter.WriteV7(result.Skeleton));
        File.WriteAllBytes(outAmd, PoeAmdFile.Write(result.Amd));
        Console.WriteLine(
            $"Copied '{source}' to '{name}': index {result.Index}, length {result.LengthMs} ms, contact {result.ContactMs} ms " +
            $"-> '{outAst}', '{outAmd}' (version 7 .ast).");
        return 0;
    }

    private static int RunRoundtripCheck(Dictionary<string, string> opts)
    {
        string corpus = RequireOption(opts, "--corpus");
        if (!Directory.Exists(corpus))
        {
            throw new DirectoryNotFoundException($"Corpus folder not found: '{corpus}'.");
        }

        using Bundles2Reader.HybridOodleDecoder? decoder = OpenOozDecoder(opts);
        IReadOnlyList<PoeGlbRoundTripReport> reports = PoeGlbRoundTrip.CheckCorpus(
            corpus,
            decoder is null ? null : (comp, rawSize) => decoder.Decompress(comp.Span, rawSize));
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        Console.WriteLine("status | file | verts | tris | bones | clips | pos err | uv err | normal err (deg) | weight err | bind err | rest pose err | key err | key rot err (deg) | stable | detail");
        foreach (PoeGlbRoundTripReport r in reports)
        {
            Console.WriteLine(string.Join(
                " | ",
                r.Status,
                Path.GetRelativePath(corpus, r.File),
                r.Vertices.ToString(ci),
                r.Triangles.ToString(ci),
                r.Bones.ToString(ci),
                r.Clips.ToString(ci),
                r.MaxPositionError.ToString("G3", ci),
                r.MaxUvError.ToString("G3", ci),
                r.MaxNormalAngleDegrees.ToString("G3", ci),
                r.MaxWeightError.ToString("G3", ci),
                r.MaxBindError.ToString("G3", ci),
                r.MaxRestPoseError.ToString("G3", ci),
                r.MaxKeyError.ToString("G3", ci),
                r.MaxKeyRotationDegrees.ToString("G3", ci),
                r.Status == "SKIP" ? "-" : (r.Stable ? "yes" : "no"),
                r.Warnings.Length == 0 ? r.Detail : (r.Detail.Length == 0 ? $"warning: {r.Warnings}" : $"{r.Detail}; warning: {r.Warnings}")));
        }

        int pass = reports.Count(r => r.Status == "PASS");
        int fail = reports.Count(r => r.Status == "FAIL");
        int skip = reports.Count(r => r.Status == "SKIP");
        int needOoz = reports.Count(r => r.Status == "SKIP" && r.Detail.StartsWith(PoeGlbRoundTrip.NeedsOozPrefix, StringComparison.Ordinal));
        Console.WriteLine($"{pass} passed, {fail} failed, {skip} skipped.");
        if (needOoz > 0)
        {
            Console.WriteLine($"{needOoz} of the skipped files were not checked because their rig.ast tracks need --ooz <ooz_worker.mjs>.");
        }

        if (pass == 0)
        {
            Console.WriteLine("Nothing was checked: no file passed, so this run proves nothing (exit 1).");
        }
        return fail > 0 || pass == 0 ? 1 : 0;
    }

    private static Bundles2Reader.HybridOodleDecoder? OpenOozDecoder(Dictionary<string, string> opts)
    {
        if (!opts.TryGetValue("--ooz", out string? oozWorker))
        {
            return null;
        }

        if (!File.Exists(oozWorker))
        {
            throw new FileNotFoundException($"ooz worker not found: '{oozWorker}'.", oozWorker);
        }

        return new Bundles2Reader.HybridOodleDecoder(oozWorker);
    }

    /// <summary>Reads an <c>.ast</c> with tracks, using the ooz worker from <c>--ooz</c> for chunks Kraken cannot decode.</summary>
    private static AstSkeleton ReadAst(byte[] data, Dictionary<string, string> opts)
    {
        using Bundles2Reader.HybridOodleDecoder? decoder = OpenOozDecoder(opts);
        return decoder is null
            ? PoeAstWriter.Read(data)
            : PoeAstWriter.Read(data, (comp, rawSize) => decoder.Decompress(comp.Span, rawSize));
    }

    private static int RunInspectMesh(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        if (!File.Exists(input))
        {
            throw new FileNotFoundException($"Mesh/skeleton file not found: '{input}'.", input);
        }

        string ext = Path.GetExtension(input).ToLowerInvariant();
        byte[] data = File.ReadAllBytes(input);
        string? headerPath = opts.GetValueOrDefault("--header");
        if (string.IsNullOrWhiteSpace(headerPath) && File.Exists(input + ".header"))
        {
            headerPath = input + ".header";
        }

        switch (ext)
        {
            case ".fmt":
                {
                    FmtValidationInfo info = !string.IsNullOrWhiteSpace(headerPath)
                        ? PoeFmtWriter.Validate(data, File.ReadAllBytes(headerPath))
                        : PoeFmtWriter.Inspect(data);
                    Console.WriteLine(
                        $"FMT v{info.Version} (lver={info.LodVersion}, flags=0x{info.Flags:X}): " +
                        $"{info.VertexCount} verts, {info.TriangleCount} tris, {info.Shapes.Count} shape(s), {info.AttachmentCount} attachment(s)");
                    Console.WriteLine(
                        $"  Bounds: X[{info.Bounds.MinX:0.###}, {info.Bounds.MaxX:0.###}] " +
                        $"Y[{info.Bounds.MinY:0.###}, {info.Bounds.MaxY:0.###}] " +
                        $"Z[{info.Bounds.MinZ:0.###}, {info.Bounds.MaxZ:0.###}]");
                    foreach (PoeFmtShape s in info.Shapes)
                    {
                        Console.WriteLine($"  Shape '{s.Name}': [{s.FirstIndex}..+{s.IndexCount}) mat='{s.MaterialPath}'");
                    }

                    return 0;
                }

            case ".smd":
                {
                    SmdValidationInfo info = !string.IsNullOrWhiteSpace(headerPath) && data.Length > 0 && data[0] == 3
                        ? PoeSmdWriter.Validate(data, File.ReadAllBytes(headerPath))
                        : PoeSmdWriter.Inspect(data);
                    Console.WriteLine(
                        $"SMD v{info.Version}: {info.VertexCount} verts, {info.TriangleCount} tris, {info.Shapes.Count} shape(s)");
                    Console.WriteLine(
                        $"  Bounds: X[{info.Bounds.MinX:0.###}, {info.Bounds.MaxX:0.###}] " +
                        $"Y[{info.Bounds.MinY:0.###}, {info.Bounds.MaxY:0.###}] " +
                        $"Z[{info.Bounds.MinZ:0.###}, {info.Bounds.MaxZ:0.###}]");
                    foreach (PoeShapeRange s in info.Shapes)
                    {
                        Console.WriteLine($"  Shape '{s.Name}': [{s.FirstIndex}..+{s.IndexCount})");
                    }

                    return 0;
                }

            case ".ast":
                {
                    AstSkeleton skel;
                    string? trackError = null;
                    try
                    {
                        skel = ReadAst(data, opts);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        // Bones and clip headers are still readable when only the Oodle track bundle cannot be decoded.
                        trackError = ex.Message;
                        skel = PoeAstWriter.Read(data, skipTracks: true);
                    }

                    Console.WriteLine(
                        $"AST v{skel.Version}: {skel.Bones.Count} bone(s), {skel.Animations.Count} animation(s), {skel.LightCount} light(s)");
                    if (trackError is not null)
                    {
                        Console.WriteLine($"  Tracks not read: {trackError}");
                    }
                    for (int i = 0; i < skel.Bones.Count; i++)
                    {
                        AstBone b = skel.Bones[i];
                        Console.WriteLine($"  Bone[{i}] '{b.Name}' parent={b.ParentIndex}");
                    }

                    foreach (AstAnimationClip anim in skel.Animations)
                    {
                        Console.WriteLine(
                            $"  Anim '{anim.Name}': fps={anim.Fps} playback='{(char)anim.Playback}' tracks={(trackError is null ? anim.Tracks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "?")}");
                    }

                    return 0;
                }

            default:
                throw new ArgumentException($"Unsupported mesh/skeleton extension '{ext}' (expected .fmt, .smd, or .ast).");
        }
    }

    private static int RunConvertAudio(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");
        OggVorbisInfo info = AudioTranscoder.TranscodeToOggVorbis(input, output);
        Console.WriteLine($"Transcoded '{input}' -> '{output}' ({info.SampleRate}Hz, {info.Channels}ch Vorbis, {info.FileSizeBytes} bytes).");
        return 0;
    }

    private static int RunPatchDat(Dictionary<string, string> opts)
    {
        string clientDir = RequireOption(opts, "--client");
        string outDir = RequireOption(opts, "--out");
        (byte[] mtx, byte[] gs, byte[] pet) = LoadStockDatTables(clientDir);
        PatchedPetMtxResult res = MaxwellDatPatcher.AppendPetMtx(mtx, gs, pet);
        WriteVirtualFile(outDir, "Data/MtxTypes.datc64", res.MtxTypesBytes);
        WriteVirtualFile(outDir, "Data/MtxTypeGameSpecific.datc64", res.MtxTypeGameSpecificBytes);
        WriteVirtualFile(outDir, "Data/Pet.datc64", res.PetBytes);
        Console.WriteLine($"Patched 3 .datc64 tables into '{outDir}/Data' (Pet row {res.PetRowIndex}).");
        return 0;
    }

    private static int RunMergeDatPatches(Dictionary<string, string> opts)
    {
        string clientDir = RequireOption(opts, "--client");
        string patchesArg = RequireOption(opts, "--patches");
        string outDir = RequireOption(opts, "--out");
        string? schemaPath = opts.GetValueOrDefault("--schema");

        List<string> patchFiles = ResolvePatchFiles(patchesArg);
        if (patchFiles.Count == 0)
        {
            throw new InvalidOperationException($"No .datpatch.json files found in '{patchesArg}'.");
        }

        List<DatPatchDocument> docs = patchFiles.Select(DatPatchDocument.LoadStandaloneMergeInput).ToList();
        Dat64SchemaRegistry schema = string.IsNullOrWhiteSpace(schemaPath)
            ? Dat64SchemaRegistry.LoadDefault329()
            : Dat64SchemaRegistry.LoadFromFile(schemaPath);

        using var source = new DirectoryDat64Source(clientDir);
        DatPatchMergeResult result = DatPatchMerger.Merge(source, docs, schema, outDir);

        Console.WriteLine($"Merged {docs.Count} mod patch(es) into '{outDir}' (digest={result.RowMap.Digest}):");
        foreach (var (tableName, tbl) in result.RowMap.Tables)
        {
            Console.WriteLine($"  Data/{tableName}.datc64: {tbl.StockRowCount} -> {tbl.MergedRowCount} rows ({tbl.Entries.Count} mapped entries, sha256={tbl.TableSha256[..12]}...)");
        }

        foreach (GeneratedOverlayEntry ov in result.RowMap.GeneratedOverlays)
        {
            Console.WriteLine($"  Overlay {ov.VirtualPath} (sha256={ov.Sha256[..12]}...)");
        }

        return 0;
    }

    private static List<string> ResolvePatchFiles(string patchesArg)
    {
        var files = new List<string>();
        foreach (string token in patchesArg.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Directory.Exists(token))
            {
                files.AddRange(Directory.EnumerateFiles(token, "*.datpatch.json", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            }
            else if (File.Exists(token))
            {
                files.Add(token);
            }
            else
            {
                throw new FileNotFoundException($"Patch file or directory not found: '{token}'.", token);
            }
        }

        return files;
    }

    private static (byte[] MtxTypes, byte[] MtxTypeGameSpecific, byte[] Pet) LoadStockDatTables(string clientOrDatDir)
    {
        // Support either a loose baseline folder containing Data/*.datc64 (or *.datc64 directly) OR a PoE Steam Client folder with Bundles2/_.index.bin!
        string looseMtx = Path.Combine(clientOrDatDir, "Data", "MtxTypes.datc64");
        string looseGs = Path.Combine(clientOrDatDir, "Data", "MtxTypeGameSpecific.datc64");
        string loosePet = Path.Combine(clientOrDatDir, "Data", "Pet.datc64");
        if (File.Exists(looseMtx) && File.Exists(looseGs) && File.Exists(loosePet))
        {
            return (File.ReadAllBytes(looseMtx), File.ReadAllBytes(looseGs), File.ReadAllBytes(loosePet));
        }

        string directMtx = Path.Combine(clientOrDatDir, "MtxTypes.datc64");
        string directGs = Path.Combine(clientOrDatDir, "MtxTypeGameSpecific.datc64");
        string directPet = Path.Combine(clientOrDatDir, "Pet.datc64");
        if (File.Exists(directMtx) && File.Exists(directGs) && File.Exists(directPet))
        {
            return (File.ReadAllBytes(directMtx), File.ReadAllBytes(directGs), File.ReadAllBytes(directPet));
        }

        using Bundles2Reader bundles = Bundles2Reader.Open(clientOrDatDir);
        return (
            bundles.ReadFile("Data/MtxTypes.datc64"),
            bundles.ReadFile("Data/MtxTypeGameSpecific.datc64"),
            bundles.ReadFile("Data/Pet.datc64"));
    }

    private static (byte[] BaseItemTypes, byte[] ItemVisualIdentity, byte[] CurrencyItems) LoadCurrencyDatTables(
        string clientOrDatDir,
        string? baseOverlayDir = null)
    {
        // Prefer layering onto an existing patched overlay when provided (and when all 3 currency tables are present there).
        if (!string.IsNullOrWhiteSpace(baseOverlayDir) && TryLoadLooseCurrencyDatTables(baseOverlayDir, out var layered))
        {
            return layered;
        }

        if (TryLoadLooseCurrencyDatTables(clientOrDatDir, out var loose))
        {
            return loose;
        }

        using Bundles2Reader bundles = Bundles2Reader.Open(clientOrDatDir);
        return (
            bundles.ReadFile("Data/BaseItemTypes.datc64"),
            bundles.ReadFile("Data/ItemVisualIdentity.datc64"),
            bundles.ReadFile("Data/CurrencyItems.datc64"));
    }

    private static bool TryLoadLooseCurrencyDatTables(
        string dir,
        out (byte[] BaseItemTypes, byte[] ItemVisualIdentity, byte[] CurrencyItems) tables)
    {
        string[] subdirs = [Path.Combine(dir, "Data"), dir];
        foreach (string sub in subdirs)
        {
            string bit = Path.Combine(sub, "BaseItemTypes.datc64");
            string ivi = Path.Combine(sub, "ItemVisualIdentity.datc64");
            string cur = Path.Combine(sub, "CurrencyItems.datc64");
            if (File.Exists(bit) && File.Exists(ivi) && File.Exists(cur))
            {
                tables = (File.ReadAllBytes(bit), File.ReadAllBytes(ivi), File.ReadAllBytes(cur));
                return true;
            }
        }

        tables = default;
        return false;
    }

    private static void VerifyUtf16TextFile(string path, bool expectBom, string mustContain)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bool hasBom = bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
        if (expectBom && !hasBom)
        {
            throw new InvalidDataException($"Expected UTF-16LE BOM in '{path}'.");
        }

        if (!expectBom && hasBom)
        {
            throw new InvalidDataException($"Unexpected UTF-16LE BOM in '{path}'.");
        }

        string text = Encoding.Unicode.GetString(bytes, hasBom ? 2 : 0, bytes.Length - (hasBom ? 2 : 0));
        if (!text.Contains(mustContain, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"File '{path}' does not contain expected token '{mustContain}'.");
        }
    }

    private static GlbTextureSet BuildMaterialTextures(GlbScene scene, IReadOnlyList<PoeMaterialTextureBinding>? bindings, string flatNormalPath, int maxTextureSize) =>
        GlbTextureWriter.BuildMaterialTextures(scene, bindings ?? [], flatNormalPath, 0, maxTextureSize);

    /// <summary>Writes the mesh files and, when given, the textures; everything was converted before the first write.</summary>
    private static void WriteBundle(
        string outDir,
        IEnumerable<KeyValuePair<string, byte[]>> files,
        GlbTextureSet? textures,
        IReadOnlyList<PoeMaterialTextureBinding>? bindings,
        string bundleFlatNormalPath)
    {
        bindings ??= [];
        // Every texture a .mat of this bundle names; the shared flat normal only counts when a material uses it.
        var named = new HashSet<string>(
            bindings.DistinctBy(b => b.MaterialPath, StringComparer.OrdinalIgnoreCase)
                .SelectMany(b => new[] { b.AlbedoPath, b.NormalPath, b.MetallicRoughnessPath, b.OcclusionPath, b.EmissivePath })
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase);
        string? flatNormalPath = named.Contains(bundleFlatNormalPath) ? bundleFlatNormalPath : null;

        // Resolve every path first so a bad --art-base/--name fails before anything is written.
        var writes = files.Select(f => (Full: ResolveVirtualPath(outDir, f.Key), f.Value)).ToList();
        foreach (var (vp, dds) in textures?.Files ?? [])
        {
            writes.Add((ResolveVirtualPath(outDir, vp), dds.DdsBytes));
            writes.Add((ResolveVirtualPath(outDir, vp + ".header"), dds.HeaderBytes));
        }

        WriteAllOrNothing(outDir, writes);

        // Older builds named the shared flat normal "_flat_normal.dds"; the new .mat files name "_flat-normal.dds"
        // (with or without --textures), so a hand-made or older file under the old name is no longer used.
        if (bundleFlatNormalPath.EndsWith("_flat-normal.dds", StringComparison.OrdinalIgnoreCase))
        {
            string oldVirtual = bundleFlatNormalPath[..^"_flat-normal.dds".Length] + "_flat_normal.dds";
            string old = ResolveVirtualPath(outDir, oldVirtual, allowLinks: true);
            // A material named "flat" with its own normal gets exactly that name; it is live, not stale.
            string folder = Path.GetDirectoryName(old)!;
            if (!named.Contains(oldVirtual) && Directory.Exists(folder) &&
                Directory.EnumerateFiles(folder).Any(f => string.Equals(Path.GetFileName(f), Path.GetFileName(old), StringComparison.OrdinalIgnoreCase)))
            {
                string now = flatNormalPath is null
                    ? "no new .mat names a flat normal"
                    : $"the new .mat files name '{Path.GetFileName(flatNormalPath)}'";
                Report(Console.Error, $"WARNING: The name '{old}' is from an older conversion; {now}. Check existing materials before moving any pair.");
            }
        }

        // Without --textures nothing writes the shared flat normal; say which file the .mat files expect.
        if (textures is null && flatNormalPath is not null &&
            (!File.Exists(ResolveVirtualPath(outDir, flatNormalPath, allowLinks: true)) || !File.Exists(ResolveVirtualPath(outDir, flatNormalPath + ".header", allowLinks: true))))
        {
            Report(Console.Error,
                $"NOTE: the .mat files name the shared flat normal '{flatNormalPath}'; add it to the mod with its .header (or run with --textures).");
        }

        if (textures is null)
        {
            return;
        }

        foreach (string warning in textures.Warnings)
        {
            Report(Console.Error, $"WARNING: {warning}");
        }

        foreach (string path in textures.Missing)
        {
            Report(Console.Error, $"WARNING: no usable embedded image for '{path}' (named by a .mat); not written.");
        }

        Report(Console.Out, $"Textures: {textures.Files.Count} .dds written, {textures.Missing.Count} missing.");
    }

    /// <summary>
    /// Writes every file into a staging folder under <paramref name="outDir"/>, then moves them into place; a failure
    /// at any point puts back the files that were there before (and removes folders it created), so the output is
    /// either the old set or the new one. A staging folder left by a killed run is reported, not deleted: it may hold
    /// the previous files.
    /// </summary>
    /// <remarks>An existing file is replaced, not written through. Holds the lock file <see cref="StageLockPath"/> names while it runs, so a second
    /// conversion into the same folder fails instead of mixing its files with this one's.</remarks>
    private const string PruneGuardLockName = "lece-staging-prune.lock";

    private static bool IsLockContention(IOException ex) =>
        ex.HResult == (OperatingSystem.IsWindows() ? unchecked((int)0x80070020) : OperatingSystem.IsMacOS() ? 35 : 11);

    private static FileStream? TryAcquirePruneGuard(string lockDir, int maxWaitMs)
    {
        string guardPath = Path.Combine(lockDir, PruneGuardLockName);
        int deadline = Environment.TickCount + maxWaitMs;
        while (true)
        {
            try
            {
                return new FileStream(guardPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                if (maxWaitMs <= 0 || Environment.TickCount - deadline >= 0)
                {
                    return null;
                }

                Thread.Sleep(10);
            }
        }
    }

    internal static void WriteAllOrNothing(string outDir, IReadOnlyList<(string Full, byte[] Data)> writes, Action? verifyAfterMove = null)
    {
        string root = Path.GetFullPath(outDir);
        string lockPath = StageLockPath(root);
        string? lockDir = Path.GetDirectoryName(lockPath);
        FileStream held;
        using (FileStream? pruneGuard = lockDir is not null
            ? TryAcquirePruneGuard(lockDir, maxWaitMs: 5000) ?? throw new IOException($"Timed out waiting for staging lock directory '{lockDir}'; wait for the other conversion to finish.")
            : null)
        {
            try
            {
                held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            // ERROR_SHARING_VIOLATION on Windows, EWOULDBLOCK on Unix. Preserve other errors and their paths.
            catch (IOException ex) when (IsLockContention(ex))
            {
                throw new IOException($"Another conversion is writing into '{root}' (it holds '{lockPath}'); wait for it to finish.", ex);
            }

            try
            {
                File.SetLastWriteTimeUtc(held.SafeFileHandle, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        var warnings = new List<string>();
        try
        {
            using var outputLock = held;

            if (lockDir is not null)
            {
                PruneStaleLocks(lockDir, DateTime.UtcNow - TimeSpan.FromDays(7), lockPath);
            }

            var createdRoot = new List<string>();
            try
            {
                CreateDirectoryTracked(root, createdRoot);
                WriteAllOrNothingLocked(root, writes, warnings, verifyAfterMove);
            }
            catch
            {
                RemoveEmptyDirectories(createdRoot);
                throw;
            }
        }
        finally
        {
            foreach (string warning in warnings)
            {
                Report(Console.Error, warning);
            }
        }
    }

    internal static string StageLockDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        bool isFallbackTemp = string.IsNullOrWhiteSpace(localAppData);
        string lockDir = !isFallbackTemp
            ? Path.Combine(localAppData, "LocalExile", "AssetPipeline", "locks")
            : Path.Combine(Path.GetTempPath(), $"lece-assetpipeline-locks-{Environment.UserName}");

        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(lockDir);
        }
        else
        {
            if (new DirectoryInfo(lockDir).LinkTarget is not null)
            {
                throw new IOException($"Staging lock directory '{lockDir}' must not be a link.");
            }

            Directory.CreateDirectory(lockDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (new DirectoryInfo(lockDir).LinkTarget is not null)
            {
                throw new IOException($"Staging lock directory '{lockDir}' must not be a link.");
            }

            if (isFallbackTemp && (File.GetUnixFileMode(lockDir) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            {
                throw new IOException($"Staging lock directory '{lockDir}' must not be group- or world-writable.");
            }
        }

        return lockDir;
    }

    internal static void PruneStaleLocks(string lockDir, DateTime cutoffUtc, string? excludePath = null)
    {
        try
        {
            if (!Directory.Exists(lockDir))
            {
                return;
            }

            // Serialize stale-lock unlinking against WriteAllOrNothing lock acquisition so Unix unlink
            // can never race with another process opening an older lock file on the same path.
            using FileStream? pruneGuard = TryAcquirePruneGuard(lockDir, maxWaitMs: 0);
            if (pruneGuard is null)
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(lockDir, "lece-staging-*.lock"))
            {
                if (string.Equals(Path.GetFileName(file), PruneGuardLockName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (excludePath is not null && string.Equals(file, excludePath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    bool shouldDelete = false;
                    // Acquire FileShare.None non-blockingly so we never unlink a lock held by another process on Unix.
                    using (var candidate = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        if (File.GetLastWriteTimeUtc(candidate.SafeFileHandle) < cutoffUtc)
                        {
                            if (!OperatingSystem.IsWindows())
                            {
                                File.Delete(file);
                            }
                            else
                            {
                                shouldDelete = true;
                            }
                        }
                    }

                    if (shouldDelete)
                    {
                        File.Delete(file);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// The lock file for an output folder: in a per-user lock folder, named by a hash of the folder's full path,
    /// and kept across runs (stale locks older than 7 days are pruned best-effort). Outside the output, so a killed
    /// run leaves nothing in the mod; not unlinked on close, so two concurrent runs can never lock two different
    /// inodes for one folder on Linux.
    /// </summary>
    internal static string StageLockPath(string root)
    {
        var directory = new DirectoryInfo(root);
        string key = Path.GetPathRoot(directory.FullName)!;
        var parts = new Stack<string>();
        for (; directory.Parent is not null; directory = directory.Parent)
        {
            parts.Push(directory.Name);
        }

        foreach (string part in parts)
        {
            key = Path.Combine(key, part);
            if (Directory.Exists(key))
            {
                key = Directory.ResolveLinkTarget(key, returnFinalTarget: true)?.FullName ?? key;
            }
        }

        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            key = key.ToUpperInvariant();
        }

        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Environment.UserName + "\0" + key));
        return Path.Combine(StageLockDirectory(), $"lece-staging-{Convert.ToHexString(hash, 0, 8)}.lock");
    }

    private static void WriteAllOrNothingLocked(string root, IReadOnlyList<(string Full, byte[] Data)> writes, List<string> warnings, Action? verifyAfterMove)
    {
        // The lock is held, so no running conversion owns these.
        foreach (string stale in Directory.GetDirectories(root, ".lece-staging-*"))
        {
            warnings.Add($"WARNING: '{stale}' was left by an interrupted run and may hold previous files ({StageManifestName} there says where each old-<n> file came from); check it, then delete it.");
        }

        string stage = Path.Combine(root, $".lece-staging-{Guid.NewGuid():N}");
        var done = new List<(string Full, string? Backup, bool Wrote)>();
        var createdDirs = new List<string>();
        try
        {
            CreateDirectoryTracked(stage, createdDirs);
            for (int i = 0; i < writes.Count; i++)
            {
                if (Directory.Exists(writes[i].Full))
                {
                    throw new IOException($"Cannot write '{writes[i].Full}': a folder has that name.");
                }

                File.WriteAllBytes(Path.Combine(stage, i.ToString(CultureInfo.InvariantCulture)), writes[i].Data);
            }

            // A killed run leaves the old files as old-<n>; the manifest maps them back to their paths.
            File.WriteAllLines(Path.Combine(stage, StageManifestName),
                writes.Select((w, i) => $"old-{i.ToString(CultureInfo.InvariantCulture)}\t{Path.GetRelativePath(root, w.Full)}"));

            for (int i = 0; i < writes.Count; i++)
            {
                string full = writes[i].Full;
                CreateDirectoryTracked(Path.GetDirectoryName(full)!, createdDirs);
                string? backup = null;
                if (File.Exists(full))
                {
                    // Changing attributes on the backup would also change other hard links.
                    if (OperatingSystem.IsWindows() && File.GetAttributes(full).HasFlag(FileAttributes.ReadOnly))
                    {
                        throw new IOException($"Cannot replace read-only file '{full}'.");
                    }

                    backup = Path.Combine(stage, $"old-{i.ToString(CultureInfo.InvariantCulture)}");
                    File.Move(full, backup);
                }

                try
                {
                    File.Move(Path.Combine(stage, i.ToString(CultureInfo.InvariantCulture)), full);
                }
                catch
                {
                    // Not written by this run: only its backup (if any) is put back, the path itself is never deleted.
                    done.Add((full, backup, false));
                    throw;
                }

                done.Add((full, backup, true));
            }

            verifyAfterMove?.Invoke();
        }
        catch
        {
            bool restored = true;
            for (int i = done.Count - 1; i >= 0; i--)
            {
                (string full, string? backup, bool wrote) = done[i];
                try
                {
                    if (wrote && File.Exists(full) && (backup is null || File.Exists(backup)))
                    {
                        File.Delete(full);
                    }

                    if (backup is not null && File.Exists(backup))
                    {
                        File.Move(backup, full);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep restoring the others; the original error is what gets reported.
                    restored = false;
                }
            }

            if (restored)
            {
                RemoveStage(stage, warnings);
            }
            else
            {
                warnings.Add($"WARNING: some previous files could not be put back; they are in '{stage}' ({StageManifestName} says where each old-<n> file came from).");
            }

            RemoveEmptyDirectories(createdDirs);
            throw;
        }

        RemoveStage(stage, warnings);
    }

    /// <summary>Removes the folders a run created (innermost last in the list) that are still empty.</summary>
    private static void RemoveEmptyDirectories(List<string> created)
    {
        for (int i = created.Count - 1; i >= 0; i--)
        {
            try
            {
                if (Directory.Exists(created[i]) && !Directory.EnumerateFileSystemEntries(created[i]).Any())
                {
                    Directory.Delete(created[i]);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    internal const string StageManifestName = "manifest.txt";

    private static void CreateDirectoryTracked(string dir, List<string> created)
    {
        var missing = new Stack<string>();
        for (string? d = dir; d is not null && !Directory.Exists(d); d = Path.GetDirectoryName(d))
        {
            missing.Push(d);
        }

        foreach (string path in missing)
        {
            Directory.CreateDirectory(path);
            created.Add(path);
        }
    }

    /// <summary>Deletes the staging folder without changing permissions on backup files.</summary>
    private static void RemoveStage(string stage, List<string> warnings)
    {
        try
        {
            if (!Directory.Exists(stage))
            {
                return;
            }

            Directory.Delete(stage, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"WARNING: could not delete the staging folder '{stage}': {ex.Message}");
        }
    }

    public static (byte[] Data, string FileExtension) ResolveGlbMaterialImage(
        GlbScene scene,
        PoePetAssetBundle bundle,
        int materialSlot,
        byte[]? fallbackZipBytes,
        string fallbackExtension,
        string label)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(bundle);

        int? mappedIdx = materialSlot < bundle.TextureBaseColorImageIndices.Count
            ? bundle.TextureBaseColorImageIndices[materialSlot]
            : null;
        int imgIdx = mappedIdx ?? -1;

        if ((uint)imgIdx < (uint)scene.Images.Count && scene.Images[imgIdx].Data.Length > 0)
        {
            GlbImage emb = scene.Images[imgIdx];
            string ext = emb.MimeType.ToLowerInvariant() switch
            {
                "image/png" => ".png",
                "image/jpeg" or "image/jpg" => ".jpeg",
                "image/webp" => ".webp",
                _ => fallbackExtension,
            };
            return (emb.Data, ext);
        }

        if (fallbackZipBytes is { Length: > 0 })
        {
            return (fallbackZipBytes, fallbackExtension);
        }

        throw new InvalidDataException($"Missing {label} texture (neither GLB embedded image #{imgIdx} nor zip fallback found).");
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    internal static string ResolveVirtualPath(string rootDir, string virtualPath, bool allowLinks = false)
    {
        if (virtualPath.Any(char.IsControl))
        {
            throw new InvalidDataException("Output paths cannot contain control characters.");
        }

        virtualPath = virtualPath.Replace('\\', '/');
        if (virtualPath.StartsWith('/') || virtualPath.Contains(':'))
        {
            throw new InvalidDataException("Output paths must be relative.");
        }

        string root = Path.GetFullPath(rootDir);
        string full = Path.GetFullPath(Path.Combine(root, virtualPath.Replace('/', Path.DirectorySeparatorChar)));
        // GetRelativePath follows the platform's case rules and handles a drive/filesystem root as --out.
        string rel = Path.GetRelativePath(root, full);
        if (rel == "." || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(rel))
        {
            throw new InvalidDataException($"Output path '{virtualPath}' resolves outside '{rootDir}'.");
        }

        if (!allowLinks)
        {
            string current = root;
            foreach (string part in rel.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                bool isDir = Directory.Exists(current);
                bool isFile = !isDir && File.Exists(current);
                string? linkTarget = isDir ? new DirectoryInfo(current).LinkTarget : new FileInfo(current).LinkTarget;
                if (linkTarget is not null)
                {
                    throw new InvalidDataException($"Output path '{virtualPath}' resolves outside '{rootDir}' through a link.");
                }

                if (!isDir && !isFile)
                {
                    break;
                }
            }
        }

        return full;
    }

    private static void WriteVirtualFile(string rootDir, string virtualPath, byte[] data)
    {
        string full = ResolveVirtualPath(rootDir, virtualPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllBytes(full, data);
    }

    private static void Report(TextWriter writer, string message)
    {
        try
        {
            writer.WriteLine(message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A closed pipe must not change the result of a completed conversion or interrupt rollback.
        }
    }

    private static readonly HashSet<string> BooleanSwitchOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--textures",
        "--bc7",
        "--center",
        "--no-ao",
        "--border-slice",
    };

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                if (BooleanSwitchOptions.Contains(args[i]))
                {
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        string msg = args[i].Equals("--textures", StringComparison.OrdinalIgnoreCase)
                            ? "--textures takes no value; omit the flag to leave textures alone."
                            : $"{args[i]} takes no value.";
                        throw new ArgumentException(msg);
                    }

                    if (!dict.TryAdd(args[i], "true"))
                    {
                        throw new ArgumentException($"Duplicate option '{args[i]}'.");
                    }
                }
                else
                {
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"Missing value for '{args[i]}'.");
                    }

                    if (!dict.TryAdd(args[i], args[i + 1]))
                    {
                        throw new ArgumentException($"Duplicate option '{args[i]}'.");
                    }
                    i++;
                }
            }
            else
            {
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            }
        }

        return dict;
    }

    private static string RequireOption(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"Missing required option '{key}'.");

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'.");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("LocalExile.Client.AssetPipeline — Path of Exile 3.29 Asset & .datc64 Pipeline");
        Console.WriteLine("Commands:");
        Console.WriteLine("  build-maxwell  --zip <maxwell.zip> --audio <stock_market.opus> --client <PoE Client or Dat dir> --out <outDir>");
        Console.WriteLine("  verify-maxwell --dir <outDir>");
        Console.WriteLine("  build-siphon   --empty-icon <empty.png> --charged-icon <charged.png> --client <PoE Client or Dat dir> --out <outDir> [--base-overlay <dir>] [--icon-size 78]");
        Console.WriteLine("  verify-siphon  --dir <outDir>");
        Console.WriteLine("  build-currency --spec <currency-specs.json> --client <PoE Client or Dat dir> --out <outDir> [--base-overlay <dir>] [--icon-size 78]");
        Console.WriteLine("  patch-dat          --client <PoE Client or Dat dir> --out <outDir>");
        Console.WriteLine("  merge-dat-patches  --client <PoE Client or Dat dir> --patches <dir-or-files> --out <outDir> [--schema <schema.min.json>]");
        Console.WriteLine("  convert-glb        --in <model.glb> --out <outDir>");
        Console.WriteLine("  convert-glb-fmt    --in <model.glb> --out <outDir> [--name <id>] [--art-base <path>] [--meta-base <path>] [--span <units>] [--center] [--no-ao] [--textures [--bc7] [--max-texture-size <px>]]");
        Console.WriteLine("  convert-glb-smd    --in <rigged.glb> --out <outDir> [--name <id>] [--art-base <path>] [--meta-base <path>] [--fps 30] [--span <units>] [--center] [--no-ao] [--textures [--bc7] [--max-texture-size <px>]] [--clips <clips.json> | --bind-to <stock.ast> --bind-ast-path <Art/...ast> [--bind-amd-path <Art/...amd>]]");
        Console.WriteLine("  export-glb         --in <file.fmt|file.smd|file.sm> --out <file.glb> [--ast <rig.ast>] [--sm <file.sm>] [--root <folder containing Art>] [--lod <n>] [--ooz <ooz_worker.mjs>]");
        Console.WriteLine("  copy-clip          --ast <rig.ast> --amd <rig.amd> --from <clip> --name <new clip> --contact <fraction> --out <outDir> [--ooz <ooz_worker.mjs>]");
        Console.WriteLine("  roundtrip-check    --corpus <folder with stock .smd/.fmt (+ rig.ast)> [--ooz <ooz_worker.mjs>]");
        Console.WriteLine("  inspect-mesh       --in <file.fmt|file.smd|file.ast> [--header <file.header>] [--ooz <ooz_worker.mjs>]");
        Console.WriteLine(
            "  convert-dds        --in <image> --out <file.dds> [--format bc1|bc3|bc7|rgba8] "
            + "[--width N] [--height N] [--fit cover|contain|stretch] [--preset loading-screen]");
        Console.WriteLine("  ui-sprite          --in <image> --out <file.dds> --texture <virtual/path.dds> --name <spriteName> [--format rgba8|bc3|bc7] [--json-out <file.json>] [--border-slice (3x3 grid; --name is prefix)]");
        Console.WriteLine("  ui-border          --in <grid.png | tl.png,t.png,tr.png,l.png,r.png,bl.png,b.png,br.png> --out <file.dds> --texture <virtual/path.dds> --name <spriteNamePrefix> [--format rgba8|bc3|bc7] [--json-out <file.json>]");
        Console.WriteLine("  build-minimap      --manifest <tiles.json> --out <outDir>   (minimap images of new .tdt tiles -> Minimap/*.mtp + pages)");
        Console.WriteLine("  convert-audio      --in <audio> --out <file.ogg>");
    }
}
