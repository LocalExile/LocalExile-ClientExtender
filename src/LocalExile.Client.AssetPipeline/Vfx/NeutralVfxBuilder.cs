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
/// Engine-neutral VFX description exported from Unreal Niagara or another authoring tool and
/// compiled into validated Path of Exile 3.29 <c>.pet</c>, <c>.mat</c>, <c>.fxgraph</c>, and <c>.trl</c> assets.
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
    VfxValidationResult? TrailValidation);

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
        if (emitters.Count == 0 && trails.Count == 0)
        {
            throw new ArgumentException("NeutralVfxSpec must declare at least one emitter or trail.", nameof(spec));
        }

        string root = ClientTextEncoding.NormalizeVirtualPath(spec.NamespaceRoot).TrimEnd('/');
        string baseName = spec.Name.Trim().ToLowerInvariant();
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        string? graphPath = null;
        FxGraphValidationResult? graphValidation = null;
        string? defaultMatPath = null;

        if (spec.Graph is not null)
        {
            graphPath = $"{root}/{baseName}.fxgraph";
            FxGraphDocument graphDoc = BuildGraphDocument(spec.Graph);
            byte[] graphBytes = FxGraphParser.Write(graphDoc);
            graphValidation = FxGraphParser.Validate(
                graphBytes,
                new FxGraphValidationOptions(KnownNodeTypes: knownNodeTypes, RequireStrictEncoding: true));
            if (!graphValidation.IsValid)
            {
                throw new InvalidDataException(
                    $"Generated .fxgraph '{graphPath}' failed validation: " +
                    $"{string.Join("; ", graphValidation.Errors)}");
            }

            files[graphPath] = graphBytes;

            if (emitters.Count == 1 && emitters[0] is not null)
            {
                defaultMatPath = $"{root}/{baseName}_r.mat";
                string matText = BuildMaterialText(graphPath, emitters[0].Flipbook);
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
                if (pt is null || !double.IsFinite(pt.Time) || !double.IsFinite(pt.Value))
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
                string matText = BuildMaterialText(graphPath, em.Flipbook);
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
            trailValidation);
    }

    /// <summary>
    /// Writes all generated assets from <paramref name="result"/> into <paramref name="outputRootDirectory"/>.
    /// </summary>
    public static void WriteToDirectory(NeutralVfxBuildResult result, string outputRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputRootDirectory);
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRootDirectory))
            + Path.DirectorySeparatorChar;
        StringComparison pathComp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var (virtualPath, bytes) in result.Files)
        {
            if (string.IsNullOrWhiteSpace(virtualPath) || virtualPath.Contains(':') || virtualPath.Any(char.IsControl))
            {
                throw new InvalidDataException($"Unsafe output virtual path '{virtualPath}'.");
            }

            string normalized = ClientTextEncoding.NormalizeVirtualPath(virtualPath);
            string[] segments = normalized.Split('/');
            if (segments.Any(s => s.Length == 0 || s is "." or ".."))
            {
                throw new InvalidDataException($"Unsafe output virtual path '{virtualPath}'.");
            }

            string fullPath = Path.GetFullPath(Path.Combine(outputRootDirectory, Path.Combine(segments)));
            if (!fullPath.StartsWith(rootFull, pathComp))
            {
                throw new InvalidDataException(
                    $"Output path '{virtualPath}' escapes destination directory '{outputRootDirectory}'.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllBytes(fullPath, bytes);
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

        if (value.Contains('"') || value.Contains('\r') || value.Contains('\n') || value.Any(char.IsControl))
        {
            throw new ArgumentException($"{fieldName} '{value}' cannot contain quotes or control/newline characters.");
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

    private static FxGraphDocument BuildGraphDocument(NeutralGraphSpec graph)
    {
        var nodes = new List<FxGraphNode>
        {
            new("InputAlbedoColor", 0, "PreLighting", [800.0, 20.0]),
        };
        var links = new List<FxGraphLink>();

        if (graph.TintRgb is not null)
        {
            if (graph.TintRgb.Count != 3 || graph.TintRgb.Any(v => !double.IsFinite(v)))
            {
                throw new ArgumentException("NeutralGraphSpec.TintRgb must contain exactly 3 finite RGB components.");
            }
        }

        if (!string.IsNullOrWhiteSpace(graph.CustomNodeType))
        {
            nodes.Add(new FxGraphNode(graph.CustomNodeType, 0, null, [1050.0, 20.0]));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint("InputAlbedoColor", 0, "PreLighting", "output", "xyz"),
                new FxGraphEndpoint(graph.CustomNodeType, 0, null, "in_color")));
            links.Add(new FxGraphLink(
                new FxGraphEndpoint(graph.CustomNodeType, 0, null, "out_color"),
                new FxGraphEndpoint("AlbedoColor", 0, "PreLighting", "input", "xyz")));
        }
        else if (graph.TintRgb is { Count: 3 })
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
        if (graph.CustomParameters is { Count: > 0 })
        {
            customParams = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (key, value) in graph.CustomParameters)
            {
                customParams[key] = JsonSerializer.SerializeToElement(value);
            }
        }

        IReadOnlyList<string> shaderGroup;
        if (graph.ShaderGroup is { Count: > 0 })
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
            shaderGroup = ["Material"];
        }

        return new FxGraphDocument(
            Version: 3,
            ShaderGroup: shaderGroup,
            Nodes: nodes,
            Links: links,
            CustomParameters: customParams);
    }

    private static string BuildMaterialText(string? graphPath, NeutralFlipbookSpec? flipbook)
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

        return sb.ToString();
    }
}
