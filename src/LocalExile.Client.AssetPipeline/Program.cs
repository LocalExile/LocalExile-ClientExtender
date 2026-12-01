using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;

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

            return cmd switch
            {
                "build-maxwell" => RunBuildMaxwell(opts),
                "verify-maxwell" => RunVerifyMaxwell(opts),
                "build-siphon" => RunBuildSiphon(opts),
                "verify-siphon" => RunVerifySiphon(opts),
                "build-currency" => RunBuildCurrency(opts),
                "convert-dds" => RunConvertDds(opts),
                "convert-glb" => RunConvertGlb(opts),
                "convert-glb-fmt" => RunConvertGlbFmt(opts),
                "convert-glb-smd" => RunConvertGlbSmd(opts),
                "inspect-mesh" => RunInspectMesh(opts),
                "convert-audio" => RunConvertAudio(opts),
                "patch-dat" => RunPatchDat(opts),
                "merge-dat-patches" => RunMergeDatPatches(opts),
                _ => UnknownCommand(cmd),
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine($"错误：{ex.Message}");
            return 2;
        }
    }

    private static int RunBuildMaxwell(Dictionary<string, string> opts)
    {
        string zipPath = RequireOption(opts, "--zip");
        string audioPath = RequireOption(opts, "--audio");
        string clientDir = RequireOption(opts, "--client");
        string outDir = RequireOption(opts, "--out");

        if (!File.Exists(zipPath)) throw new FileNotFoundException($"Maxwell zip 未找到: '{zipPath}'。", zipPath);
        if (!File.Exists(audioPath)) throw new FileNotFoundException($"Maxwell 音频 未找到: '{audioPath}'。", audioPath);

        Directory.CreateDirectory(outDir);

        // 1. Read GLB + embedded textures from zip
        byte[] glbBytes;
        byte[]? zipBodyTex = null;
        byte[]? zipWhiskersTex = null;
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            ZipArchiveEntry glbEntry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"无 .glb 条目 找到 在 '{zipPath}'。");
            glbBytes = ReadEntryBytes(glbEntry);

            ZipArchiveEntry? tex0 = archive.GetEntry("textures/gltf_embedded_0.jpeg");
            ZipArchiveEntry? tex1 = archive.GetEntry("textures/gltf_embedded_1.png");
            if (tex0 is not null) zipBodyTex = ReadEntryBytes(tex0);
            if (tex1 is not null) zipWhiskersTex = ReadEntryBytes(tex1);
        }

        GlbScene scene = GlbParser.Parse(glbBytes);
        PoePetAssetBundle bundle = GlbToPoeMeshConverter.Convert(scene, new PoePetMeshOptions());

        foreach (var (virtualPath, data) in bundle.Files)
        {
            WriteVirtualFile(outDir, virtualPath, data);
        }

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

        DdsTextureConverter.WritePair(ResolveVirtualPath(outDir, bundle.TextureAlbedoPaths[0]), bodyDds);
        if (bundle.TextureAlbedoPaths.Count > 1)
        {
            DdsTextureConverter.WritePair(ResolveVirtualPath(outDir, bundle.TextureAlbedoPaths[1]), whiskersDds);
        }

        DdsTextureConverter.WritePair(ResolveVirtualPath(outDir, bundle.FlatNormalTexturePath), normalDds);

        var datSpec = new PetMtxPatchSpec();
        DdsTextureConverter.WritePair(ResolveVirtualPath(outDir, datSpec.IconDdsPath), iconDds);

        // 3. Transcode looping audio (.opus -> 48kHz stereo Vorbis .ogg)
        const string audioVirtualPath = "Audio/Mods/Maxwell/stock_market.ogg";
        OggVorbisInfo oggInfo = AudioTranscoder.TranscodeToOggVorbis(audioPath, ResolveVirtualPath(outDir, audioVirtualPath));

        // 4. Extract baseline stock .datc64 tables (read-only from Client/Bundles2/ or pre-extracted dat dir) and append Maxwell rows
        (byte[] stockMtxTypes, byte[] stockMtxGs, byte[] stockPet) = LoadStockDatTables(clientDir);
        PatchedPetMtxResult datResult = MaxwellDatPatcher.AppendPetMtx(stockMtxTypes, stockMtxGs, stockPet, datSpec);

        WriteVirtualFile(outDir, "Data/MtxTypes.datc64", datResult.MtxTypesBytes);
        WriteVirtualFile(outDir, "Data/MtxTypeGameSpecific.datc64", datResult.MtxTypeGameSpecificBytes);
        WriteVirtualFile(outDir, "Data/Pet.datc64", datResult.PetBytes);

        // 5. Full round-trip verification of the entire output tree
        VerifyMaxwellDirectory(outDir, datSpec);

        Console.WriteLine($"已在“{outDir}”构建并校验 Maxwell 3.29.3d 资产覆盖层：");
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
        Console.WriteLine($"已完整校验“{dir}”中的 Maxwell 3.29.3d 资产。");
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
            throw new InvalidDataException($"已追加 Maxwell 行 缺失 (MtxTypes 行={mtxRow}, Pet 行={petRow})。");
        }

        ulong gsRow = pet.ReadForeignRow(petRow, MaxwellDatPatcher.PetMtxGsKeyOffset)
            ?? throw new InvalidDataException("Pet.MtxTypeGameSpecificKey 为空。");
        MaxwellDatPatcher.VerifyAppendedPetMtx(mtxTypes, mtxGs, pet, spec, mtxRow, checked((int)gsRow), petRow);

        // 2. Verify mesh & animation binaries
        byte[] smd = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.smd"));
        byte[] smdHdr = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.smd.header"));
        PoeSmdWriter.Validate(smd, smdHdr);

        byte[] ast = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.ast"));
        AstValidationInfo astInfo = PoeAstWriter.ValidateV7(ast);
        if (!astInfo.AnimationNames.Contains("idle") || !astInfo.AnimationNames.Contains("run") || !astInfo.AnimationNames.Contains("happy"))
        {
            throw new InvalidDataException("AST 缺失 必需 pet 动画 (idle, run, happy)。");
        }

        // 3. Verify text metadata files (.ot, .ao, .act, .sm, .amd, .mat)
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot"), expectBom: true, mustContain: "extends \"Metadata/Pet/Pet\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao"), expectBom: true, mustContain: "Art/Models/Mods/Maxwell/maxwell.ast");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Metadata/Pet/Mods/Maxwell/MaxwellPet.act"), expectBom: true, mustContain: "Idle = \"idle\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.sm"), expectBom: false, mustContain: "SkinnedMeshData \"Art/Models/Mods/Maxwell/maxwell.smd\"");
        VerifyUtf16TextFile(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/maxwell.amd"), expectBom: false, mustContain: "\"idle\"");

        foreach (string matFile in Directory.GetFiles(ResolveVirtualPath(rootDir, "Art/Models/Mods/Maxwell/textures"), "*.mat"))
        {
            byte[] matBytes = File.ReadAllBytes(matFile);
            if (matBytes.Length >= 2 && matBytes[0] == 0xFF && matBytes[1] == 0xFE)
            {
                throw new InvalidDataException($"意外的 UTF-16LE BOM 在 '{matFile}'。");
            }

            string matText = Encoding.Unicode.GetString(matBytes);
            using JsonDocument doc = JsonDocument.Parse(matText);
            if (doc.RootElement.GetProperty("version").GetInt32() != 4)
            {
                throw new InvalidDataException($"意外的 .mat 版本 在 '{matFile}'。");
            }

            foreach (JsonElement texEl in doc.RootElement.GetProperty("textures").EnumerateArray())
            {
                string fmt = texEl.GetProperty("format").GetString() ?? string.Empty;
                if (fmt is not ("DXT1" or "BC1" or "DXT5" or "BC7" or "Uncompressed"))
                {
                    throw new InvalidDataException($"无效的 PoE 3.29 .mat 纹理 格式 '{fmt}' 在 '{matFile}'。");
                }

                string filename = texEl.GetProperty("filename").GetString() ?? string.Empty;
                string fullTexPath = ResolveVirtualPath(rootDir, filename);
                if (!File.Exists(fullTexPath) || !File.Exists(fullTexPath + ".header"))
                {
                    throw new FileNotFoundException($"材质 '{matFile}' 引用 缺失 纹理 '{filename}' (或 它的 .文件头)。", fullTexPath);
                }
            }
        }

        // 4. Verify all .dds + .dds.header pairs
        foreach (string ddsPath in Directory.GetFiles(rootDir, "*.dds", SearchOption.AllDirectories))
        {
            string hdrPath = ddsPath + ".header";
            if (!File.Exists(hdrPath))
            {
                throw new FileNotFoundException($"缺失 streaming 文件头 '{hdrPath}'。", hdrPath);
            }

            DdsTextureConverter.Validate(File.ReadAllBytes(ddsPath), File.ReadAllBytes(hdrPath));
        }

        // 5. Verify looping audio .ogg
        byte[] ogg = File.ReadAllBytes(ResolveVirtualPath(rootDir, "Audio/Mods/Maxwell/stock_market.ogg"));
        OggVorbisInfo oggInfo = AudioTranscoder.ValidateOggVorbis(ogg);
        if (oggInfo.Channels != 2 || (oggInfo.SampleRate != 48000 && oggInfo.SampleRate != 44100))
        {
            throw new InvalidDataException($"意外的 OGG 格式：{oggInfo.SampleRate}Hz {oggInfo.Channels}ch。");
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

        if (!File.Exists(emptyIconPath)) throw new FileNotFoundException($"空 虹吸 宝珠 图标 未找到: '{emptyIconPath}'。", emptyIconPath);
        if (!File.Exists(chargedIconPath)) throw new FileNotFoundException($"充能 虹吸 宝珠 图标 未找到: '{chargedIconPath}'。", chargedIconPath);

        IReadOnlyList<CurrencyItemPatchSpec> specs = CurrencyDatPatcher.CreateSiphonOrbSpecs(emptyIconPath, chargedIconPath);
        PatchedCurrencyResult result = BuildCurrencyOverlay(specs, clientDir, outDir, baseOverlayDir, iconSize);
        VerifyCurrencyDirectory(outDir, specs);

        Console.WriteLine($"已在“{outDir}”构建并校验虹吸宝珠 3.29.3d 资产覆盖层：");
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
        Console.WriteLine($"已完整校验“{dir}”中的虹吸宝珠 3.29.3d 资产。");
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

        if (!File.Exists(specPath)) throw new FileNotFoundException($"通货 spec JSON 未找到: '{specPath}'。", specPath);

        string json = File.ReadAllText(specPath);
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        IReadOnlyList<CurrencyItemPatchSpec> specs;
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                specs = JsonSerializer.Deserialize<List<CurrencyItemPatchSpec>>(json, jsonOpts)
                    ?? throw new InvalidDataException("通货 spec 数组 deserialized 到 空。");
            }
            else
            {
                CurrencyItemPatchSpec single = JsonSerializer.Deserialize<CurrencyItemPatchSpec>(json, jsonOpts)
                    ?? throw new InvalidDataException("通货 spec 对象 deserialized 到 空。");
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

        Console.WriteLine($"已构建并校验 {result.Entries.Count} 个自定义通货物品，输出到“{outDir}”：");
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
                DdsTextureConverter.WritePair(ResolveVirtualPath(outDir, entry.Spec.IconDdsPath), iconDds);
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
                    $"已追加 通货 行 缺失 用于 '{spec.BaseItemTypeId}' (位 行={bitRow}, IVI 行={iviRow})。");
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
                throw new InvalidDataException($"已追加 CurrencyItems 行 缺失 用于 '{spec.BaseItemTypeId}' (位 行={bitRow})。");
            }

            ushort hash16 = ivi.ReadUInt16(iviRow, CurrencyDatPatcher.IviHash16Offset);
            if (spec.VisualIdentityHash16.HasValue && hash16 != spec.VisualIdentityHash16.Value)
            {
                throw new InvalidDataException(
                    $"ItemVisualIdentity[{iviRow}].HASH16 不匹配 用于 '{spec.VisualIdentityId}': 预期为 0x{spec.VisualIdentityHash16.Value:X4}，实际为 0x{hash16:X4}。");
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
                string hdrFullPath = ddsFullPath + ".header";
                if (!File.Exists(ddsFullPath) || !File.Exists(hdrFullPath))
                {
                    throw new FileNotFoundException($"缺失 通货 图标 DDS 或 .文件头 用于 '{spec.BaseItemTypeId}' 在 '{ddsFullPath}'。", ddsFullPath);
                }

                DdsValidationInfo info = DdsTextureConverter.Validate(File.ReadAllBytes(ddsFullPath), File.ReadAllBytes(hdrFullPath));
                if (info.DxgiFormat != 28u || info.PoeHeaderFormat != 21u)
                {
                    throw new InvalidDataException(
                        $"通货 图标 '{spec.IconDdsPath}' 预期为 RGBA8 (DXGI 28 / PoE 21)，实际为 DXGI {info.DxgiFormat} / PoE {info.PoeHeaderFormat}。");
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
        string fmtStr = opts.GetValueOrDefault("--format", "bc1").ToLowerInvariant();
        PoeDdsFormat fmt = fmtStr switch
        {
            "bc1" or "dxt1" => PoeDdsFormat.Bc1,
            "bc3" or "dxt5" => PoeDdsFormat.Bc3,
            "rgba8" or "rgba" => PoeDdsFormat.Rgba8,
            _ => throw new ArgumentException($"不支持的 DDS 格式 '{fmtStr}' (use bc1|bc3|rgba8)。"),
        };

        DdsOutput dds = DdsTextureConverter.ConvertImageFile(input, fmt);
        DdsTextureConverter.Validate(dds.DdsBytes, dds.HeaderBytes);
        DdsTextureConverter.WritePair(output, dds);
        Console.WriteLine($"已写入 {output} 与 .header（{dds.Width}x{dds.Height}，{dds.MipCount} 个 mip 层，{fmt}）。");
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

        Console.WriteLine($"已转换“{input}” → “{outDir}”中的 {bundle.Files.Count} 个文件（{bundle.VertexCount} 个顶点，{bundle.TriangleCount} 个三角形）。");
        return 0;
    }

    private static int RunConvertGlbFmt(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string outDir = RequireOption(opts, "--out");
        string modelName = opts.GetValueOrDefault("--name", Path.GetFileNameWithoutExtension(input));
        string artBase = opts.GetValueOrDefault("--art-base", $"Art/Models/Mods/{modelName}");
        string metaBase = opts.GetValueOrDefault("--meta-base", $"Metadata/Props/Mods/{modelName}");
        string objectName = opts.GetValueOrDefault("--object-name", modelName);
        float? span = opts.TryGetValue("--span", out string? spanStr)
            ? float.Parse(spanStr, System.Globalization.CultureInfo.InvariantCulture)
            : null;
        bool emitAo = !opts.ContainsKey("--no-ao");
        bool centerBase = opts.ContainsKey("--center") || span.HasValue;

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
        });

        foreach (var (vp, data) in bundle.Files)
        {
            WriteVirtualFile(outDir, vp, data);
        }

        Console.WriteLine(
            $"已转换“{input}” → “{outDir}”中的 {bundle.Files.Count} 个静态网格文件：" +
            $"{bundle.FmtVirtualPath} ({bundle.VertexCount} verts, {bundle.TriangleCount} tris, {bundle.Shapes.Count} shape(s)).");
        return 0;
    }

    private static int RunConvertGlbSmd(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string outDir = RequireOption(opts, "--out");
        string modelName = opts.GetValueOrDefault("--name", Path.GetFileNameWithoutExtension(input));
        string artBase = opts.GetValueOrDefault("--art-base", $"Art/Models/Mods/{modelName}");
        string metaBase = opts.GetValueOrDefault("--meta-base", $"Metadata/Models/Mods/{modelName}");
        string objectName = opts.GetValueOrDefault("--object-name", modelName);
        byte fps = opts.TryGetValue("--fps", out string? fpsStr)
            ? byte.Parse(fpsStr, System.Globalization.CultureInfo.InvariantCulture)
            : (byte)30;
        float? span = opts.TryGetValue("--span", out string? spanStr)
            ? float.Parse(spanStr, System.Globalization.CultureInfo.InvariantCulture)
            : null;
        bool emitAo = !opts.ContainsKey("--no-ao");
        bool centerBase = opts.ContainsKey("--center") || span.HasValue;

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
        });

        foreach (var (vp, data) in bundle.Files)
        {
            WriteVirtualFile(outDir, vp, data);
        }

        Console.WriteLine(
            $"已转换“{input}” → “{outDir}”中的 {bundle.Files.Count} 个蒙皮网格文件：" +
            $"{bundle.SmdVirtualPath} ({bundle.VertexCount} verts, {bundle.TriangleCount} tris, {bundle.BoneCount} bone(s), {bundle.AnimationNames.Count} clip(s)).");
        return 0;
    }

    private static int RunInspectMesh(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        if (!File.Exists(input))
        {
            throw new FileNotFoundException($"网格/骨架 文件 未找到: '{input}'。", input);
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
                    FmtValidationInfo info = !string.IsNullOrWhiteSpace(headerPath) && data.Length > 0 && data[0] == PoeFmtWriter.FmtVersion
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
                    AstSkeleton skel = PoeAstWriter.Read(data);
                    Console.WriteLine(
                        $"AST v{skel.Version}: {skel.Bones.Count} bone(s), {skel.Animations.Count} animation(s), {skel.LightCount} light(s)");
                    for (int i = 0; i < skel.Bones.Count; i++)
                    {
                        AstBone b = skel.Bones[i];
                        Console.WriteLine($"  Bone[{i}] '{b.Name}' parent={b.ParentIndex}");
                    }

                    foreach (AstAnimationClip anim in skel.Animations)
                    {
                        Console.WriteLine(
                            $"  Anim '{anim.Name}': fps={anim.Fps} playback='{(char)anim.Playback}' tracks={anim.Tracks.Count}");
                    }

                    return 0;
                }

            default:
                throw new ArgumentException($"不支持的 网格/骨架 扩展 '{ext}' (预期 .fmt, .smd, 或 .ast)。");
        }
    }

    private static int RunConvertAudio(Dictionary<string, string> opts)
    {
        string input = RequireOption(opts, "--in");
        string output = RequireOption(opts, "--out");
        OggVorbisInfo info = AudioTranscoder.TranscodeToOggVorbis(input, output);
        Console.WriteLine($"已转码“{input}” → “{output}”（{info.SampleRate}Hz，{info.Channels} 声道 Vorbis，{info.FileSizeBytes} 字节）。");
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
        Console.WriteLine($"已将 3 张 .datc64 表补丁写入“{outDir}/Data”（Pet 行 {res.PetRowIndex}）。");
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
            throw new InvalidOperationException($"无 .datpatch.json 文件 找到 在 '{patchesArg}'。");
        }

        List<DatPatchDocument> docs = patchFiles.Select(DatPatchDocument.LoadFromFile).ToList();
        Dat64SchemaRegistry schema = string.IsNullOrWhiteSpace(schemaPath)
            ? Dat64SchemaRegistry.LoadDefault329()
            : Dat64SchemaRegistry.LoadFromFile(schemaPath);

        using var source = new DirectoryDat64Source(clientDir);
        DatPatchMergeResult result = DatPatchMerger.Merge(source, docs, schema, outDir);

        Console.WriteLine($"已将 {docs.Count} 个模组补丁合并到“{outDir}”（摘要={result.RowMap.Digest}）：");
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
                throw new FileNotFoundException($"补丁 文件 或 目录 未找到: '{token}'。", token);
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
            throw new InvalidDataException($"在 '{path}' 中预期 UTF-16LE BOM。");
        }

        if (!expectBom && hasBom)
        {
            throw new InvalidDataException($"意外的 UTF-16LE BOM 在 '{path}'。");
        }

        string text = Encoding.Unicode.GetString(bytes, hasBom ? 2 : 0, bytes.Length - (hasBom ? 2 : 0));
        if (!text.Contains(mustContain, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"文件 '{path}' 不包含 预期 token '{mustContain}'。");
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
        int imgIdx = mappedIdx ?? materialSlot;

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

        throw new InvalidDataException($"缺失 {label} 纹理 (两者都不 GLB embedded 图像 #{imgIdx} nor zip fallback 找到)。");
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static string ResolveVirtualPath(string rootDir, string virtualPath) =>
        Path.Combine(rootDir, virtualPath.Replace('/', Path.DirectorySeparatorChar));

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

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    dict[args[i]] = args[i + 1];
                    i++;
                }
                else
                {
                    dict[args[i]] = "true";
                }
            }
        }

        return dict;
    }

    private static string RequireOption(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out string? val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"缺失 必需 选项 '{key}'。");

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"未知命令“{cmd}”。");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("LocalExile.Client.AssetPipeline — 流放之路 3.29 资产与 .datc64 管线");
        Console.WriteLine("命令：");
        Console.WriteLine("  build-maxwell  --zip <maxwell.zip> --audio <stock_market.opus> --client <PoE Client or Dat dir> --out <outDir>");
        Console.WriteLine("  verify-maxwell --dir <outDir>");
        Console.WriteLine("  build-siphon   --empty-icon <empty.png> --charged-icon <charged.png> --client <PoE Client or Dat dir> --out <outDir> [--base-overlay <dir>] [--icon-size 78]");
        Console.WriteLine("  verify-siphon  --dir <outDir>");
        Console.WriteLine("  build-currency --spec <currency-specs.json> --client <PoE Client or Dat dir> --out <outDir> [--base-overlay <dir>] [--icon-size 78]");
        Console.WriteLine("  patch-dat          --client <PoE Client or Dat dir> --out <outDir>");
        Console.WriteLine("  merge-dat-patches  --client <PoE Client or Dat dir> --patches <dir-or-files> --out <outDir> [--schema <schema.min.json>]");
        Console.WriteLine("  convert-glb        --in <model.glb> --out <outDir>");
        Console.WriteLine("  convert-glb-fmt    --in <model.glb> --out <outDir> [--name <id>] [--art-base <path>] [--meta-base <path>] [--span <units>] [--center] [--no-ao]");
        Console.WriteLine("  convert-glb-smd    --in <rigged.glb> --out <outDir> [--name <id>] [--art-base <path>] [--meta-base <path>] [--fps 30] [--span <units>] [--center] [--no-ao]");
        Console.WriteLine("  inspect-mesh       --in <file.fmt|file.smd|file.ast> [--header <file.header>]");
        Console.WriteLine("  convert-dds        --in <image> --out <file.dds> [--format bc1|bc3|rgba8]");
        Console.WriteLine("  convert-audio      --in <audio> --out <file.ogg>");
    }
}
