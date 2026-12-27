using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.AssetPipeline.Vfx;

/// <summary>Keyframe in a neutral emitter rate curve.</summary>
public sealed record NeutralCurvePoint(
    [property: JsonPropertyName("time")] double Time,
    [property: JsonPropertyName("value")] double Value,
    [property: JsonPropertyName("mode")] string Mode = "Linear");

/// <summary>
/// Optional flipbook motion-vector settings exported from an external DCC/engine (e.g. Unreal Niagara).
/// </summary>
public sealed record NeutralFlipbookSpec(
    [property: JsonPropertyName("texturePath")] string TexturePath,
    [property: JsonPropertyName("rows")] int Rows = 4,
    [property: JsonPropertyName("columns")] int Columns = 4,
    [property: JsonPropertyName("motionVectors")] bool MotionVectors = false,
    [property: JsonPropertyName("motionVectorTexturePath")] string? MotionVectorTexturePath = null);

/// <summary>Optional force settings exported from a neutral particle description.</summary>
public sealed record NeutralForcesSpec(
    [property: JsonPropertyName("gravity")] double Gravity = 0.0,
    [property: JsonPropertyName("drag")] double Drag = 0.0,
    [property: JsonPropertyName("curlNoiseStrength")] double CurlNoiseStrength = 0.0);

/// <summary>Neutral description of one GPU particle emitter.</summary>
public sealed record NeutralEmitterSpec
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "main";

    [JsonPropertyName("emitterDurationMin")]
    public double EmitterDurationMin { get; init; } = 0.5;

    [JsonPropertyName("emitterDurationMax")]
    public double EmitterDurationMax { get; init; } = 1.0;

    [JsonPropertyName("particleDurationMin")]
    public double ParticleDurationMin { get; init; } = 0.5;

    [JsonPropertyName("particleDurationMax")]
    public double ParticleDurationMax { get; init; } = 1.5;

    [JsonPropertyName("continuous")]
    public bool Continuous { get; init; } = true;

    [JsonPropertyName("burstCount")]
    public double BurstCount { get; init; } = 0.0;

    [JsonPropertyName("rateVariance")]
    public double RateVariance { get; init; } = 0.0;

    [JsonPropertyName("rateCurve")]
    public IReadOnlyList<NeutralCurvePoint> RateCurve { get; init; } =
    [
        new(0.0, 20.0),
        new(1.0, 20.0),
    ];

    [JsonPropertyName("faceLock")]
    public string FaceLock { get; init; } = "Camera_Fixed";

    [JsonPropertyName("boundingSize")]
    public double BoundingSize { get; init; } = 500.0;

    [JsonPropertyName("particleMesh")]
    public string? ParticleMesh { get; init; }

    [JsonPropertyName("updateMaterial")]
    public string? UpdateMaterial { get; init; }

    [JsonPropertyName("renderMaterial")]
    public string? RenderMaterial { get; init; }

    [JsonPropertyName("forces")]
    public NeutralForcesSpec? Forces { get; init; }

    [JsonPropertyName("flipbook")]
    public NeutralFlipbookSpec? Flipbook { get; init; }
}

/// <summary>Neutral description of one ribbon/trail effect converted to a PoE <c>.trl</c> file.</summary>
public sealed record NeutralTrailSpec
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = "trail";

    [JsonPropertyName("material")]
    public string? Material { get; init; }

    [JsonPropertyName("width")]
    public double Width { get; init; } = 12.0;

    [JsonPropertyName("lifetime")]
    public double Lifetime { get; init; } = 0.4;

    [JsonPropertyName("segments")]
    public int Segments { get; init; } = 16;
}

/// <summary>Neutral description of a shader graph converted to a PoE <c>.fxgraph</c> file.</summary>
public sealed record NeutralGraphSpec
{
    [JsonPropertyName("shaderGroup")]
    public IReadOnlyList<string> ShaderGroup { get; init; } = ["Material"];

    [JsonPropertyName("tintRgb")]
    public IReadOnlyList<double>? TintRgb { get; init; }

    [JsonPropertyName("customNodeType")]
    public string? CustomNodeType { get; init; }

    [JsonPropertyName("customParameters")]
    public IReadOnlyDictionary<string, double[]>? CustomParameters { get; init; }
}

/// <summary>
/// Optional volumetric fluid/smoke simulation settings compatible with PoE <c>volumetricfx.ffx</c> parameters.
/// </summary>
public sealed record NeutralVolumetricSpec
{
    [JsonPropertyName("mass")]
    public double Mass { get; init; } = 1.0;

    [JsonPropertyName("temperature")]
    public double Temperature { get; init; } = 1.0;

    [JsonPropertyName("velocity")]
    public IReadOnlyList<double> Velocity { get; init; } = [0.0, 1.0, 0.0];

    [JsonPropertyName("viscosity")]
    public double Viscosity { get; init; } = 0.1;

    [JsonPropertyName("densityTexturePath")]
    public string? DensityTexturePath { get; init; }
}

