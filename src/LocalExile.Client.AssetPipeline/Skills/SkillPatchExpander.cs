using System.Globalization;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;

namespace LocalExile.Client.AssetPipeline.Skills;

/// <summary>Lower declarative inputs into ordinary rows before the merger reserves any indices.</summary>
public static class SkillPatchExpander
{
    public static DatPatchDocument Expand(DatPatchDocument doc)
    {
        DatPatchDocument.ValidateStructure(doc);
        if (doc.SkillGems.Count + doc.SupportGems.Count + doc.ActiveSkills.Count +
            doc.CustomBuffs.Count + doc.CustomProjectiles.Count == 0) return doc;

        var tables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, patch) in doc.Tables)
        {
            if (!tables.TryAdd(name.Trim(), patch)) throw new InvalidDataException($"Duplicate table '{name}'.");
        }
        var appends = new Dictionary<string, List<DatAppendEntry>>(StringComparer.OrdinalIgnoreCase);
        void Add(string table, string key, object values, string? clone = null)
        {
            if (!appends.TryGetValue(table, out var rows)) appends.Add(table, rows = []);
            rows.Add(new DatAppendEntry { Key = key, CloneFromId = clone, Fields = Fields(values) });
        }

        foreach (var gem in doc.SkillGems)
        {
            if (gem?.ActiveSkill is null) throw new InvalidDataException("skillGems requires an activeSkill.");
            Gem(gem, gem.ActiveSkill);
        }
        foreach (var support in doc.SupportGems) Gem(support, null);
        foreach (var active in doc.ActiveSkills) Effect(active, active);
        foreach (var projectile in doc.CustomProjectiles) Projectile(projectile, null);
        foreach (var buff in doc.CustomBuffs)
        {
            Require(buff?.Id, "customBuffs.id");
            Require(buff!.Name, "customBuffs.name");
            if (buff.Id2 is null || buff.BuffLimit < 0) throw new InvalidDataException("Buff Id2 must be a string and BuffLimit must be non-negative.");
            Add("BuffVisuals", buff.Id, new
            {
                buff.Id, BuffName = buff.Name, BuffDescription = buff.Description, buff.BuffDDSFile, buff.EPKFiles,
            });
            Add("BuffDefinitions", buff.Id, new
            {
                buff.Id, buff.Name, buff.Description, buff.Id2, buff.IsRecovery, __col44 = buff.HasWireUInt16,
                GrantedStats = Links("Stats", buff.GrantedStats), buff.MergeMode, buff.BuffLimit, buff.CancelOnDeath,
                buff.Invisible, BuffVisualsKey = Ref("BuffVisuals", buff.Id),
            });
            if (buff.ArtVariant is int variant)
                Add("BuffVisualsArtVariations", buff.Id, new { Buff = buff.Id, BuffVisual = new[] { Ref("BuffVisuals", buff.Id) }, __col2 = variant });
        }

        foreach (var (table, rows) in appends)
        {
            var old = tables.GetValueOrDefault(table) ?? new();
            tables[table] = old with { Append = [.. old.Append, .. rows] };
        }
        return doc with { Tables = tables, SkillGems = [], SupportGems = [], ActiveSkills = [], CustomBuffs = [], CustomProjectiles = [] };

        void Gem(GemSpec gem, ActiveSkillSpec? active)
        {
            Require(gem?.Id, "gem.id");
            Require(gem!.Name, "gem.name");
            var support = gem as SupportGemSpec;
            string key = gem.Id;
            string template = gem.CloneFromId ?? "Metadata/Items/Gems/" +
                (support is null ? "SkillGemFireball" : "SupportGemAddedFireDamage");
            Add("BaseItemTypes", key, new
            {
                Id = gem.BaseItemId ?? $"Metadata/Items/Gems/{(support is null ? "SkillGem" : "SupportGem")}{key}",
                gem.Name, ItemVisualIdentity = Link("ItemVisualIdentity", gem.ItemVisualIdentity),
            }, template);
            Add("SkillGems", key, new
            {
                BaseItemTypesKey = Ref("BaseItemTypes", key), GemVariants = new[] { Ref("GemEffects", key) },
                gem.StrengthRequirementPercent, gem.DexterityRequirementPercent, gem.IntelligenceRequirementPercent,
                gem.IsVaalVariant, IsSupport = support is not null, RegisterPrimaryGrantedEffect = true,
                GemColour = gem.Attribute, ItemExperienceType = Link("ItemExperienceTypes", gem.ItemExperienceType),
            });
            Add("GemEffects", key, new
            {
                gem.Id, gem.Name, GrantedEffect = Ref("GrantedEffects", key), SupportName = support?.Name,
                SupportText = support?.SupportText, GemTags = Links("GemTags", gem.GemTags), gem.ItemColor,
            });
            Effect(gem, active);
        }

        void Effect(SkillEffectSpec effect, ActiveSkillSpec? active)
        {
            Require(effect?.Id, "effect.id");
            string key = effect!.Id;
            var support = effect as SupportGemSpec;
            if (active is not null)
            {
                Require(active.Id, "activeSkills.id");
                Require(active.DisplayedName, "activeSkills.displayedName");
                if (active.ActionType is null) throw new InvalidDataException("ActiveSkills.ActionType is required.");
                Add("ActiveSkills", active.Id, new
                {
                    active.Id, active.DisplayedName, active.Description, ActionType = Link("ActionTypes", active.ActionType),
                    Icon_DDSFile = active.IconDdsFile, active.ActiveSkillTargetTypes, ActiveSkillTypes = Links("ActiveSkillType", active.ActiveSkillTypes),
                    WeaponRestriction_ItemClassesKeys = Links("ItemClasses", active.WeaponRestrictions),
                    active.SkillTotemId, active.IsManuallyCasted, active.StatContextFlags, SkillMine = 8,
                    IsGem = effect is GemSpec, GrantedEffect = key,
                });
                if (active.Projectiles is null || active.Variants is null) throw new InvalidDataException("Invalid skill art arrays.");
                if (active.Projectiles.Count > 0 || active.Art is not null)
                {
                    foreach (var p in active.Projectiles) Projectile(p, active.Id);
                    // A slot points at variant zero. Other variants share its ID and never add another arrow.
                    var slots = active.Projectiles.GroupBy(p => p.ArtId ?? active.Id, StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.FirstOrDefault(p => p.Variant == 0) ??
                            throw new InvalidDataException($"Missing default projectile variant for '{group.Key}'."));
                    Add("SkillArtVariations", active.Id, new
                    {
                        active.Id, active.Variants,
                        Stat = Link("Stats", active.Art?.Stat),
                        AnimatedArt = active.Art?.AnimatedArt, BeamArt = active.Art?.BeamArt,
                        EffectPacksArt = active.Art?.EffectPacksArt, ObjectArt = active.Art?.ObjectArt,
                        BuffVisuals = active.Art?.BuffVisuals, MonsterVarieties = active.Art?.MonsterVarieties, Mtx = active.Art?.Mtx,
                        ActiveSkill = new[] { Ref("ActiveSkills", active.Id) },
                        GrantedEffect = new[] { Ref("GrantedEffects", key) },
                        ProjectileArt = slots.Select(p => Ref("ProjectilesArtVariations", p.Id)),
                    });
                }
            }

            Add("GrantedEffects", key, new
            {
                effect.Id, IsSupport = support is not null, effect.CastTime, effect.Attribute,
                ActiveSkill = active is null ? null : Ref("ActiveSkills", active.Id), StatSet1 = Ref("GrantedEffectStatSets", key),
                SupportGemLetter = support?.SupportGemLetter,
                AllowedActiveSkillTypes = Links("ActiveSkillType", support?.AllowedActiveSkillTypes ?? []),
                ExcludedActiveSkillTypes = Links("ActiveSkillType", support?.ExcludedActiveSkillTypes ?? []),
                AddedActiveSkillTypes = Links("ActiveSkillType", support?.AddedActiveSkillTypes ?? []),
            });
            if (effect.ConstantStats is null || effect.QualityStats is null || effect.Levels is not { Count: > 0 })
                throw new InvalidDataException($"'{key}' requires a non-empty level curve and valid stat collections.");
            var constants = effect.ConstantStats.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
            Add("GrantedEffectStatSets", key, new
            {
                effect.Id, ImplicitStats = Links("Stats", effect.ImplicitStats),
                ConstantStats = Links("Stats", constants.Select(x => x.Key)), ConstantStatsValues = constants.Select(x => x.Value),
                effect.BaseEffectiveness, effect.IncrementalEffectiveness,
            });
            var quality = effect.QualityStats.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
            Add("GrantedEffectQualityStats", key, new
            {
                GrantedEffectsKey = Ref("GrantedEffects", key), StatsKeys = Links("Stats", quality.Select(x => x.Key)),
                StatsValuesPermille = quality.Select(x => x.Value),
            });
            int next = 1;
            foreach (var level in effect.Levels)
            {
                if (level is not { Costs: not null, FloatStats: not null, AdditionalStats: not null } || level.Level != next++ ||
                    level.FloatStats.Values.Any(v => v is null))
                    throw new InvalidDataException($"Invalid level curve for '{key}'. Expected consecutive levels from 1 with valid stats and costs.");
                string levelKey = FormattableString.Invariant($"{key}.{level.Level}");
                var costs = level.Costs.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                Add("GrantedEffectsPerLevel", levelKey, new
                {
                    GrantedEffect = Ref("GrantedEffects", key), level.Level, level.PlayerLevelReq, level.CostMultiplier,
                    level.Cooldown, level.StoredUses, CostAmounts = costs.Select(x => x.Value),
                    CostTypes = Links("CostTypes", costs.Select(x => x.Key)),
                });
                var floats = level.FloatStats.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                var extra = level.AdditionalStats.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
                Add("GrantedEffectStatSetsPerLevel", levelKey, new
                {
                    StatSet = Ref("GrantedEffectStatSets", key), GemLevel = level.Level, level.PlayerLevelReq,
                    level.SpellCritChance, level.DamageEffectiveness, level.BaseMultiplier,
                    GrantedEffects = new[] { Ref("GrantedEffects", key) },
                    FloatStats = Links("Stats", floats.Select(x => x.Key)), FloatStatsValues = floats.Select(x => x.Value.Value),
                    BaseResolvedValues = floats.Select(x => x.Value.Resolved), InterpolationBases = floats.Select(x => x.Value.InterpolationBase),
                    AdditionalStats = Links("Stats", extra.Select(x => x.Key)), AdditionalStatsValues = extra.Select(x => x.Value),
                    AdditionalFlags = Links("Stats", level.AdditionalFlags),
                    StatInterpolations = Enumerable.Repeat(3, floats.Length).Concat(Enumerable.Repeat(1, extra.Length)),
                });
            }
        }

        void Projectile(CustomProjectileSpec p, string? skillId)
        {
            Require(p?.Id, "projectile.id");
            Require(p!.InheritsFrom, "projectile.inheritsFrom");
            if (p.Variant is < 0 or >= ushort.MaxValue || p.AOFiles is null || (p.Variant != 0 && p.ArtId is null && skillId is null)) throw new InvalidDataException("Invalid projectile variant or AOFiles.");
            Add("Projectiles", p.Id, new
            {
                p.Id, p.InheritsFrom, p.AOFiles, p.LoopAnimationIds, p.ImpactAnimationIds, p.ProjectileSpeed,
                p.CollisionRadius, CollisionCandidateRadius = p.CollisionRadius, VisualScaleMinPercent = 100, VisualScaleMaxPercent = 100,
            });
            if ((p.ArtId ?? skillId) is { } id)
            {
                Require(id, "projectile.artId");
                Add("ProjectilesArtVariations", p.Id, new { Id = id, p.Variant, Projectiles = new[] { Ref("Projectiles", p.Id) }, __col3 = 3 });
            }
            if (p.StockVariantName is { } name)
            {
                Require(name, "projectile.stockVariantName");
                if (skillId is not null || p.ArtId is null || p.Variant == 0)
                    throw new InvalidDataException("Stock projectile variants require a stock artId and positive variant.");
                var old = tables.GetValueOrDefault("SkillArtVariations") ?? new();
                var edit = new DatModifyEntry { Id = p.ArtId, ProjectileVariantIndex = p.Variant, Fields = Fields(new { Variants = new { appendItems = new[] { name } } }) };
                // Keep raw authored modifies in original order; sort only generated projectile variant appends after them.
                var rawModifies = old.Modify.Where(m => m.ProjectileVariantIndex is null);
                var generatedModifies = old.Modify.Where(m => m.ProjectileVariantIndex is not null).Append(edit)
                    .OrderBy(m => m.Id ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(m => m.ProjectileVariantIndex!.Value);
                tables["SkillArtVariations"] = old with { Modify = [.. rawModifies, .. generatedModifies] };
            }
        }
    }

    private static Dictionary<string, JsonElement> Fields(object values) =>
        JsonSerializer.SerializeToElement(values).EnumerateObject().Where(p => p.Value.ValueKind != JsonValueKind.Null)
            .ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);

    private static void Require(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{field} is required.");
    }

    private static string Ref(string table, string key) => $"$ref:{table}:{key}";

    private static object? Link(string table, object? value)
    {
        if (value is JsonElement { ValueKind: JsonValueKind.String } element) value = element.GetString();
        if (value is not string id) return value;
        Require(id, table);
        if (id.StartsWith('$')) return id;
        if (id.StartsWith("Id=", StringComparison.OrdinalIgnoreCase))
        {
            string explicitId = id[3..];
            Require(explicitId, table);
            return $"$lookup:{table}:Id={explicitId.Replace("\\", "\\\\").Replace("&", "\\&").Replace("=", "\\=")}";
        }
        if (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int row)) return row;
        return $"$lookup:{table}:Id={id.Replace("\\", "\\\\").Replace("&", "\\&").Replace("=", "\\=")}";
    }

    private static object?[] Links(string table, IEnumerable<string>? values) =>
        (values ?? throw new InvalidDataException($"Invalid {table} references.")).Select(id =>
        {
            Require(id, table);
            return Link(table, id);
        }).ToArray();
}
