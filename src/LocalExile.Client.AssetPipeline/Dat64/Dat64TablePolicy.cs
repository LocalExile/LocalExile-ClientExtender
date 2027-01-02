using System.Collections.Frozen;

namespace LocalExile.Client.AssetPipeline.Dat64;

public enum Dat64RowIndexWidth { U16, U32 }
public enum Dat64Hash32Policy { None, Murmur2Utf8Seed0, Murmur2Utf8SeedC58F1A7B, ForeignMtxTypeHash32, UniqueSeed0 }
public enum Dat64Hash16Policy { None, FoldMurmur2SeedC58F1A7BUnique, FoldMurmur2SeedC58F1A7BNonUnique, FoldFromHash32, ActionHash16FoldUnique }

/// <summary>3.29.3d policies independent of the supplied DAT layout. Unknown tables retain the wire cap.</summary>
public sealed record Dat64TablePolicy
{
    public Dat64RowIndexWidth RowIndexWidth { get; private init; }

    /// <summary>Total row limit below the index width, set when another consumer stores the row index in fewer bits.</summary>
    public int? RowCap { get; private init; }

    /// <summary>Why <see cref="RowCap"/> applies; shown in merge errors.</summary>
    public string? RowCapReason { get; private init; }

    public int MaxTotalRows => RowCap ?? (RowIndexWidth == Dat64RowIndexWidth.U32 ? int.MaxValue : ushort.MaxValue);
    public Dat64Hash32Policy Hash32 { get; private init; }
    public bool IsUniqueHash32 { get; private init; }
    public Dat64Hash16Policy Hash16 { get; private init; }
    public bool IsUniqueHash16 => Hash16 is not (Dat64Hash16Policy.None or Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BNonUnique);
    public string? Hash32SourceColumn { get; private init; }
    public string? Hash16SourceColumn { get; private init; }
    public IReadOnlyList<(string Column, string Source, Dat64Hash32Policy Policy)> AdditionalHashes { get; private init; } = [];
    public IReadOnlyList<string> CompositeUniqueColumns { get; private init; } = [];
    public IReadOnlyDictionary<string, int> ArrayMaxLengths { get; private init; } = FrozenDictionary<string, int>.Empty;

    public string? EnumColumn { get; private init; }
    public string? EnumBounds => EnumColumn switch
    {
        "SkillTotemsKey" => "1..21 excluding 14",
        "SkillMinesKey" => "1..7",
        _ => null,
    };

    public bool AllowsEnum(int value) => EnumColumn switch
    {
        "SkillTotemsKey" => value is >= 1 and <= 21 and not 14,
        "SkillMinesKey" => value is >= 1 and <= 7,
        _ => true,
    };

    internal static readonly (string Left, string Right)[] ParallelArrays =
    [
        ("StatsKeys", "StatsValuesPermille"), ("ConstantStats", "ConstantStatsValues"), ("CostAmounts", "CostTypes"), ("Stats", "StatValues"),
        ("FloatStats", "BaseResolvedValues"), ("FloatStats", "FloatStatsValues"), ("FloatStats", "InterpolationBases"),
        ("AdditionalStats", "AdditionalStatsValues"),
        ("SpawnWeight_Tags", "SpawnWeight_Values"), ("SpawnWeight_TagsKeys", "SpawnWeight_Values"),
        ("GenerationWeight_TagsKeys", "GenerationWeight_Values"),
        ("Effect1_StatsKeys", "Effect1_Values"), ("Effect2_StatsKeys", "Effect2_Values"),
        ("Effect3_StatsKeys", "Effect3_Values"), ("Effect4_StatsKeys", "Effect4_Values"),
    ];

    private static readonly Dat64TablePolicy Default = new();
    private static readonly FrozenDictionary<string, Dat64TablePolicy> Policies = BuildPolicies();

    public static Dat64TablePolicy ForTable(string tableName) => Policies.GetValueOrDefault(tableName.Trim(), Default);