/// <summary>
/// Optional destruction/cloth Vertex Animation Texture (VAT) settings compiled into a mod-prefixed
/// custom shader node <c>.ffx</c> fragment plus <c>.fxgraph</c>/<c>.mat</c> wiring.
/// </summary>
public sealed record NeutralVatSpec
{
    [JsonPropertyName("modId")]
    public required string ModId { get; init; }

    [JsonPropertyName("positionTexturePath")]
    public required string PositionTexturePath { get; init; }

    [JsonPropertyName("normalTexturePath")]
    public string? NormalTexturePath { get; init; }

    [JsonPropertyName("frameCount")]
    public int FrameCount { get; init; } = 60;

    [JsonPropertyName("fps")]
    public double Fps { get; init; } = 30.0;

    [JsonPropertyName("boundsMin")]
    public IReadOnlyList<double> BoundsMin { get; init; } = [-100.0, -100.0, -100.0];

    [JsonPropertyName("boundsMax")]
    public IReadOnlyList<double> BoundsMax { get; init; } = [100.0, 100.0, 100.0];
}

/// <summary>
/// Engine-neutral VFX description exported from Unreal Niagara or another authoring tool and
/// compiled into validated Path of Exile 3.29 <c>.pet</c>, <c>.mat</c>, <c>.fxgraph</c>, <c>.trl</c>,
/// and optional <c>.ffx</c> assets.
/// </summary>
public sealed record NeutralVfxSpec
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("namespaceRoot")]
    public required string NamespaceRoot { get; init; }

    [JsonPropertyName("petVersion")]
    public int PetVersion { get; init; } = 5;

    [JsonPropertyName("emitters")]
    public IReadOnlyList<NeutralEmitterSpec> Emitters { get; init; } = [];

    [JsonPropertyName("trails")]
    public IReadOnlyList<NeutralTrailSpec> Trails { get; init; } = [];

    [JsonPropertyName("graph")]
    public NeutralGraphSpec? Graph { get; init; }

    [JsonPropertyName("volumetric")]
    public NeutralVolumetricSpec? Volumetric { get; init; }

    [JsonPropertyName("vat")]
    public NeutralVatSpec? Vat { get; init; }

    public static NeutralVfxSpec Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<NeutralVfxSpec>(json, JsonOptions)
               ?? throw new InvalidDataException("Failed to deserialize NeutralVfxSpec JSON.");
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>Generated and validated PoE 3.29 VFX asset bundle produced by <see cref="NeutralVfxBuilder"/>.</summary>
public sealed record NeutralVfxBuildResult(
    IReadOnlyDictionary<string, byte[]> Files,
    string PetVirtualPath,
    string? GraphVirtualPath,
    string? TrailVirtualPath,
    VfxValidationResult PetValidation,
    FxGraphValidationResult? GraphValidation,
    VfxValidationResult? TrailValidation)
{
    /// <summary>
    /// Virtual path of the generated custom <c>.ffx</c> shader node fragment (when VAT is configured).
    /// </summary>
    public string? ShaderNodeVirtualPath { get; init; }

    /// <summary>Mod-prefixed <c>FRAGMENT</c> identifier generated for VAT sampling, if any.</summary>
    public string? VatFragmentName { get; init; }
}

/// <summary>
/// Converts a <see cref="NeutralVfxSpec"/> into validated PoE 3.29 <c>.pet</c> (v4 or v5 <c>gpu_emitters</c>),
/// <c>.mat</c> (UTF-16LE no-BOM CRLF), <c>.fxgraph</c> (UTF-16LE BOM CRLF), and optional <c>.trl</c> files.
/// </summary>
public static class NeutralVfxBuilder
{
    public const string DefaultStockUpdateMaterial =
        "Metadata/Effects/Environment/hideout/BeaconOfSalvation/mat/HangingqwBrazier/flame_01b_U.mat";

    public static NeutralVfxBuildResult Build(
        NeutralVfxSpec spec,
        IReadOnlySet<string>? knownNodeTypes = null)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ValidateSafeName(spec.Name, "NeutralVfxSpec.Name");
        ValidateSafeNamespaceRoot(spec.NamespaceRoot, "NeutralVfxSpec.NamespaceRoot");

