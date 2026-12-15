using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Dat64;

namespace LocalExile.Client.AssetPipeline.Skills;

/// <summary>Shared by standalone active skills, active gems and support gems. Stat keys are stock IDs or $ref:Stats:key.</summary>
public abstract record SkillEffectSpec(string Id)
{
    public int CastTime { get; init; }
    public int Attribute { get; init; } = 3;
    public IReadOnlyList<SkillLevelSpec> Levels { get; init; } = [new(1)];
    public IReadOnlyList<string> ImplicitStats { get; init; } = [];
    public IReadOnlyDictionary<string, int> ConstantStats { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, int> QualityStats { get; init; } = new Dictionary<string, int>();
    public float BaseEffectiveness { get; init; } = 1;
    public float IncrementalEffectiveness { get; init; }
}

public sealed record SkillFloatStat(float Value, int Resolved, int InterpolationBase = 0);

public sealed record SkillLevelSpec(int Level)
{
    public float PlayerLevelReq { get; init; } = 1;
    public int CostMultiplier { get; init; } = 100;
    public int Cooldown { get; init; }
    public int StoredUses { get; init; }
    public int SpellCritChance { get; init; }
    public int DamageEffectiveness { get; init; }
    public int BaseMultiplier { get; init; }
    public IReadOnlyDictionary<string, int> Costs { get; init; } = new Dictionary<string, int>();
    public IReadOnlyDictionary<string, SkillFloatStat> FloatStats { get; init; } = new Dictionary<string, SkillFloatStat>();
    public IReadOnlyDictionary<string, int> AdditionalStats { get; init; } = new Dictionary<string, int>();
    public IReadOnlyList<string> AdditionalFlags { get; init; } = [];
}

public abstract record GemSpec(string Id, string Name) : SkillEffectSpec(Id)
{
    public string? BaseItemId { get; init; }
    public string? CloneFromId { get; init; }
    public object? ItemVisualIdentity { get; init; }
    public int StrengthRequirementPercent { get; init; }
    public int DexterityRequirementPercent { get; init; }
    public int IntelligenceRequirementPercent { get; init; } = 100;
    public int ItemColor { get; init; } = 5;
    public object ItemExperienceType { get; init; } = 0;
    public IReadOnlyList<string> GemTags { get; init; } = [];
    public bool IsVaalVariant { get; init; }
}

public sealed record SkillGemSpec(string Id, string Name, ActiveSkillSpec ActiveSkill) : GemSpec(Id, Name);

public sealed record SupportGemSpec(string Id, string Name) : GemSpec(Id, Name)
{
    public string SupportGemLetter { get; init; } = "";
    public string SupportText { get; init; } = "";
    public IReadOnlyList<string> AllowedActiveSkillTypes { get; init; } = [];
    public IReadOnlyList<string> ExcludedActiveSkillTypes { get; init; } = [];
    public IReadOnlyList<string> AddedActiveSkillTypes { get; init; } = [];
}

/// <summary>ActionType accepts a stock action ID, row number, or explicit lookup.</summary>
public sealed record ActiveSkillSpec(string Id, string DisplayedName, object ActionType) : SkillEffectSpec(Id)
{
    public string Description { get; init; } = "";
    [JsonPropertyName("icon_DDSFile")]
    public string IconDdsFile { get; init; } = "";
    public IReadOnlyList<int> ActiveSkillTargetTypes { get; init; } = [1, 2];
    public IReadOnlyList<string> ActiveSkillTypes { get; init; } = [];
    [JsonPropertyName("weaponRestriction_ItemClassesKeys")]
    public IReadOnlyList<string> WeaponRestrictions { get; init; } = [];
    public int SkillTotemId { get; init; } = 22;
    public bool IsManuallyCasted { get; init; } = true;
    public IReadOnlyList<int> StatContextFlags { get; init; } = [];
    public SkillArtSpec? Art { get; init; }
    public IReadOnlyList<CustomProjectileSpec> Projectiles { get; init; } = [];
    public IReadOnlyList<string> Variants { get; init; } = ["Default"];
}

/// <summary>Optional art links. Arrays accept stock row numbers, composite lookups or $ref strings.</summary>
public sealed record SkillArtSpec
{
    public object? Stat { get; init; }
    public IReadOnlyList<object> AnimatedArt { get; init; } = [];
    public IReadOnlyList<object> BeamArt { get; init; } = [];
    public IReadOnlyList<object> ObjectArt { get; init; } = [];
    public IReadOnlyList<object> EffectPacksArt { get; init; } = [];
    public IReadOnlyList<object> BuffVisuals { get; init; } = [];
    public IReadOnlyList<object> MonsterVarieties { get; init; } = [];
    public IReadOnlyList<object> Mtx { get; init; } = [];
}

public sealed record CustomBuffSpec(string Id, string Name)
{
    public string Description { get; init; } = "";
    public string BuffDDSFile { get; init; } = "";
    public IReadOnlyList<string> EPKFiles { get; init; } = [];
    public bool IsRecovery { get; init; }
    [JsonPropertyName("__col44")]
    public bool HasWireUInt16 { get; init; }
    public IReadOnlyList<string> GrantedStats { get; init; } = [];
    public int MergeMode { get; init; } = 3;
    public int BuffLimit { get; init; }
    public string Id2 { get; init; } = "";
    public bool CancelOnDeath { get; init; } = true;
    public bool Invisible { get; init; }
    public int? ArtVariant { get; init; }
}

public sealed record CustomProjectileSpec(string Id)
{
    public const string StockTemplate = "Metadata/Projectiles/Projectile";
    public string InheritsFrom { get; init; } = StockTemplate;
    public IReadOnlyList<string> AOFiles { get; init; } = [];
    public IReadOnlyList<string> LoopAnimationIds { get; init; } = [];
    public IReadOnlyList<string> ImpactAnimationIds { get; init; } = [];
    public int ProjectileSpeed { get; init; } = 1000;
    public int CollisionRadius { get; init; } = 2;
    public string? ArtId { get; init; }
    public int Variant { get; init; }
    public string? StockVariantName { get; init; }
}

public sealed record SkillStatFilterSpec(string SkillId)
{
    public const string DefaultParent = "Metadata/StatDescriptions/skill_stat_descriptions.txt";
    /// <summary>Optional parent stat descriptions include path. When null, preserves the stock skill's existing parent header (or defaults to <see cref="DefaultParent"/> for new skills).</summary>
    public string? Parent { get; init; }
    public IReadOnlyList<MultiStatDescriptionSpec> Descriptions { get; init; } = [];
    public IReadOnlyList<string> Filters { get; init; } = [];
}
