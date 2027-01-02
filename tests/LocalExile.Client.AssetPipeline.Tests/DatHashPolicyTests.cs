using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Client.AssetPipeline.Tests;

public sealed class DatHashPolicyTests
{
    [Theory]
    [InlineData("Strength1", 1230318748u, 3406667097u, 22100, 15747)]
    [InlineData("Sweep", 1307584850u, 1827840414u, 52588, 36657)]
    [InlineData("Café🔥", 2740926842u, 2515759233u, 58738, 44268)]
    public void GoldenUtf8Vectors(string input, uint seedZero, uint content, ushort folded, ushort action)
    {
        Assert.Equal(seedZero, PoeHashing.Hash32Seed0(input));
        Assert.Equal(seedZero, PoeHashing.Hash32(input));
        Assert.Equal(content, PoeHashing.Hash32Content(input));
        Assert.Equal(folded, PoeHashing.Hash16Content(input));
        Assert.Equal(action, PoeHashing.Hash16ActionFold(input));
        Assert.Equal(1, DatPatchMerger.AllocateUniqueHash16(65535, [65535], "Mods"));
    }

    [ClientDbFact]
    public void Stock329_AllRegisteredHashInputsAndAllocatedIdentities()
    {
        string path = ClientDbFactAttribute.ClientDbPath!;

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        db.Open();

        int Check(string query, Action<SqliteDataReader> check)
        {
            using var command = db.CreateCommand();
            command.CommandText = query;
            using var rows = command.ExecuteReader();
            int count = 0;
            while (rows.Read())
            {
                check(rows);
                count++;
            }
            Assert.True(count > 0, query);
            return count;
        }

        foreach (string table in new[] { "BaseItemTypes", "MtxTypes", "HellscapeAOReplacements", "IncursionChestRewards" })
        {
            Assert.Equal(Dat64Hash32Policy.Murmur2Utf8Seed0, Dat64TablePolicy.ForTable(table).Hash32);
            string column = table switch
            {
                "HellscapeAOReplacements" => "Original",
                "IncursionChestRewards" => "ChestMarkerMetadata",
                _ => "Id",
            };
            Check($"SELECT {column}, HASH32 FROM {table}", r => Assert.Equal(PoeHashing.Hash32Seed0(r.GetString(0)), r.GetInt64(1)));
        }

        int zeroGrantedEffects = 0;
        foreach (string table in new[] { "GrantedEffects", "ClientStrings", "ClientStrings2", "Mods", "MiscAnimated",
            "Tags", "Stats", "QuestFlags", "MicrotransactionOnKillEffects", "MicrotransactionOnOpenChestEffects", "MicrotransactionCounters" })
        {
            Assert.Equal(Dat64Hash32Policy.Murmur2Utf8SeedC58F1A7B, Dat64TablePolicy.ForTable(table).Hash32);
            Check($"SELECT Id, HASH32 FROM {table}", r =>
            {
                if (table == "GrantedEffects" && r.GetInt64(1) == 0) zeroGrantedEffects++;
                else Assert.Equal(PoeHashing.Hash32Content(r.GetString(0)), r.GetInt64(1));
            });
        }
        Assert.Equal(11111, zeroGrantedEffects);
        Assert.Equal(1836, Check("SELECT Id, EffectVirtualPath, ObjectHASH32, EffectHASH32 FROM MiscObjects", r =>
        {
            Assert.Equal(PoeHashing.Hash32Content(r.GetString(0)), r.GetInt64(2));
            Assert.Equal(PoeHashing.Hash32Seed0(r.GetString(1)), r.GetInt64(3));
        }));
        Assert.Equal(7849, Check("SELECT t.Id, g.HASH32 FROM MtxTypeGameSpecific g LEFT JOIN MtxTypes t ON g.Type=t._row",
            r => Assert.Equal(PoeHashing.Hash32Seed0(r.GetString(0)), r.GetInt64(1))));
        Assert.Equal(516, Check("SELECT HASH32, HASH16 FROM Pet", r => Assert.Equal(PoeHashing.FoldHash16((uint)r.GetInt64(0)), r.GetInt32(1))));

        foreach (string table in new[] { "WorldAreas", "MonsterVarieties", "NPCs", "ItemVisualIdentity", "ItemVisualEffect",
            "Music", "AtlasNode", "PassiveSkillMasteryEffects", "PassiveSkillOverrides", "Achievements", "AlternateQualityTypes",
            "HarvestCraftOptions", "IncursionRooms", "LabyrinthCraftOptions", "MercenaryBuilds", "MercenaryFlavourText",
            "MercenarySupports", "SentinelPassives", "UltimatumEncounters", "UltimatumItemisedRewards", "UltimatumModifiers" })
        {
            Assert.Equal(Dat64Hash16Policy.FoldMurmur2SeedC58F1A7BUnique, Dat64TablePolicy.ForTable(table).Hash16);
            var occupied = new HashSet<ushort>();
            Check($"SELECT Id, HASH16 FROM {table} ORDER BY _row", r =>
                Assert.Equal(DatPatchMerger.AllocateUniqueHash16(PoeHashing.Hash16Content(r.GetString(0)), occupied, table), r.GetInt32(1)));
        }

        // Stock Sanctum hashes use the display name. Repeated names share a value.
        Assert.Equal(129, Check("SELECT Name, HASH16 FROM SanctumPersistentEffects",
            r => Assert.Equal(PoeHashing.Hash16Content(r.GetString(0)), r.GetInt32(1))));

        // 3.29.3d stock Mods has persistent allocations that cannot be reconstructed by linear probing in row order.
        // Verify every ID/hash pair, pinning the exceptions independently of the new-row allocation algorithm.
        var identities = new HashSet<ushort>();
        var exceptions = new StringBuilder();
        int direct = 0;
        Assert.Equal(40355, Check("SELECT Id, HASH16 FROM Mods ORDER BY _row", r =>
        {
            ushort hash = (ushort)r.GetInt32(1);
            Assert.True(hash != 0 && identities.Add(hash));
            string id = r.GetString(0);
            if (hash == PoeHashing.Hash16Content(id)) direct++;
            else exceptions.Append(id).Append('\t').Append(hash.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }));
        Assert.Equal(25868, direct);
        Assert.Equal("307d0a9fdb10f1c6c6f72bf612f1524642bcdaf47b4b1db7432f4c2f05118a67",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(exceptions.ToString()))));