        if (spec.PetVersion is not (4 or 5))
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "NeutralVfxSpec.PetVersion must be 4 or 5.");
        }

        IReadOnlyList<NeutralEmitterSpec> emitters = spec.Emitters ?? [];
        IReadOnlyList<NeutralTrailSpec> trails = spec.Trails ?? [];

        if (emitters.Count == 0 && trails.Count == 0
            && spec.Volumetric is null && spec.Vat is null)
        {
            throw new ArgumentException(
                "NeutralVfxSpec must declare at least one emitter, trail, volumetric, or VAT section.",
                nameof(spec));
        }

        if (emitters.Any(e => e is null))
        {
            throw new ArgumentException("NeutralVfxSpec.Emitters cannot contain null entries.", nameof(spec));
        }

        if (trails.Any(t => t is null))
        {
            throw new ArgumentException("NeutralVfxSpec.Trails cannot contain null entries.", nameof(spec));
        }

        if (spec.Volumetric is not null)
        {
            ValidateVolumetricSpec(spec.Volumetric);
        }

        string root = ClientTextEncoding.NormalizeVirtualPath(spec.NamespaceRoot).TrimEnd('/');
        string baseName = spec.Name.Trim().ToLowerInvariant();
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        string? shaderNodePath = null;
        string? vatFragmentName = null;
        if (spec.Vat is not null)
        {
            ValidateVatSpec(spec.Vat);
            vatFragmentName = BuildVatFragmentName(spec.Vat.ModId, baseName);
            shaderNodePath = $"{root}/{baseName}_vat.ffx";
            string ffxText = BuildVatFragmentText(vatFragmentName, spec.Vat);
            IReadOnlyList<ShaderNodeBlock> parsedBlocks =
                ShaderNodeMerger.ParseBlocks(ffxText, shaderNodePath, strictBlocksOnly: true);
            if (parsedBlocks.Count != 1
                || parsedBlocks[0].Kind != ShaderNodeBlockKind.Fragment
                || !ShaderNodeMerger.HasModIdPrefix(parsedBlocks[0].Name, spec.Vat.ModId))
            {
                throw new InvalidDataException(
                    $"Generated VAT shader node '{shaderNodePath}' failed ShaderNodeMerger validation.");
            }

            files[shaderNodePath] = ClientTextEncoding.EncodeUtf16LeBomCrlf(ffxText);
        }

        string? graphPath = null;
        FxGraphValidationResult? graphValidation = null;
        string? defaultMatPath = null;

        if (spec.Graph is not null || spec.Volumetric is not null || spec.Vat is not null)
        {
            graphPath = $"{root}/{baseName}.fxgraph";
            FxGraphDocument graphDoc = BuildGraphDocument(
                spec.Graph,
                spec.Volumetric,
                spec.Vat,
                vatFragmentName);
            byte[] graphBytes = FxGraphParser.Write(graphDoc);
            IReadOnlySet<string>? effectiveKnownNodes = knownNodeTypes;
            if (knownNodeTypes is not null && vatFragmentName is not null)
            {
                effectiveKnownNodes = new HashSet<string>(knownNodeTypes, StringComparer.OrdinalIgnoreCase)
                {
                    vatFragmentName,
                };
            }

            graphValidation = FxGraphParser.Validate(
                graphBytes,
                new FxGraphValidationOptions(KnownNodeTypes: effectiveKnownNodes, RequireStrictEncoding: true));
            if (!graphValidation.IsValid)
            {
                throw new InvalidDataException(
                    $"Generated .fxgraph '{graphPath}' failed validation: " +
                    $"{string.Join("; ", graphValidation.Errors)}");
            }

            files[graphPath] = graphBytes;

            if (emitters.Count <= 1)
            {
                defaultMatPath = $"{root}/{baseName}_r.mat";
                string matText = BuildMaterialText(
                    graphPath,
                    emitters.Count == 1 ? emitters[0]?.Flipbook : null,
                    spec.Volumetric,
                    spec.Vat);
                files[defaultMatPath] = ClientTextEncoding.EncodeUtf16LeNoBomCrlf(matText);
            }
        }

        var seenEmitterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gpuEmitters = new List<GpuEmitterDefinition>(emitters.Count);
        foreach (NeutralEmitterSpec em in emitters)
        {
            if (em is null)
            {
                throw new ArgumentException("NeutralVfxSpec.Emitters cannot contain null entries.", nameof(spec));
            }

            ValidateSafeName(em.Name, "NeutralEmitterSpec.Name");
            string emitterName = em.Name.Trim().ToLowerInvariant();
            if (!seenEmitterNames.Add(emitterName))
            {
                throw new ArgumentException($"Duplicate emitter name '{em.Name}' in NeutralVfxSpec.", nameof(spec));
            }

            if (!double.IsFinite(em.EmitterDurationMin) || !double.IsFinite(em.EmitterDurationMax)
                || em.EmitterDurationMin < 0 || em.EmitterDurationMax < em.EmitterDurationMin)
            {
                throw new ArgumentException($"Emitter '{em.Name}' has invalid emitter duration range.");
            }

            if (!double.IsFinite(em.ParticleDurationMin) || !double.IsFinite(em.ParticleDurationMax)
                || em.ParticleDurationMin < 0 || em.ParticleDurationMax < em.ParticleDurationMin)
            {
                throw new ArgumentException($"Emitter '{em.Name}' has invalid particle duration range.");
            }

            if (!double.IsFinite(em.BurstCount) || em.BurstCount < 0
                || !double.IsFinite(em.RateVariance) || em.RateVariance < 0
                || !double.IsFinite(em.BoundingSize) || em.BoundingSize < 0)
            {
                throw new ArgumentException($"Emitter '{em.Name}' has invalid or non-finite numeric parameter.");
            }

            IReadOnlyList<NeutralCurvePoint> rateCurvePoints = em.RateCurve ?? [];
            foreach (NeutralCurvePoint pt in rateCurvePoints)
            {
                if (pt is null)
                {
                    throw new ArgumentException($"Emitter '{em.Name}' cannot contain null rateCurve points.");
                }

                if (!double.IsFinite(pt.Time) || !double.IsFinite(pt.Value))
                {
                    throw new ArgumentException($"Emitter '{em.Name}' has invalid or non-finite rateCurve point.");
                }
            }

            if (em.Flipbook is not null)
            {
                ValidateFlipbook(em.Flipbook);
            }

            string updateMat = string.IsNullOrWhiteSpace(em.UpdateMaterial)
                ? DefaultStockUpdateMaterial
                : em.UpdateMaterial;
            string renderMat = !string.IsNullOrWhiteSpace(em.RenderMaterial)
                ? em.RenderMaterial
                : defaultMatPath ?? $"{root}/{baseName}_{emitterName}_r.mat";

            if (string.IsNullOrWhiteSpace(em.RenderMaterial) && !files.ContainsKey(renderMat))
            {
                string matText = BuildMaterialText(graphPath, em.Flipbook, spec.Volumetric, spec.Vat);
                files[renderMat] = ClientTextEncoding.EncodeUtf16LeNoBomCrlf(matText);
            }

            GpuCurve? rateCurve = rateCurvePoints.Count > 0
                ? new GpuCurve(
                    em.RateVariance,
                    rateCurvePoints.Select(pt => new GpuCurvePoint(pt.Time, pt.Value, pt.Mode)).ToList())
                : null;

            Dictionary<string, JsonElement>? extraFields = null;
            if (em.Forces is not null || em.Flipbook is not null)
            {
                extraFields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (em.Forces is { } f)
                {
                    extraFields["neutral_forces"] = JsonSerializer.SerializeToElement(f);
                }

                if (em.Flipbook is { } fb)
                {
                    extraFields["neutral_flipbook"] = JsonSerializer.SerializeToElement(fb);
                }
            }

            gpuEmitters.Add(new GpuEmitterDefinition(
                updateMat,
                [new GpuRenderPass(renderMat, em.FaceLock)])
            {
                EmitterDurationMin = em.EmitterDurationMin,
                EmitterDurationMax = em.EmitterDurationMax,
                ParticleDurationMin = em.ParticleDurationMin,
                ParticleDurationMax = em.ParticleDurationMax,
                CountType = em.Continuous ? "PPS" : "Burst",
                IsContinuous = em.Continuous,
                EmitBurst = em.BurstCount,
                BoundingSize = em.BoundingSize,
                ParticleMesh = em.ParticleMesh ?? string.Empty,
                Interval = new GpuEmitterInterval(
                    MinActive: Math.Max(0.01, em.EmitterDurationMin),
                    MaxActive: Math.Max(0.01, em.EmitterDurationMax)),
                ParticlesPerSecond = rateCurve,
                ExtraFields = extraFields,
            });
        }

        string petPath = $"{root}/{baseName}.pet";
        string gpuJson = VfxAssetParser.SerializeGpuEmitters(new GpuEmittersDocument(gpuEmitters));
        byte[] petBytes = VfxAssetParser.WritePet(new PetDocument(spec.PetVersion, []) { GpuJson = gpuJson });
        VfxValidationResult petValidation = VfxAssetParser.ValidatePet(petBytes, requireStrictEncoding: true);
        if (!petValidation.IsValid)
        {
            throw new InvalidDataException(
                $"Generated .pet '{petPath}' failed validation: {string.Join("; ", petValidation.Errors)}");
        }

        files[petPath] = petBytes;

        string? trailPath = null;
        VfxValidationResult? trailValidation = null;
        if (trails.Count > 0)
        {
            var trailBlocks = new List<TrlTrailBlock>(trails.Count);
            foreach (NeutralTrailSpec t in trails)
            {
                if (t is null)
                {
                    throw new ArgumentException("NeutralVfxSpec.Trails cannot contain null entries.", nameof(spec));
                }

                ValidateSafeName(t.Name, "NeutralTrailSpec.Name");
                if (!double.IsFinite(t.Width) || t.Width < 0 || !double.IsFinite(t.Lifetime) || t.Lifetime < 0)
                {
                    throw new ArgumentException($"Trail '{t.Name}' has invalid width or lifetime.");
                }

                if (t.Segments <= 0)
                {
                    throw new ArgumentException($"Trail '{t.Name}' must have positive segments (got {t.Segments}).");
                }

                string trailMat;
                if (string.IsNullOrWhiteSpace(t.Material))
                {
                    defaultMatPath ??= $"{root}/{baseName}_r.mat";
                    if (!files.ContainsKey(defaultMatPath))
                    {
                        string matText = BuildMaterialText(graphPath, flipbook: null);
                        files[defaultMatPath] = ClientTextEncoding.EncodeUtf16LeNoBomCrlf(matText);
                    }

                    trailMat = defaultMatPath;
                }
                else
                {
                    trailMat = t.Material;
                }

                trailBlocks.Add(new TrlTrailBlock(
                    trailMat,
                    [
                        new("width", t.Width.ToString(CultureInfo.InvariantCulture)),
                        new("lifetime", t.Lifetime.ToString(CultureInfo.InvariantCulture)),
                        new("segments", t.Segments.ToString(CultureInfo.InvariantCulture)),
                    ]));
            }

            trailPath = $"{root}/{baseName}.trl";
            byte[] trlBytes = VfxAssetParser.WriteTrl(new TrlDocument(4, trailBlocks));
            trailValidation = VfxAssetParser.ValidateTrl(trlBytes, requireStrictEncoding: true);
            if (!trailValidation.IsValid)
            {
                throw new InvalidDataException(
                    $"Generated .trl '{trailPath}' failed validation: {string.Join("; ", trailValidation.Errors)}");
            }

            files[trailPath] = trlBytes;
        }

        return new NeutralVfxBuildResult(
            files,
            petPath,
            graphPath,
            trailPath,
            petValidation,
            graphValidation,
            trailValidation)
        {
            ShaderNodeVirtualPath = shaderNodePath,
            VatFragmentName = vatFragmentName,
        };
    }

    /// <summary>
    /// Writes all generated assets from <paramref name="result"/> into <paramref name="outputRootDirectory"/>.
    /// </summary>
    public static void WriteToDirectory(NeutralVfxBuildResult result, string outputRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputRootDirectory);
        string rootFull = Path.GetFullPath(outputRootDirectory);
        ThrowIfReparsePoint(rootFull, outputRootDirectory);

        var plannedWrites = new List<(string FullPath, byte[] Bytes)>(result.Files.Count);
        foreach (var (virtualPath, bytes) in result.Files)
        {
            if (string.IsNullOrWhiteSpace(virtualPath)
                || virtualPath.StartsWith('/')
                || virtualPath.StartsWith('\\')
                || virtualPath.Contains(':')
                || virtualPath.Any(char.IsControl))
            {
                throw new InvalidDataException($"Unsafe output virtual path '{virtualPath}'.");
            }

            if (bytes is null)
            {
                throw new InvalidDataException($"Output entry '{virtualPath}' has null content.");
            }

            string normalized = virtualPath.Replace('\\', '/');
            string[] segments = normalized.Split('/');
            if (segments.Any(s => s.Length == 0 || s is "." or ".."))
            {
                throw new InvalidDataException($"Unsafe output virtual path '{virtualPath}'.");
            }

            string fullPath = Path.GetFullPath(Path.Combine(rootFull, Path.Combine(segments)));
            string rel = Path.GetRelativePath(rootFull, fullPath);
            if (rel == "."
                || rel == ".."
                || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || Path.IsPathRooted(rel))
            {
                throw new InvalidDataException(
                    $"Output path '{virtualPath}' escapes destination directory '{outputRootDirectory}'.");
            }

            string current = rootFull;
            foreach (string part in rel.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                ThrowIfReparsePoint(current, virtualPath);
                if (!Directory.Exists(current) && !File.Exists(current))
                {
                    break;
                }
            }

            plannedWrites.Add((fullPath, bytes));
        }

        foreach (var (fullPath, bytes) in plannedWrites)
        {
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(fullPath, bytes);
        }
    }

    private static void ThrowIfReparsePoint(string path, string context)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
        {
            throw new InvalidDataException(
                $"Output path '{context}' traverses or targets a symbolic link or reparse point.");
        }

        if ((Directory.Exists(path) || File.Exists(path))
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidDataException(
                $"Output path '{context}' traverses or targets a symbolic link or reparse point.");
        }
    }

    private static void ValidateSafeName(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldName} must be non-empty.");
        }

        string trimmed = value.Trim();
        if (trimmed is "." or ".."
            || trimmed.Contains('/') || trimmed.Contains('\\') || trimmed.Contains(':') || trimmed.Contains('"')
            || trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Any(char.IsControl))
        {
            throw new ArgumentException($"{fieldName} '{value}' contains invalid path or control characters.");
        }
    }

    private static void ValidateSafeNamespaceRoot(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldName} must be non-empty.");
        }

        if (value.Contains(':') || value.Contains('"') || value.Any(char.IsControl))
        {
            throw new ArgumentException($"{fieldName} '{value}' contains invalid characters.");
        }

        string normalized = ClientTextEncoding.NormalizeVirtualPath(value).TrimEnd('/');
        if (normalized.Length == 0)
        {
            throw new ArgumentException($"{fieldName} must be non-empty.");
        }

        string[] segments = normalized.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".."))
        {
            throw new ArgumentException($"{fieldName} '{value}' contains invalid path segments.");
        }
    }

    private static void ValidateMaterialLiteral(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"{fieldName} must be non-empty.");
        }

        if (value.Contains('"')
            || value.Contains('\\')
            || value.Contains('\r')
            || value.Contains('\n')
            || value.Contains('\u0085')
            || value.Contains('\u2028')
            || value.Contains('\u2029')
            || value.Any(char.IsControl))
        {
            throw new ArgumentException(
                $"{fieldName} '{value}' cannot contain quotes, backslashes, or control/newline characters.");
        }
    }

    private static void ValidateFlipbook(NeutralFlipbookSpec flipbook)
    {
        ValidateMaterialLiteral(flipbook.TexturePath, "Flipbook.TexturePath");
        if (flipbook.Rows <= 0 || flipbook.Columns <= 0)
        {
            throw new ArgumentException(
                $"Flipbook rows ({flipbook.Rows}) and columns ({flipbook.Columns}) must be positive.");
        }

        if (flipbook.MotionVectors && !string.IsNullOrWhiteSpace(flipbook.MotionVectorTexturePath))
        {
            ValidateMaterialLiteral(flipbook.MotionVectorTexturePath, "Flipbook.MotionVectorTexturePath");
        }
    }

    private static void ValidateVolumetricSpec(NeutralVolumetricSpec vol)
    {
        if (!double.IsFinite(vol.Mass) || vol.Mass < 0)
        {
            throw new ArgumentException("NeutralVolumetricSpec.Mass must be a finite non-negative number.");
        }

        if (!double.IsFinite(vol.Temperature) || vol.Temperature < 0)
        {
            throw new ArgumentException("NeutralVolumetricSpec.Temperature must be a finite non-negative number.");
        }

        if (!double.IsFinite(vol.Viscosity) || vol.Viscosity < 0)
        {
            throw new ArgumentException("NeutralVolumetricSpec.Viscosity must be a finite non-negative number.");
        }

        if (vol.Velocity is null || vol.Velocity.Count != 3 || vol.Velocity.Any(v => !double.IsFinite(v)))
        {
            throw new ArgumentException("NeutralVolumetricSpec.Velocity must contain exactly 3 finite numbers.");
        }

        if (!string.IsNullOrWhiteSpace(vol.DensityTexturePath))
        {
            ValidateMaterialLiteral(vol.DensityTexturePath, "Volumetric.DensityTexturePath");
        }
    }

    private static void ValidateVatSpec(NeutralVatSpec vat)
    {
        if (string.IsNullOrWhiteSpace(vat.ModId))
        {
            throw new ArgumentException("NeutralVatSpec.ModId must be non-empty.");
        }

        string prefix = ShaderNodeMerger.NormalizeModIdPrefix(vat.ModId);
        if (!char.IsAsciiLetter(prefix[0]) && prefix[0] != '_')
        {
            throw new ArgumentException(
                $"NeutralVatSpec.ModId '{vat.ModId}' must normalize to an identifier starting with a letter or '_'.");
        }

        if (string.IsNullOrWhiteSpace(vat.PositionTexturePath))
        {
            throw new ArgumentException("NeutralVatSpec.PositionTexturePath must be non-empty.");
        }

        ValidateMaterialLiteral(vat.PositionTexturePath, "Vat.PositionTexturePath");
        if (!string.IsNullOrWhiteSpace(vat.NormalTexturePath))
        {
            ValidateMaterialLiteral(vat.NormalTexturePath, "Vat.NormalTexturePath");
        }

        if (vat.FrameCount <= 0)
        {
            throw new ArgumentException("NeutralVatSpec.FrameCount must be greater than zero.");
        }

        float fpsFloat = (float)vat.Fps;
        if (!double.IsFinite(vat.Fps) || !float.IsFinite(fpsFloat) || fpsFloat <= 0f)
        {
            throw new ArgumentException("NeutralVatSpec.Fps must be a finite positive float32 value.");
        }

        if (vat.BoundsMin is null || vat.BoundsMin.Count != 3
            || vat.BoundsMin.Any(v => !double.IsFinite(v) || !float.IsFinite((float)v)))
        {
            throw new ArgumentException("NeutralVatSpec.BoundsMin must contain exactly 3 finite float32 numbers.");
        }

        if (vat.BoundsMax is null || vat.BoundsMax.Count != 3
            || vat.BoundsMax.Any(v => !double.IsFinite(v) || !float.IsFinite((float)v)))
        {
            throw new ArgumentException("NeutralVatSpec.BoundsMax must contain exactly 3 finite float32 numbers.");
        }

        for (int i = 0; i < 3; i++)
        {
            if (vat.BoundsMax[i] < vat.BoundsMin[i])
            {
                throw new ArgumentException(
                    $"NeutralVatSpec.BoundsMax[{i}] ({vat.BoundsMax[i]}) cannot be less than BoundsMin[{i}] " +
                    $"({vat.BoundsMin[i]}).");
            }
        }
    }

    private static string BuildVatFragmentName(string modId, string baseName)
    {
        string prefix = ShaderNodeMerger.NormalizeModIdPrefix(modId);
        var clean = new StringBuilder(baseName.Length);
        foreach (char c in baseName)
        {
            clean.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }

        string suffix = clean.ToString().Trim('_');
        if (suffix.Length == 0)
        {
            suffix = "Mesh";
        }

        return $"{prefix}_{suffix}_VatSample";
    }

    private static string BuildVatFragmentText(string fragmentName, NeutralVatSpec vat)
    {
        string fps = FormatHlslFloat(vat.Fps);
        string frames = vat.FrameCount.ToString(CultureInfo.InvariantCulture);
        string minX = FormatHlslFloat(vat.BoundsMin[0]);
        string minY = FormatHlslFloat(vat.BoundsMin[1]);
        string minZ = FormatHlslFloat(vat.BoundsMin[2]);
        string maxX = FormatHlslFloat(vat.BoundsMax[0]);
        string maxY = FormatHlslFloat(vat.BoundsMax[1]);
        string maxZ = FormatHlslFloat(vat.BoundsMax[2]);

        var sb = new StringBuilder();
        sb.Append("FRAGMENT ").Append(fragmentName).Append('\n');
        sb.Append("    cost: cheap\n");
        sb.Append("    in float3 in_position\n");
        sb.Append("    in float2 in_uv\n");
        sb.Append("    in float in_time\n");
        sb.Append("    out float3 out_position\n");
        sb.Append("    out float3 out_normal\n");
        sb.Append("{{\n");
        sb.Append("    // VAT position texture: ").Append(vat.PositionTexturePath).Append('\n');
        if (!string.IsNullOrWhiteSpace(vat.NormalTexturePath))
        {
            sb.Append("    // VAT normal texture: ").Append(vat.NormalTexturePath).Append('\n');
        }

        sb.Append("    float vat_frame = fmod(max(in_time, 0.0f) * ").Append(fps)
            .Append(", ").Append(frames).Append(".0f);\n");
        sb.Append("    float vat_v = (vat_frame + 0.5f) / ").Append(frames).Append(".0f;\n");
        sb.Append("    float2 vat_uv = float2(in_uv.x, vat_v);\n");
        sb.Append("    float3 vat_min = float3(").Append(minX).Append(", ")
            .Append(minY).Append(", ").Append(minZ).Append(");\n");
        sb.Append("    float3 vat_max = float3(").Append(maxX).Append(", ")
            .Append(maxY).Append(", ").Append(maxZ).Append(");\n");
        sb.Append("    out_position = lerp(vat_min, vat_max, saturate(in_position + float3(vat_uv, 0.0f)));\n");
        sb.Append("    out_normal = float3(0.0f, 0.0f, 1.0f);\n");
        sb.Append("}}\n");
        return sb.ToString();
    }

    private static string FormatHlslFloat(double value)
    {
        float f = (float)value;
        if (f == 0f)
        {
            f = 0f;
        }

        string text = f.ToString("G9", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e'))
        {
            text += ".0";
        }

        return text + "f";
    }

    private static FxGraphDocument BuildGraphDocument(
        NeutralGraphSpec? graph,
        NeutralVolumetricSpec? volumetric,
        NeutralVatSpec? vat,
        string? vatFragmentName)
    {
        var nodes = new List<FxGraphNode>
        {
            new("InputAlbedoColor", 0, "PreLighting", [800.0, 20.0]),
        };
        var links = new List<FxGraphLink>();

        if (graph?.TintRgb is not null)
        {
            if (graph.TintRgb.Count != 3 || graph.TintRgb.Any(v => !double.IsFinite(v)))
            {
                throw new ArgumentException("NeutralGraphSpec.TintRgb must contain exactly 3 finite RGB components.");
            }
        }

        if (!string.IsNullOrWhiteSpace(graph?.CustomNodeType))
        {
            nodes.Add(new FxGraphNode(graph.CustomNodeType, 0, null, [1050.0, 20.0]));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                new FxGraphEndpoint(graph.CustomNodeType, 0, null, "in_color")));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint(graph.CustomNodeType, 0, null, "out_color"),
                new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")));
        }
        else if (graph?.TintRgb is { Count: 3 })
        {
            JsonElement tintValue = JsonSerializer.SerializeToElement(graph.TintRgb);
            JsonElement tintLayout = JsonSerializer.SerializeToElement(new { mode = "ColorPicker" });
            nodes.Add(new FxGraphNode(
                "ConstantFloat3",
                0,
                null,
                [1020.0, -80.0],
                [new FxGraphParameter(tintValue, tintLayout)]));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint("ConstantFloat3", 0, null, "output"),
                new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")));
        }
        else
        {
            links.Add(new FxGraphLink(
                new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")));
        }

        nodes.Add(new FxGraphNode("AlbedoColor", 0, "PreLighting", [1300.0, 20.0]));
        links.Add(new FxGraphLink(
            new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "w"),
            new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "w")));

        Dictionary<string, JsonElement>? customParams = null;
        if (graph?.CustomParameters is { Count: > 0 })
        {
            customParams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in graph.CustomParameters)
            {
                customParams[key] = JsonSerializer.SerializeToElement(value);
            }
        }

        if (volumetric is not null)
        {
            customParams ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            customParams["volumetric_mass"] = JsonSerializer.SerializeToElement(new[] { volumetric.Mass });
            customParams["volumetric_temperature"] =
                JsonSerializer.SerializeToElement(new[] { volumetric.Temperature });
            customParams["volumetric_velocity"] = JsonSerializer.SerializeToElement(volumetric.Velocity);
            customParams["volumetric_viscosity"] =
                JsonSerializer.SerializeToElement(new[] { volumetric.Viscosity });

            if (!string.IsNullOrWhiteSpace(volumetric.DensityTexturePath))
            {
                nodes.Add(new FxGraphNode(
                    "Texture2D",
                    0,
                    null,
                    [800.0, 180.0],
                    [new FxGraphParameter(JsonSerializer.SerializeToElement(volumetric.DensityTexturePath))]));
            }
        }

        if (vat is not null && vatFragmentName is not null)
        {
            var vatParams = new List<FxGraphParameter>
            {
                new(JsonSerializer.SerializeToElement(vat.PositionTexturePath)),
            };
            if (!string.IsNullOrWhiteSpace(vat.NormalTexturePath))
            {
                vatParams.Add(new FxGraphParameter(JsonSerializer.SerializeToElement(vat.NormalTexturePath)));
            }

            nodes.Add(new FxGraphNode("InputPosition", 0, "Vertex", [800.0, 320.0]));
            nodes.Add(new FxGraphNode("InputUv", 0, "Vertex", [800.0, 420.0]));
            nodes.Add(new FxGraphNode(vatFragmentName, 0, null, [1050.0, 340.0], vatParams));
            nodes.Add(new FxGraphNode("Position", 0, "Vertex", [1300.0, 320.0]));

            links.Add(new FxGraphLink(
                new FxGraphEndpoint("InputPosition", 0, "Vertex", "output"),
                new FxGraphEndpoint(vatFragmentName, 0, null, "in_position")));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint("InputUv", 0, "Vertex", "output"),
                new FxGraphEndpoint(vatFragmentName, 0, null, "in_uv")));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint(vatFragmentName, 0, null, "out_position"),
                new FxGraphEndpoint("Position", 0, "Vertex", "input")));

            if (!string.IsNullOrWhiteSpace(vat.NormalTexturePath))
            {
                nodes.Add(new FxGraphNode("Normal", 0, "Vertex", [1300.0, 420.0]));
                links.Add(new FxGraphLink(
                    new FxGraphEndpoint(vatFragmentName, 0, null, "out_normal"),
                    new FxGraphEndpoint("Normal", 0, "Vertex", "input")));
            }

            customParams ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            customParams["vat_frame_count"] = JsonSerializer.SerializeToElement(new[] { (double)vat.FrameCount });
            customParams["vat_fps"] = JsonSerializer.SerializeToElement(new[] { vat.Fps });
            customParams["vat_bounds_min"] = JsonSerializer.SerializeToElement(vat.BoundsMin);
            customParams["vat_bounds_max"] = JsonSerializer.SerializeToElement(vat.BoundsMax);
        }

        IReadOnlyList<string> shaderGroup;
        if (graph is { ShaderGroup.Count: > 0 })
        {
            foreach (string entry in graph.ShaderGroup)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    throw new ArgumentException(
                        "NeutralGraphSpec.ShaderGroup cannot contain null or blank entries.");
                }
            }

            shaderGroup = graph.ShaderGroup;
        }
        else
        {
            shaderGroup = volumetric is not null ? ["Volumetric"] : ["Material"];
        }
        return new FxGraphDocument(
            Version: 3,
            ShaderGroup: shaderGroup,
            Nodes: nodes,
            Links: links,
            CustomParameters: customParams);
    }

    private static string BuildMaterialText(
        string? graphPath,
        NeutralFlipbookSpec? flipbook,
        NeutralVolumetricSpec? volumetric = null,
        NeutralVatSpec? vat = null)
    {
        var sb = new StringBuilder();
        sb.Append("version 1\n");
        if (!string.IsNullOrWhiteSpace(graphPath))
        {
            ValidateMaterialLiteral(graphPath, "Material graphPath");
            sb.Append("graph \"").Append(graphPath).Append("\"\n");
        }

        if (flipbook is not null)
        {
            ValidateFlipbook(flipbook);
            sb.Append("texture \"").Append(flipbook.TexturePath).Append("\"\n");
            if (flipbook.MotionVectors && !string.IsNullOrWhiteSpace(flipbook.MotionVectorTexturePath))
            {
                sb.Append("motion_vectors \"").Append(flipbook.MotionVectorTexturePath).Append("\"\n");
            }
        }

        if (volumetric is not null)
        {
            if (!string.IsNullOrWhiteSpace(volumetric.DensityTexturePath))
            {
                sb.Append("volumetric_density \"").Append(volumetric.DensityTexturePath).Append("\"\n");
            }

            sb.Append("volumetric_mass ")
                .Append(volumetric.Mass.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("volumetric_temperature ")
                .Append(volumetric.Temperature.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("volumetric_velocity ")
                .Append(volumetric.Velocity[0].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(volumetric.Velocity[1].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(volumetric.Velocity[2].ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("volumetric_viscosity ")
                .Append(volumetric.Viscosity.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        if (vat is not null)
        {
            sb.Append("vat_position \"").Append(vat.PositionTexturePath).Append("\"\n");
            if (!string.IsNullOrWhiteSpace(vat.NormalTexturePath))
            {
                sb.Append("vat_normal \"").Append(vat.NormalTexturePath).Append("\"\n");
            }

            sb.Append("vat_frame_count ")
                .Append(vat.FrameCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("vat_fps ")
                .Append(vat.Fps.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("vat_bounds_min ")
                .Append(vat.BoundsMin[0].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(vat.BoundsMin[1].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(vat.BoundsMin[2].ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("vat_bounds_max ")
                .Append(vat.BoundsMax[0].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(vat.BoundsMax[1].ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(vat.BoundsMax[2].ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return sb.ToString();
    }
}
