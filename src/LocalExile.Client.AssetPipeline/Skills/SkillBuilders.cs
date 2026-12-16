namespace LocalExile.Client.AssetPipeline.Skills;

public sealed class SkillLevelCurveBuilder
{
    private readonly List<SkillLevelSpec> levels = [];

    public SkillLevelCurveBuilder Add(SkillLevelSpec level)
    {
        if (level.Level != levels.Count + 1) throw new ArgumentException("Expected consecutive levels starting at 1.");
        levels.Add(level);
        return this;
    }

    public SkillLevelCurveBuilder Through(int lastLevel, Func<int, SkillLevelSpec> create)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lastLevel, levels.Count);
        while (levels.Count < lastLevel) Add(create(levels.Count + 1));
        return this;
    }

    public IReadOnlyList<SkillLevelSpec> Build() => levels.ToArray();
}

public sealed class ActiveSkillBuilder(string id, string name, object actionType)
{
    private ActiveSkillSpec skill = new(id, name, actionType);
    public ActiveSkillBuilder WithDescription(string text) { skill = skill with { Description = text }; return this; }
    public ActiveSkillBuilder WithIcon(string path) { skill = skill with { IconDdsFile = path }; return this; }
    public ActiveSkillBuilder WithTypes(params string[] types) { skill = skill with { ActiveSkillTypes = types }; return this; }
    public ActiveSkillBuilder WithCastTime(int milliseconds) { skill = skill with { CastTime = milliseconds }; return this; }
    public ActiveSkillBuilder WithArt(SkillArtSpec art, params string[] variants)
    {
        skill = skill with { Art = art, Variants = variants.Length == 0 ? skill.Variants : variants };
        return this;
    }
    public ActiveSkillBuilder WithProjectile(CustomProjectileSpec projectile)
    {
        skill = skill with { Projectiles = [.. skill.Projectiles, projectile] };
        return this;
    }
    public ActiveSkillBuilder WithLevels(IReadOnlyList<SkillLevelSpec> levels) { skill = skill with { Levels = levels }; return this; }
    public ActiveSkillSpec Build() => skill;
}

public sealed class SkillGemBuilder(string id, string name)
{
    private ActiveSkillSpec? active;
    private IReadOnlyList<SkillLevelSpec>? levels;
    private readonly Dictionary<string, int> quality = new();
    private readonly Dictionary<string, int> constants = new();
    private string[] tags = [];
    private object? visual;
    private (int Strength, int Dexterity, int Intelligence) requirements = (0, 0, 100);
    public SkillGemBuilder WithRequirements(int strength, int dexterity, int intelligence)
    {
        requirements = (strength, dexterity, intelligence);
        return this;
    }
    public SkillGemBuilder WithActiveSkill(ActiveSkillSpec value) { active = value; return this; }
    public SkillGemBuilder WithLevels(IReadOnlyList<SkillLevelSpec> value) { levels = value; return this; }
    public SkillGemBuilder WithVisual(object value) { visual = value; return this; }
    public SkillGemBuilder WithTags(params string[] value) { tags = value; return this; }
    public SkillGemBuilder WithConstantStat(string stat, int value) { constants.Add(stat, value); return this; }
    public SkillGemBuilder WithQualityStat(string stat, int permille) { quality.Add(stat, permille); return this; }
    public SkillGemSpec Build() => new(id, name, active ?? throw new InvalidOperationException("An active skill is required."))
    {
        Levels = levels ?? active.Levels, CastTime = active.CastTime, GemTags = tags, ItemVisualIdentity = visual,
        StrengthRequirementPercent = requirements.Strength, DexterityRequirementPercent = requirements.Dexterity,
        IntelligenceRequirementPercent = requirements.Intelligence,
        QualityStats = new Dictionary<string, int>(quality), ConstantStats = new Dictionary<string, int>(constants),
    };
}

public sealed class SupportGemBuilder(string id, string name)
{
    private SupportGemSpec gem = new(id, name);
    public SupportGemBuilder WithLetter(string letter) { gem = gem with { SupportGemLetter = letter }; return this; }
    public SupportGemBuilder WithText(string text) { gem = gem with { SupportText = text }; return this; }
    public SupportGemBuilder WithTypes(params string[] types) { gem = gem with { AllowedActiveSkillTypes = types }; return this; }
    public SupportGemBuilder WithTags(params string[] tags) { gem = gem with { GemTags = tags }; return this; }
    public SupportGemBuilder WithLevels(IReadOnlyList<SkillLevelSpec> levels) { gem = gem with { Levels = levels }; return this; }
    public SupportGemSpec Build() => gem;
}

public sealed class CustomBuffBuilder(string id, string name)
{
    private CustomBuffSpec buff = new(id, name);
    public CustomBuffBuilder WithVisual(string icon, params string[] packs) { buff = buff with { BuffDDSFile = icon, EPKFiles = packs }; return this; }
    public CustomBuffBuilder WithStats(params string[] stats) { buff = buff with { GrantedStats = stats }; return this; }
    public CustomBuffBuilder WithStacking(int mode, int limit) { buff = buff with { MergeMode = mode, BuffLimit = limit }; return this; }
    public CustomBuffBuilder WithWireFlags(bool recovery, bool hasUInt16) { buff = buff with { IsRecovery = recovery, HasWireUInt16 = hasUInt16 }; return this; }
    public CustomBuffSpec Build() => buff;
}

public sealed class CustomProjectileBuilder(string id)
{
    private CustomProjectileSpec projectile = new(id);
    public CustomProjectileBuilder WithArt(params string[] paths) { projectile = projectile with { AOFiles = paths }; return this; }
    public CustomProjectileBuilder WithSpeed(int speed) { projectile = projectile with { ProjectileSpeed = speed }; return this; }
    public CustomProjectileBuilder WithVariant(string artId, int variant, string? stockVariantName = null)
    {
        projectile = projectile with { ArtId = artId, Variant = variant, StockVariantName = stockVariantName };
        return this;
    }
    public CustomProjectileSpec Build() => projectile;
}