        foreach (var (table, count) in new[] { ("ActionTypes", 1351), ("GameObjectTasks", 168), ("SpecialMapPins", 13) })
        {
            Assert.Equal(Dat64Hash16Policy.ActionHash16FoldUnique, Dat64TablePolicy.ForTable(table).Hash16);
            Assert.Equal(count, Check($"SELECT Id, HASH16 FROM {table}", r => Assert.Equal(PoeHashing.Hash16ActionFold(r.GetString(0)), r.GetInt32(1))));
        }
        int variants = 0;
        Check("SELECT Variants, __col7 FROM SkillArtVariations", r =>
        {
            var names = JsonSerializer.Deserialize<string[]>(r.GetString(0))!;
            Assert.Equal(names.Select(PoeHashing.Hash16ActionFold), JsonSerializer.Deserialize<ushort[]>(r.GetString(1)));
            variants += names.Length;
        });
        Assert.Equal(1352, variants);
    }

    [Fact]
    public void WorldAreasLoadingScreensAndTipsClassifyAsCosmetic()
    {
        Assert.True(Dat64TableClassification.IsCosmeticColumn("LoadingScreens"));
        Assert.True(Dat64TableClassification.IsCosmeticColumn("loadingscreens"));
        Assert.False(Dat64TableClassification.IsLocalizedDisplayColumn("LoadingScreens"));
        Assert.True(Dat64TableClassification.IsCosmeticOnlyModification("WorldAreas", ["LoadingScreens"]));
        Assert.False(
            Dat64TableClassification.IsCosmeticOnlyModification("WorldAreas", ["LoadingScreens", "AreaLevel"]));

        Assert.True(Dat64TableClassification.IsCosmeticOnlyTable("Tips"));
        Assert.True(Dat64TableClassification.IsCosmeticOnlyTable("tips"));
        Assert.True(Dat64TableClassification.IsCosmeticOnlyModification("Tips", ["Text"]));
    }
}

internal sealed class ClientDbFactAttribute : FactAttribute
{
    internal static string? ClientDbPath =>
        Environment.GetEnvironmentVariable("LOCALEXILE_CLIENT_DB") is { Length: > 0 } env && File.Exists(env) ? env : null;

    public ClientDbFactAttribute()
    {
        if (ClientDbPath is null)
        {
            Skip = "Set LOCALEXILE_CLIENT_DB to a 3.29.3d client.db file.";
        }
    }
}
