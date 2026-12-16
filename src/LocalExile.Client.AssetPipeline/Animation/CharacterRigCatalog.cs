namespace LocalExile.Client.AssetPipeline.Animation;

public sealed record CharacterRig(string ClassName, string Attribute, string Model)
{
    public string AoPath => $"Metadata/Characters/{Attribute}/{Attribute}.ao";
    public string ControllerPath => $"Metadata/Characters/{Attribute}/{Attribute}NoWind.ao";
    public string ActPath => Path.ChangeExtension(AoPath, "act");
    public string AstPath => $"Art/Models/Characters/{Model}/rig.ast";
    public string AmdPath => Path.ChangeExtension(AstPath, "amd");
}

public static class CharacterRigCatalog
{
    public static IReadOnlyList<CharacterRig> Players { get; } =
    [
        new("witch", "Int", "Witch"), new("marauder", "Str", "Warrior"), new("ranger", "Dex", "Hunter"),
        new("duelist", "StrDex", "Swordsman"), new("shadow", "DexInt", "Trickster"),
        new("templar", "StrInt", "Templar"), new("scion", "StrDexInt", "Adventurer"),
    ];

    public static CharacterRig Resolve(string key) =>
        Players.FirstOrDefault(r => new[] { r.ClassName, r.Attribute, r.AoPath, r.AstPath }
            .Contains(key.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Unknown player rig '{key}'.");

    public static IReadOnlyList<CharacterRig> Expand(string key) =>
        key.Equals("all-players", StringComparison.OrdinalIgnoreCase) ? Players : [Resolve(key)];
}
