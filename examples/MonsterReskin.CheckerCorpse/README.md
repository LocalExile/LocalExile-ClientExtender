# Checker Corpse: re-skinning a monster

A new monster that re-uses a stock monster's rig, mesh and animations with its own texture. The client half appends one
`MonsterVarieties` row; the server half (for a LocalExile server) lets `/spawn_mob` create it. No DLL and no raw access.

| File | What it does |
| --- | --- |
| `client/patches/checker-corpse.datpatch.json` | Appends a clone of the Drowned Bite zombie (`Metadata/Monsters/Zombies/ZombieBite`) with a new `Id`, `Name` and `AOFiles` |
| `client/Metadata/Monsters/Mods/checker-corpse/CheckerCorpse.ao` | Extends the stock `.ao` and swaps its skin: `remove_skin` names the stock `.sm`, `skin` the new one |
| `client/Art/Models/Mods/checker-corpse/CheckerCorpse.sm` | The stock mesh (`.smd`) with the new material |
| `client/Art/Models/Mods/checker-corpse/CheckerCorpse.mat` | The stock shader with a new colour texture (the stock normal map is kept) |
| `client/Art/Textures/Mods/checker-corpse/checker_colour.dds` (+ `.dds.header`) | A 256×256 BC1 magenta and green checker made from `checker.png`; `convert-dds` writes the `.header` next to it, as the stock textures have |
| `server/checker-corpse/` | The server half: copy it to the server's `Mods/Binaries/checker-corpse/` |

`mod.json` declares the patch in `nativeClient.datPatches` (relative to `payloadDir`, `client/`), which is what Waypoint
merges. The `.ao`, `.sm` and `.mat` are UTF-16LE like the game's own (`.ao` with a BOM, `.sm` and `.mat` without).

## Why `remove_skin`

Skins add up through `.ao` inheritance: a child that only says `skin = "new.sm"` draws both the stock body and the new
one. The game's own variants do it this way: they name the parent's skin in `remove_skin` and then add their own.
Changing only some materials of a skin works too: `<ShapeName> = "<material>.mat:0"` inside `SkinMesh`.

## Build and install

```bash
# the texture (any PNG; BC1 for opaque colour)
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- convert-dds \
  --in examples/MonsterReskin.CheckerCorpse/checker.png \
  --out examples/MonsterReskin.CheckerCorpse/client/Art/Textures/Mods/checker-corpse/checker_colour.dds --format bc1

dotnet run --project src/LocalExile.Client.Cli -- validate examples/MonsterReskin.CheckerCorpse
dotnet run --project src/LocalExile.Client.Cli -- merge --stock /path/to/LocalExile/Client \
  --out /path/to/LocalExile/Client/Mods/.merged-cache examples/MonsterReskin.CheckerCorpse
```

Copy `mod.json` and `client/` to `Client/Mods/checker-corpse/` (Waypoint instead installs the payload into
`Client/Mods/checker-corpse/files/` and runs the merge). The merge writes the new `MonsterVarieties.datc64` and
`content-row-map.json`; the new row is the stock row count (10691 on 3.29.3d with no other mod appending to the table).

## The server half

The server sends a monster's `MonsterVarieties` row and its HASH16, so it has to know the appended row. The script
`server/checker-corpse/Server/CheckerCorpse.cs` reads both from `Client/Mods/.merged-cache/content-row-map.json`
(`ContentRowMap.Load().Find("MonsterVarieties", "checker_corpse")`), copies the stock variety and registers it as a
`MonsterCatalog` overlay with `TimingFrom` = the stock Id, so the copy uses the stock zombie's animation timing
(hit reactions, emerge, attack clocks). Then:

```
/spawn_mob CheckerCorpse
```

Needs a server with `MonsterCatalog.Variety.TimingFrom` and `ContentRowMap`.

## Limits

- The rig, animations, sounds and effects are the stock monster's: this re-skins, it does not add a skeleton.
- Another mod that appends to `MonsterVarieties` can move the row. The server half reads the row map when it loads, so
  reload it (save its file or restart the server) after every client re-merge.
- Change the texture or mesh by replacing files under `client/` and reinstalling the mod (or re-copying `client/`); the
  merged cache only needs rebuilding when the patch changes.
