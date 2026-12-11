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

## Adding a sound

A child `.ao` can also add sounds to the stock clips. A `SoundEvents` block inside `client { }` adds its events to the
ones the stock `.ao` already has, so the stock sounds keep playing too. The shipped `CheckerCorpse.ao` does not include
one; to try it, add this after `SkinMesh` inside `client { }`:

```
	SoundEvents
	{
		animations = '[
			{
				"name": "death",
				"events": [
					{ "type": "SoundEventType", "time": 0.05, "filename": "Audio/Sound Effects/MonsterSounds/AbyssTwo/Fodders/Palewalkers/Vocals/Aggro", "bone_name": "jnt_head" }
				]
			}
		]'
	}
```

- `name` is a clip of the stock rig. The stock `.act` names them (`idle`, `attack`, `flinch`, `walk`, `death` and `bite`
  for this zombie), and the stock `.ao` also uses `death_dismember`.
- `time` is the point in the clip where the sound starts (stock values look like seconds; they go past 1.0).
- `bone_name` is a bone of this rig that the sound plays at (the zombie's stock events use `jnt_head`, `jnt_midTorso`
  and `root`). It is optional: some stock events leave it out.
- `filename` must be a sound the game already has. Copy it from any monster's `.ao`, not only the parent's (this one is
  the Pale Walker's `Aggro`), exactly as written there, including any `.ogg` or `$(#)`: the game looks the whole string
  up as an FMOD event. Stock events also set `volume`, `priority` and `min_pitch`/`max_pitch`; those can be copied along
  with the name.
- To find names, list the monster `.ao` files with `dotnet run --project src/LocalExile.Client.Cli -- inspect bundles2
  <Client> --prefix Metadata/Monsters/ --limit 100000` and pick the `.ao` paths (the list stops at 50 without
  `--limit`). The CLI lists files but does not extract them; read one with
  `GameArchiveReader.Open(<Client>).ReadFile(<path>)` (the `.ao` is UTF-16LE text) or any Bundles2 extractor.
- The game's sound effects live in its FMOD banks (`FMOD/Desktop/*.bank`), not in loose files. A name that is not
  already in the banks is silent, with or without `.ogg`: the client's FMOD lookup fails (`FMOD_ERR_EVENT_NOTFOUND`) and
  the clip plays without it. This holds even if the mod ships an `.ogg` file of that name: the file is never read.
- The block is JSON inside a string. A JSON error brings up a client exception window when the monster loads, for
  example `"Metadata/Monsters/Mods/checker-corpse/CheckerCorpse@1": Missing a name for object member.`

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

- The rig, animations and effects are the stock monster's: this re-skins, it does not add a skeleton. The `.ao` can add
  sounds that the game already has (see "Adding a sound"), but a `SoundEvents` entry cannot play a new one; a mod's own
  `.ogg` needs a client DLL that plays it through `IAudioService` (see the content guide).
- Another mod that appends to `MonsterVarieties` can move the row. The server half reads the row map when it loads, so
  reload it (save its file or restart the server) after every client re-merge.
- Change the texture or mesh by replacing files under `client/` and reinstalling the mod (or re-copying `client/`); the
  merged cache only needs rebuilding when the patch changes.