    private static FrozenDictionary<string, Dat64TablePolicy> BuildPolicies()
    {
        var policies = new Dictionary<string, Dat64TablePolicy>(StringComparer.OrdinalIgnoreCase);
        void Register(Dat64TablePolicy policy, params string[] tables)
        {
            foreach (string table in tables)
            {
                policies.Add(table, policy);
            }
        }

        // 0x1424a7890 and 0x1424a7460 consume wide indices, including stock rows above 65535.
        Register(new() { RowIndexWidth = Dat64RowIndexWidth.U32, CompositeUniqueColumns = ["GrantedEffect", "Level"] }, "GrantedEffectsPerLevel");
        Register(new() { RowIndexWidth = Dat64RowIndexWidth.U32, CompositeUniqueColumns = ["StatSet", "GemLevel"] }, "GrantedEffectStatSetsPerLevel");
        Register(new() { CompositeUniqueColumns = ["Id", "Variant"] }, "ProjectilesArtVariations",
            "MiscAnimatedArtVariations", "MiscEffectPacksArtVariations", "MiscBeamsArtVariations",
            "MiscObjectsArtVariations", "MonsterVarietiesArtVariations");
        Register(new() { CompositeUniqueColumns = ["Buff", "__col2"] }, "BuffVisualsArtVariations");
        Register(new() { CompositeUniqueColumns = ["ItemExperienceType", "ItemCurrentLevel"] }, "ItemExperiencePerLevel");
        Register(new() { EnumColumn = "SkillTotemsKey", CompositeUniqueColumns = ["SkillTotemsKey", "TotemSkinId"] }, "SkillTotemVariations");
        Register(new() { EnumColumn = "SkillMinesKey", CompositeUniqueColumns = ["SkillMinesKey", "__col1"] }, "SkillMineVariations");
        Register(new() { ArrayMaxLengths = new Dictionary<string, int> { ["ProjectileArt"] = 4 } }, "SkillArtVariations");
        Register(new()
        {
            RowCap = AscendancyAppendRules.MaxTotalRows,
            RowCapReason = "the server's 0x39 ascendancy reply carries the row index as one byte",
        }, AscendancyAppendRules.TableName);

        const Dat64Hash32Policy content = Dat64Hash32Policy.Murmur2Utf8SeedC58F1A7B;
        const Dat64Hash16Policy fold = Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BUnique;
        const Dat64Hash32Policy seedZero = Dat64Hash32Policy.Murmur2Utf8Seed0;
        Register(new() { Hash32 = seedZero, IsUniqueHash32 = true }, "BaseItemTypes", "MtxTypes");
        Register(new() { Hash32 = seedZero, IsUniqueHash32 = true, Hash32SourceColumn = "Original" }, "HellscapeAOReplacements");
        Register(new() { Hash32 = seedZero, Hash32SourceColumn = "ChestMarkerMetadata" }, "IncursionChestRewards");
        Register(new()
        {
            AdditionalHashes = [("EffectHASH32", "EffectVirtualPath", seedZero), ("ObjectHASH32", "Id", content)],
        }, "MiscObjects");
        Register(new() { Hash32 = Dat64Hash32Policy.ForeignMtxTypeHash32, IsUniqueHash32 = true }, "MtxTypeGameSpecific");
        Register(new() { Hash32 = content }, "GrantedEffects");
        Register(new() { Hash32 = content, IsUniqueHash32 = true }, "ClientStrings", "ClientStrings2", "MiscAnimated",
            "Tags", "Stats", "QuestFlags", "MicrotransactionOnKillEffects", "MicrotransactionOnOpenChestEffects", "MicrotransactionCounters");
        Register(new() { Hash32 = content, IsUniqueHash32 = true, Hash16 = fold }, "Mods");
        Register(new() { Hash32 = Dat64Hash32Policy.UniqueSeed0, IsUniqueHash32 = true }, "Words");
        Register(new() { Hash32 = Dat64Hash32Policy.UniqueSeed0, IsUniqueHash32 = true, Hash16 = Dat64Hash16Policy.FoldFromHash32 }, "Pet");
        Register(new() { Hash16 = fold }, "WorldAreas", "MonsterVarieties", "NPCs", "ItemVisualIdentity",
            "ItemVisualEffect", "Music", "AtlasNode", "PassiveSkillMasteryEffects", "PassiveSkillOverrides",
            "Achievements", "AlternateQualityTypes", "HarvestCraftOptions", "IncursionRooms", "LabyrinthCraftOptions",
            "MercenaryBuilds", "MercenaryFlavourText", "MercenarySupports", "MemoryLineType",
            "SentinelPassives", "UltimatumEncounters", "UltimatumItemisedRewards", "UltimatumModifiers");
        // SanctumPersistentEffects hashes display Name with repeated values intentionally sharing HASH16 (129/129).
        Register(new() { Hash16 = Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BNonUnique, Hash16SourceColumn = "Name" }, "SanctumPersistentEffects");
        Register(new() { Hash16 = Dat64Hash16Policy.ActionHash16FoldUnique }, "ActionTypes", "GameObjectTasks", "SpecialMapPins");
        return policies.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }
}

