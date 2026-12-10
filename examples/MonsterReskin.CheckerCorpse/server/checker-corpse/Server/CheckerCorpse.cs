// The server half of the checker-corpse example, a LocalExile Gateway script mod: copy this folder to the server's
// Mods/Binaries/checker-corpse/. It mirrors the MonsterVarieties row the client patch appends, so /spawn_mob CheckerCorpse
// spawns it. The row index and HASH16 come from the merged cache's content-row-map.json (written when the client merges
// its mods), so the server sends the row the client's table has. The rest of the variety (life, speed, skills, animation
// timing) is the stock Drowned Bite zombie it re-skins.
using System;
using System.IO;
using GameServer.Core;

public sealed class CheckerCorpse : IMod
{
    const string StockId = "Metadata/Monsters/Zombies/ZombieBite";
    const string Id = "Metadata/Monsters/Mods/checker-corpse/CheckerCorpse";

    public void Load(IModContext mod)
    {
        ContentRowMap? map;
        try { map = ContentRowMap.Load(); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            mod.Log($"cannot read {ContentRowMap.DefaultPath}: {e.Message}");
            return;
        }
        if (map?.Find("MonsterVarieties", "checker_corpse") is not { } row)
        {
            mod.Log($"no MonsterVarieties row \"checker_corpse\" in {ContentRowMap.DefaultPath}: is the client mod installed and merged?");
            return;
        }
        if (row.Hash16 is not { } hash16)
        {
            mod.Log($"the row map entry \"checker_corpse\" has no hash16: rebuild the merged cache");
            return;
        }
        if (Game.Monsters.Find(StockId) is not { } stock || stock.Id != StockId)
        {
            mod.Log($"the stock variety {StockId} is missing from the server's catalog");
            return;
        }
        try
        {
            MonsterCatalog.RegisterOverlay(mod.Manifest.Id, stock with
            {
                Row = row.RowIndex,
                Id = Id,
                Name = "Checker Corpse",
                Hash16 = hash16,
                TimingFrom = stock.Id,
            });
        }
        catch (ArgumentException e) // a re-skin chain with another mod's overlay
        {
            mod.Log($"cannot register {Id}: {e.Message}");
            return;
        }
        mod.Log($"registered {Id} as MonsterVarieties row {row.RowIndex}");
    }
}