public static class Dat64TableClassification
{
    // Note: MiscObjects and MiscAnimated are server-creatable world-object carriers and MUST affect GameplayDigest.
    private static readonly FrozenSet<string> CosmeticTables = new[]
    {
        "ClientStrings", "ClientStrings2", "SoundEffects", "Music", "MinimapIcons", "BuffVisualSetEntries",
        "MiscEffectPacks", "NPCTalk", "FlavourText", "Tips", AscendancyArtAppendRules.TableName,
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LocalizedDisplayColumns = new[]
    {
        "Name", "Description", "Directions", "Text", "FlavourText",
        "DisplayedName", "ShortName", "XBoxDirections", "XBoxText", "XBoxText2",
        "PlaystationText", "DescriptionHardmode", "Description1", "Description2",
        "NameHardmode", "Text2", "DisplayString", "BuffName", "BuffDescription",
        "DialogueOption", "DialogueOption2", "RestrictedAreaText", "SupportText",
        "SupportName", "Inflection", "ReturnMessage", "FormatText",
        "WebsiteDescription", "Name1", "Name2", "GodName1", "GodName2",
        "GodName3", "GodName4",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> CosmeticColumns = LocalizedDisplayColumns
        .Concat(["Icon_DDSFile", "AOFile", "DDSFile", "AnimatedObject", "NodeIcon", "LoadingScreens"])
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static bool IsCosmeticColumn(string columnName) =>
        CosmeticColumns.Contains(columnName);

    public static bool IsLocalizedDisplayColumn(string columnName) =>
        LocalizedDisplayColumns.Contains(columnName);

    public static bool IsCosmeticOnlyTable(string tableName) =>
        CosmeticTables.Contains(tableName) || tableName.StartsWith("BuffVisualOrb", StringComparison.OrdinalIgnoreCase) ||
        tableName.EndsWith("ArtVariations", StringComparison.OrdinalIgnoreCase) ||
        (tableName.StartsWith("Skill", StringComparison.OrdinalIgnoreCase) && tableName.EndsWith("Variations", StringComparison.OrdinalIgnoreCase));

    // DAT overlays here are synchronized language siblings. Unknown assets and object templates affect gameplay.
    public static bool IsCosmeticOnlyOverlay(string path) =>
        path.StartsWith("Art/", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("Metadata/StatDescriptions/", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".datcl64", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".ui", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".ao", StringComparison.OrdinalIgnoreCase);

    public static bool IsCosmeticOnlyModification(string tableName, IReadOnlyList<string> modifiedColumns) =>
        IsCosmeticOnlyTable(tableName) || (modifiedColumns.Count > 0 && modifiedColumns.All(CosmeticColumns.Contains));
}
