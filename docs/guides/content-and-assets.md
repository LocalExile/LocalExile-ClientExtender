# Brand-New Content, Assets, Overlays, Audio & Packaging

Add **brand-new** 3D models (with PBR normal/roughness/metallic/emissive maps), textures (pure-C# PNG/BMP/TGA/DDS decoding + BC1/BC3/BC4/BC5/BC7 & sRGB encoding), looping `.ogg` audio, `.pet`/`.epk`/`.trl` VFX, FMOD `.bank` inspection, Pet MTXs, Custom Currencies with natural world drops, composable multi-mod `.datpatch.json` content packs across **114 appendable tables**, multi-mod `art/uiimages1.txt` sprite sheets (`spritePatches`), and structural `.ui`/`.ot`/`.ao` text patches (`textPatches`) to Path of Exile 3.29 without replacing stock content or mutating `Client/` files.

[← Documentation Home](../README.md) · [AssetPipeline API Reference](../api/asset-pipeline.md) · [Waypoint API Reference](../api/waypoint.md) · [Capabilities & Limits](capabilities-and-limits.md)

---

## 1. Route A Universal File Overlays & `.merged-cache/` Auto-Mount (`IFileOverlayService`)

The native shim arms **Route A universal live file overlay hooks** before it indexes the startup folders, and the game's file reads wait until that index is published, so early reads (including tables) see the overlays. A large tree therefore delays game startup by its enumeration time. Each native disk root (auto-discovered mod folders, `.merged-cache`, `LECE_OVERLAY_DIR`, and native API mounts) is scanned once on registration and reused across managed callback changes. Restart after changing an environment-defined overlay, or unregister the old token and register the directory again for native API mounts. Dynamic edits to mod directories and `.merged-cache` are served by the managed `IFileOverlayService` layers registered above native disk roots; calling `IFileOverlayService.Invalidate(path)` also refreshes the cached size/availability of an already-indexed native disk entry (and if a file disappears before read, native lookup marks it unavailable and falls back to lower layers). Use ordinary files in trusted, stable roots; native indexing skips linked entries. Avoid case aliases: native matching folds ASCII only and managed layers can choose a different winner.

The native disk overlay accepts up to 32 MiB of input for the 15 extensions it normalizes to UTF-16 (at most 128 MiB plus a BOM after newline expansion). Larger files with those extensions are skipped with a warning. Raw files such as `.txt`, binary range reads and managed callbacks do not have this limit.

- Hooked 3.29.3d functions: `files.exists_query` (`0x0e55340`), `files.size_query` (`0x0e557f0`), `files.read_variant_2` (`0x0e55aa0`), `files.read_whole_file` (`0x0e564d0`), and `files.read_variant_5` (`0x0e56af0`).
- Buffers are allocated from PoE's own slab allocator (`0x2c8cf60`) with 16-byte header + atomic `g_allocatedBytes` (`0x45d36a8`) accounting, bypassing PoE's extension trap for `.ot`, `.ao`, `.dds.header`, `.smd`, `.ast`, and `.datc64`.

### Overlay Precedence

Managed `IFileOverlayService` layers are asked first and win over every native startup disk overlay. Higher numeric priority wins first (defaults: `VirtualFile` `100`, `LooseDirectory` `0`, `BundleOverlay` `-10`; ties break by kind `VirtualFile` > `LooseDirectory` > `BundleOverlay`, then newest registration; `RegisterTextPatch` and `RegisterSprite` sit above normal layers). Once the host has started via the native shim, it mounts the merged cache selected by `LECE_MERGED_CACHE_DIR` / `NATIVEMODS_MERGED_CACHE_DIR` when set, otherwise `<managed-mods-root>/.merged-cache`, as a managed directory at priority `500`, and each enabled mod with a `mod.json` gets its `payloadDir` (falling back to `files/` if `payloadDir` is omitted or does not exist) registered as a managed directory at priority `0`.

The native startup disk overlays serve every file no managed layer provides: everything requested before the host starts, and every non-dot `<mods-root>/<mod>/{files,client}` folder (including disabled mods and any folder of a manifest mod not mounted as its managed payload). Native disk roots are searched newest first, so a runtime API registration can shadow every startup root; within a native root, if multiple files normalize to the same key, the lexicographically smallest physical path (UTF-8 bytes) wins. The native mods root is `LECE_MODS_DIR` / `NATIVEMODS_MODS_DIR`, or `Mods/` beside `LocalExile.ClientHost.dll` (see [Importing Assets](importing-assets.md) for the fallbacks). Later registrations win. From highest to lowest:

1. `LECE_OVERLAY_DIR` / `NATIVEMODS_OVERLAY_DIR` (semicolon-separated; later entries win).
2. Native startup merged cache: `LECE_MERGED_CACHE_DIR` / `NATIVEMODS_MERGED_CACHE_DIR` when configured, otherwise `.merged-cache/` in the native mods root.
3. Auto-discovered `<mods-root>/<mod>/{files,client}`. For native-only folders (no managed layer), `client/` wins over `files/`; for an enabled mod with `mod.json`, its managed `payloadDir` (or `files/` fallback) wins over its other folder. Don't rely on the order between mods.

The cache carries generated assets such as `Data/*.datc64` and custom stat descriptions. Separately, `ClientHostRuntime` reads `content-row-map.json` into `context.Game.Content.RowMap` and advertises `ContentRowMapDigest` in `ClientHandshake`.

### Early-Boot Locale Pack Contract (`t=0`)

Files read by the client before CoreCLR starts — notably `data/languages.dat`,
`Data/<Locale>/*.datc64`, and `Metadata/UI/UISettings.xml` — must be visible to the
native shim's `t=0` startup overlay scan:

- **Supported `t=0` payload folders:** `Client/Mods/<id>/files/` (Waypoint deployment)
  and `Client/Mods/<id>/client/` (default `payloadDir` manual deployment), plus
  `.merged-cache/` and `LECE_OVERLAY_DIR`.
- **Declare stock overrides in `nativeClient.replaces`:** List every replaced stock
  path (such as `data/languages.dat` or `Metadata/UI/UISettings.xml`) in `mod.json`
  `nativeClient.replaces` so package validation (`PAY003`) and cross-mod conflict
  detection (`CNF002`) stay accurate.
- **Avoid late registration for early-boot paths:** Non-`{files,client}` `payloadDir`
  folders and runtime `IFileOverlayService.RegisterVirtualFile` /
  `RegisterVirtualTextFile` / `RegisterTextPatch` calls execute after `t=0` and
  trigger a `ClientModLoader` `WARN` diagnostic when targeting early-boot/locale paths.
- **`UISettings.xml` composition with `nativeClient.uiFonts`:** Because `.merged-cache/`
  has higher LIFO priority than `<mod>/files/`, LECE checks enabled mods for a
  `nativeClient.replaces`-declared `Metadata/UI/UISettings.xml` before falling back to
  stock when merging `uiFonts`. Declare `Metadata/UI/UISettings.xml` in
  `nativeClient.replaces` so `.merged-cache/Metadata/UI/UISettings.xml` merges custom
  fonts on top of the locale pack instead of shadowing it.

### Multi-Language `.datpatch.json` Overrides (`localizedFields`)

Both `append` and `modify` entries in `.datpatch.json` accept an optional
`localizedFields` map (`locale -> { columnName -> localizedString }`), accepting PoE
`Data/<Locale>/` folder names (`"Traditional Chinese"`, `"Simplified Chinese"`,
`"Japanese"`, `"Russian"`, `"Korean"`, `"German"`, `"French"`, `"Spanish"`,
`"Portuguese"`, `"Thai"`) or BCP-47 tags (`"zh-TW"`, `"zh-CN"`, `"ja"`, `"ru"`,
`"ko"`, `"de"`, `"fr"`, `"es"`, `"pt-BR"`, `"th"`):

- Only allowlisted scalar display-text columns are permitted (a strict subset of
  cosmetic columns such as `Name`, `Description`, `Directions`, `Text`, `FlavourText`;
  invalid locale keys — including `"English"` / `"en"`, since canonical English text
  belongs in `fields` — fail with `DAT040`, and disallowed/non-string columns such as
  `Id`, hash sources, unique keys, `ScriptCommand`, `AISFile`, `InheritsFrom`, or
  `__col*` fail with `DAT041`). Cross-mod `modify` collisions on `(Table, Row/Id,
  Locale, Column)` are reported as `CNF010` / `DPF006`.
- **Phase 1 (automatic):** `DatPatchMerger` applies matching `localizedFields` when
  generating localized sibling tables (`Data/<Locale>/*.datc64`), while
  `GameplayDigest` hashes only canonical base fields so multiplayer digests never
  drift across languages.
- **Phase 2 (opt-in primary table):** When `LECE_LANGUAGE` (or
  `MergeOptions.PreferredPrimaryLocale`) is set to a non-English locale, matching
  `localizedFields` are also applied to the primary `Data/<Table>.datc64` *after*
  `GameplayDigest` is computed on canonical base values, and
  `primary-locale:<canonical>` is included in `.merge-fingerprint.json`. Stock
  auto-detection (`MergeOptions.DetectPrimaryLocaleFromStock`) covers English,
  Simplified/Traditional Chinese, Japanese, Russian, Korean, German, French, Spanish,
  and Portuguese; Thai uses explicit `LECE_LANGUAGE` / `PreferredPrimaryLocale`
  (`"Thai"` / `"th"`).

> **Diagnostic Env Vars:** Set `LECE_TRACE_FILES=1` (legacy `NATIVEMODS_TRACE_FILES=1`) to trace `mods/` and `.dat` lookups and the first `[OVERLAY] Found` / `Size` / `Served` line of each overlay path in `nativemods-shim.log`, `LECE_OVERLAY_STATS=1` (legacy `NATIVEMODS_OVERLAY_STATS=1`) to log periodic `[OVERLAY-STATS]` totals (every 2,000 nonempty overlay reads) and up to 300 uncached miss paths, `NATIVEMODS_HOST_DIR` for an explicit self-contained `.NET 10` host directory, or `NATIVEMODS_DISABLE_AUTO_INIT=1` in unit harnesses.

```csharp
IFileOverlayService files = context.Game.Files;

// 1. Register a loose directory
context.TrackDisposable(files.RegisterDirectory(Path.Combine(context.ModDirectory, "client"), priority: 10));

// 2. Register virtual text (auto-selects 12 BOM+CRLF vs. 3 No-BOM + art/uiimages1.txt via EncodeTextForPath)
context.TrackDisposable(files.RegisterVirtualTextFile(
    "Metadata/Pet/Mods/MyMod/MyPet.ot",
    "version 2\nextends \"Metadata/Pet/Pet\"\n",
    priority: 100));

// 3. Register raw binary bytes (.dds, .ogg, .datc64)
context.TrackDisposable(files.RegisterVirtualFile("Audio/Mods/MyMod/theme.ogg", oggBytes, priority: 100));

// 4. Register a packed NMB1 stored-block bundle ([u32 chunkLen][0xCC 0x06][payload])
context.TrackDisposable(files.RegisterBundle(bundlePath, manifestPath, priority: -10));

// 5. Inspect (zero-read Exists in 1.6.0), enumerate, read un-overlaid stock bytes, and hot-invalidate parsed cache (0x1010560)
if (files.Exists("Metadata/UI/Mods/MyMod/Panel.ui"))
{
    string? uiSource = files.ReadAllText("Metadata/UI/Mods/MyMod/Panel.ui");
    byte[]? stockBytes = files.ReadStockGameFile("Metadata/Items/Item.it");
    files.InvalidateCachedAsset("Art/Textures/Mods/MyMod/icon.dds");
}

// 6. Composable 1.6.0 overlay helpers: virtual prefix listing, auto-merged art/uiimages1.txt sprites, and composable text patches!
IReadOnlyList<string> modFiles = files.EnumerateFiles("Metadata/UI/Mods/MyMod/");
context.TrackDisposable(files.RegisterSprite("MyMod/CustomBadge", "Art/Textures/Mods/MyMod/badge.dds", width: 64, height: 64));
context.TrackDisposable(files.RegisterTextPatch("Metadata/UI/InGameState/CharacterPanel.ui",
    text => text.Replace("// anchor", "// injected by my-mod", StringComparison.Ordinal), priority: 10));
```

---

## 2. 3D Meshes (`.fmt` Static, Multi-Bone `.ast`, Rigged `.smd`), `.dds` Textures & FMOD `.ogg` Audio

For a loose texture overlay you can check in game, see [Importing Assets](importing-assets.md).

### CLI Commands (`LocalExile.Client.AssetPipeline`)

```bash
# 1a. glTF 2.0 .glb -> native 3.29.3d .smd + .smd.header + .sm + .ast v7 + .amd + .mat + .ot/.ao/.act (rigid Pet/Misc pipeline)
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-glb --in /path/to/model.glb --out dist/my-assets

# 1b. glTF 2.0 .glb -> native 3.29.3d static mesh .fmt (v9 DOLm lver=4, 24B verts) + .fmt.header + .mat + optional .ao/.aoc
#     Empties named attach:<name>:<point> (name: letters, digits, _; point 0, 1, 2, ... per name) become the .fmt's
#     attachment points at their world position, e.g. attach:emit_01:0 for the .ao line
#     continuous_effect = "emit_01 Metadata/Effects/Environment/hideout/BeaconOfSalvation/fx/HangingqwBrazier/fire_01.pet"
#     (stock: Metadata/Terrain/Hideouts/BeaconOfSalvation/Objects/HangingqwBrazier.ao).
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-glb-fmt --in /path/to/prop.glb --out dist/my-assets --name MyProp \
  --art-base Art/Models/Mods/MyMod --meta-base Metadata/MiscellaneousObjects/Mods/MyMod --span 84 --center --textures

#     --textures (convert-glb-fmt and convert-glb-smd) also writes a .dds + .dds.header pair for each usable
#     embedded image the .mat files name, plus the shared flat normal when one is needed (GlbTextureWriter): albedo BC1 (RGBA8 for alpha MASK/BLEND materials), NormalGlossAO packed
#     from normal + metallic-roughness (G = roughness x roughnessFactor) + occlusion (1 + strength x (sample - 1)), or a shared flat
#     normal when the material has none of those maps; metallic-roughness RGBA8, occlusion BC4, emissive BC1.
#     The emissive map of an OPAQUE or MASK material glows in game (stock GlowAdd.fxgraph, scaled by the strongest
#     channel of emissiveFactor; bake a tint into the image). A BLEND material gets no glow, with a WARNING.
#     Without it no .dds is written: the .mat files still name the paths, and you supply each .dds and its
#     .dds.header yourself. A material that samples through TEXCOORD_1+ or KHR_texture_transform, or has a
#     baseColorFactor other than 1, gets a WARNING: the mesh keeps only TEXCOORD_0 and the factor is not
#     applied, so bake both into the GLB. --name and --object-name are single file names (no separators or "..").
#     Only PNGs in BIN buffer views are decoded (in process). File and data URIs, JPEG and WebP are skipped
#     with a WARNING. Check warnings even with exit code 0 and "0 missing": missing counts only unwritten
#     paths, and a packed map may use defaults for skipped channels. Untextured materials also name an albedo.
#     A PNG whose bytes are not a PNG, or whose
#     header says over 8192 px, fails before decoding; so does a GLB whose images, resized maps and converted
#     textures (plus the decoder's buffers while a PNG decodes) together pass 5 x 8192^2 pixels. Every texture is
#     converted before any file is written. On error (exit 2) the converter attempts to restore replaced files.
#     If interrupted or rollback fails, check the staging folder: use manifest.txt to restore each old-<n> to
#     its original path before retrying. Windows read-only targets, links below --out, paths with control
#     characters and conflicting material names are rejected. Omit --textures to skip DDS writes.
#     Commands that replace several files (convert-glb-fmt, convert-glb-smd, build-maxwell, the currency and minimap icon
#     pairs) lock the output folder (a per-user lece-staging-<hash>.lock in local app data, falling back to a per-user temp folder; stale locks older than 7 days are pruned automatically and are safe to delete when idle). Use one output path; don't concurrently edit it or use nested folders, drive aliases,
#     short names, different users or separate temp/data directories to write to the same tree. Maps packed
#     into one normal must have about the same shape (not 8192x1 with 1x8192). Virtual output paths cannot contain
#     traversal segments, and every resolved destination must stay under --out (the CLI rejects links below it;
#     the verify commands use the same check for the texture paths a .mat names). The shared flat normal is now
#     "<name>_flat-normal.dds" (was "_flat_normal"), with or without --textures; a "_flat_normal.dds" left in the
#     output folder gets a WARNING if unused by this bundle. Check retained materials too before moving files.
#     If a .mat expects the shared flat normal, copy both the .dds and its .dds.header to the new names,
#     or regenerate both with --textures.
#     (A material named "flat" with its own maps keeps "<name>_flat_normal.dds" as its own normal; no warning then.)
#
#     Smaller textures, both opt-in and only with --textures (without them the output does not change):
#       --bc7                    normal (packed and flat), metallic-roughness and MASK/BLEND albedo as BC7 instead of
#                                RGBA8, a quarter of the size; the .mat files declare "BC7". Normal and
#                                metallic-roughness maps use BC7 modes 5 and 6 per block, alpha albedo mode 6. Lossy.
#       --max-texture-size <px>  area-average every larger texture down so its longest side is <px> (4..8192). A side that
#                                was a multiple of 4 stays one. Alpha weighs the colours only for MASK/BLEND albedo.

# 1c. Rigged glTF 2.0 .glb -> native 3.29.3d 4-bone skinned .smd (v3 DOLm) + .smd.header + multi-bone .ast v7 + .amd v5 + .sm + .mat + .ao
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-glb-smd --in /path/to/creature.glb --out dist/my-assets --name MyCreature \
  --art-base Art/Models/Mods/MyMod --meta-base Metadata/Monsters/Mods/MyMod --fps 30 --span 96

# 1c'. Edited stock mesh kept on the stock rig: --bind-to <stock rig.ast> writes only the mesh (.smd, .smd.header, .sm,
#     .mat, .ao) and points the .ao at the stock rig (--bind-ast-path, a game path; the .amd is taken next to it unless
#     --bind-amd-path says otherwise), so the monster keeps every stock animation. The GLB's own animations are ignored.
#     The .ao is the converter's minimal one (animation controllers and the skinned mesh), not a copy of the stock
#     monster's .ao, so stock attachments and effects are not carried over. Each glTF joint must have a stock bone of
#     the same name (after the importer's name clean-up), the same parent
#     and the same rest pose (1e-3); vertex weights are renumbered to the stock bone indices. Export the stock mesh with
#     export-glb, edit only the mesh in Blender (don't move, add or rename bones), and convert without --span/--center.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-glb-smd --in edited-zombie.glb --out dist/my-assets --name MyZombie \
  --art-base Art/Models/Mods/MyMod --meta-base Metadata/Monsters/Mods/MyMod \
  --bind-to extracted/Art/Models/MONSTERS/Zombie/rig.ast --bind-ast-path Art/Models/MONSTERS/Zombie/rig.ast

# 1c''. New rig with per-clip settings: every clip loops and has no .amd events unless --clips says otherwise. The file is keyed
#      by glTF animation name (a name the .glb does not have, or has twice, is an error); "playback" is "once" (attacks,
#      deaths: a looping death replays on the corpse) or "loop"; each event has a name, "ms" from the clip start (0..clip
#      length) and an optional "position" in the .glb's own coordinates (moved with the mesh by --span/--center; without
#      one the event holds 0 0 0, like stock "remove_collidability"). Stock attack clips mark their hit with a "contact"
#      event. Events are written in the order given.
#      clips.json: { "slam": { "playback": "once", "events": [ { "name": "contact", "ms": 420, "position": [0, 0.9, 0.6] } ] },
#                    "death": { "playback": "once" } }
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-glb-smd --in /path/to/creature.glb --out dist/my-assets --name MyCreature --span 96 --clips clips.json

# 1d. Binary round-trip inspector for stock or generated .fmt, .smd, and .ast (v7..v12) files
#     Static meshes: .fmt v6–v9, each checked against its .fmt.header when one is given or lies next to it.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  inspect-mesh --in dist/my-assets/Art/Models/Mods/MyMod/MyProp.fmt --header dist/my-assets/Art/Models/Mods/MyMod/MyProp.fmt.header

# 1e. Stock (or generated) .smd/.fmt/.sm + rig.ast -> glTF 2.0 .glb for editing in Blender: one primitive per shape,
#     skin + inverse bind matrices, every clip as an animation, colour textures as PNG (alphaMode MASK only when the .mat is
#     not declared Opaque and some texel has alpha < 128). LOD 0 unless --lod n. Light animation tracks are not supported.
#     Materials and textures come from the .sm: pass it as --in (or --sm); with a bare .smd the one .sm next to it that names
#     the .smd is used (if several do, none is picked: pass one with --sm), and the .mat/.dds files it points at must be
#     extracted too, or the materials stay untextured.
#     Blender's glTF importer adds a hidden 'Icosphere' object as the bone display shape (Disable Bone Shape turns it off);
#     it is not part of the .glb.
#     v8+ .ast tracks need an Oodle decoder: --ooz points at LocalExile's Tools/ooz/ooz_worker.mjs (it fails loudly without).
#     Units stay PoE units (stock human NPCs are 160-190 units tall, so about 1 cm each): Blender imports them as metres,
#     a person shows up ~170 m tall; scale the view, not the model. To bring an edit back unchanged in size and position,
#     re-import with convert-glb-smd/-fmt WITHOUT --span or --center. .fmt attachment points (the named points an .ao
#     binds effects to) come out as empties named attach:<name>:<point> and go back in through convert-glb-fmt.
#     Not carried back by the converters today: material paths (glTF extras poe_material; write the .sm/.mat by
#     hand), clip fps/playback/events (extras poe_fps/poe_playback; convert-glb-smd uses --fps, and --clips for playback and events), shape names lose their "Shape"
#     suffix in glTF (re-import adds it back), tangents, other LODs, .ast lights, bone flags, and second clip names.
#     Both .smd versions the stock files use are read: v3 and the older v1 (many stock monsters, one LOD); v2 is not.
#     convert-glb-smd always writes v3.
#     Static meshes: .fmt v6–v9 are read. Versions 6–8 have one LOD; their lights are not exported (export-glb says
#     how many it left out), and a file without triangles holds only lights or attachment points and is refused.
#     convert-glb-fmt always writes v9.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  export-glb --in extracted/Art/Models/Pet/Cat/GreyCat.sm --ast extracted/Art/Models/Pet/Cat/Rig.ast \
  --ooz ../LocalExile/Tools/ooz/ooz_worker.mjs --out cat.glb

# 1f. Round-trip check over extracted stock files (never commit them): each .smd (+ sibling rig.ast) and .fmt goes
#     through export-glb and back through convert-glb-smd/-fmt and is compared corner by corner: positions (relative
#     1e-5), UVs (1e-5), normals, weights by bone name, bind matrices, the glTF rest pose (node chain x inverse bind = I),
#     clip key times/translations/scales and rotation keys as an angle (0.05 deg), shape names. Known losses (material
#     paths, clip playback mode, per-clip fps when clips differ, lower-cased shape names and numbered repeats of a
#     shape name in some v1 files) produce warnings. A bare .smd uses a unique sibling .sm that names it, as in export-glb.
#     Missing or ambiguous material sources and unreadable textures produce warnings, as does a mesh-only check when
#     there is no sibling rig.ast. Unsupported versions (.smd v2), .fmt v6–v8 without triangles and
#     light animation tracks are SKIP; rigs whose tracks need an Oodle decoder are SKIP with their own count when
#     --ooz is not given (the ooz worker folder needs its node_modules installed). Exit 1 on any FAIL or when nothing
#     passed. The same check runs in the test suite when LECE_STOCK_CORPUS points at such a folder; the test has no --ooz, so it prints how many rigs it could not check.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  roundtrip-check --corpus extracted/Art/Models --ooz ../LocalExile/Tools/ooz/ooz_worker.mjs

# 1g. Copy a stock attack clip with its "contact" moved (the hit lands at 0.85 of the clip instead of 0.64).
#     The copy keeps the clip length: the wind-up is stretched to end at --contact, the follow-through fills the rest,
#     and every key and .amd event moves with it. --name must sort after every clip of the rig (zz_...) so stock clips
#     keep their indices; the output prints the new clip's index, length and contact in ms. The whole rig, every clip,
#     is re-written as .ast v7 into --out (never over the input): no lights (such rigs are refused), no bone flags, no
#     extra key sets (a track's 4th-6th key arrays), no v10+ track flags or second clip names, header byte 3 = 0.
#     A clip whose keys end more than a frame away from its .amd length is refused.
#     Point the monster's .act at the new clip in the mod's client files. The server times hits from its own data,
#     so the mod must also tell the server the new clip's index and contact.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  copy-clip --ast extracted/Art/Models/MONSTERS/SkeletonSoldier/SkeletonSoldier02/Rig.ast \
  --amd extracted/Art/Models/MONSTERS/SkeletonSoldier/SkeletonSoldier02/Rig.amd \
  --from attack1 --name zz_attack1_late --contact 0.85 --out mymod/client/Art/Models/MONSTERS/SkeletonSoldier/SkeletonSoldier02 \
  --ooz ../LocalExile/Tools/ooz/ooz_worker.mjs

# 2. PNG/TGA -> PoE DX10 .dds + exact 3.29.3d .dds.header (examples: bc1 | bc3 | bc7 | rgba8)
#    JPEG input requires ImageMagick's magick command on PATH.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-dds --in '/path/to/icon.png' --out '/path/to/dist/my-assets/Art/2DItems/Pets/Mods/MyMod/MyPet.dds' --format rgba8

# 2b. UI sprite -> PoE DX10 .dds + .dds.header pair + ready-to-paste nativeClient.spritePatches JSON entry
#     Default format is rgba8 (lossless alpha; bc3/bc7 optional). --border-slice treats --in as a 3x3 grid
#     and emits 8 border sprites + a multipart border = normal, ...; snippet. ui-border accepts a grid or 8 PNGs.
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  ui-sprite --in '/path/to/button.png' --out 'dist/my-assets/Art/Textures/Mods/MyMod/Button.dds' \
  --texture 'Art/Textures/Mods/MyMod/Button.dds' --name 'Art/2DArt/UIImages/Mods/MyMod/Button' \
  --format rgba8 --json-out button.sprite.json

# 3. .opus/.mp3/.wav -> 48 kHz stereo Vorbis .ogg (validated OggS + \x01vorbis header)
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  convert-audio --in /path/to/theme.opus --out dist/my-assets/Audio/Mods/MyMod/theme.ogg

# 4. Append Pet MTX rows to stock .datc64 extracted read-only from Client/Bundles2/
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  patch-dat --client /home/nam/Git/LocalExile/Client --out dist/my-assets

# 5. Append Custom Currency rows from a JSON spec (--base-overlay layers multiple currency mods)
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  build-currency --spec my-currencies.json --client /home/nam/Git/LocalExile/Client --out dist/my-currency-assets

# 6. Minimap pictures for new .tdt tiles -> Minimap/<tile dir>.mtp + BC3 sRGB page(s) (see "Minimap Pictures for New Tiles")
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  build-minimap --manifest my-room/minimap.json --out dist/my-room/client

# Turnkey showcase scripts:
./scripts/build-maxwell-assets.sh
./scripts/build-siphon-assets.sh
```

### C# Library API (`LocalExile.Client.AssetPipeline`)

```csharp
using LocalExile.Client.AssetPipeline.Audio;
using LocalExile.Client.AssetPipeline.Dds;
using LocalExile.Client.AssetPipeline.Mesh;

// 1a. Static mesh .fmt (v9 DOLm, 24B verts, flags 0x0238) + .fmt.header + .mat + optional .ao/.aoc:
GlbScene propScene = GlbParser.ParseFile("altar.glb");
PoeFmtBundleResult fmtBundle = GlbToFmtConverter.Convert(propScene, new PoeFmtConversionOptions
{
    ArtBasePath      = "Art/Models/Mods/MyMod",
    MetadataBasePath = "Metadata/MiscellaneousObjects/Mods/MyMod",
    BaseName         = "LeagueAltar",
    TargetSpan       = 84f,
    CenterHorizontally = true,
});

// 1b. Multi-bone skeleton .ast (v7 uncompressed inline tracks — verified in Game.exe 0x142bf8090) + .amd v5:
GlbScene rigScene = GlbParser.ParseFile("boss.glb");
PoeAstBundleResult astBundle = GlbToAstConverter.Convert(rigScene, new PoeAstConversionOptions
{
    ArtBasePath = "Art/Models/Mods/MyMod",
    BaseName    = "LeagueBoss",
    SampleFps   = 30f,
});

// 1c. Full 4-bone skinned .smd (v3 DOLm, 32B skinned verts) + .smd.header + multi-bone .ast + .amd + .sm + .mat + .ao:
PoeSmdBundleResult smdBundle = GlbToSmdConverter.Convert(rigScene, new PoeSmdConversionOptions
{
    ArtBasePath      = "Art/Models/Mods/MyMod",
    MetadataBasePath = "Metadata/Monsters/Mods/MyMod",
    BaseName         = "LeagueBoss",
    SampleFps        = 30f,
});

// 1d. Legacy 1-bone rigid Pet/Misc helper (GlbToPoeMeshConverter):
PoePetAssetBundle meshBundle = GlbToPoeMeshConverter.Convert(propScene, new PoePetMeshOptions
{
    ArtBasePath      = "Art/Models/Mods/MyMod",
    MetadataBasePath = "Metadata/Pet/Mods/MyMod",
    ObjectBaseName   = "MyPet",
    ModelBaseName    = "mypet",
    TargetLongestHorizontalSpan = 84f,
});

// 2. Texture -> DX10 .dds + .dds.header pair (pure-C# PNG/BMP/TGA/DDS decoding via PureImageCodec — zero external ImageMagick dependency!)
//    PoeDdsFormat.Bc1 / Bc1Srgb     = DXGI 71/72 (opaque albedo)
//    PoeDdsFormat.Bc3 / Bc3Srgb     = DXGI 77/78 (compressed alpha)
//    PoeDdsFormat.Bc4               = DXGI 80 / PoE fmt 208 (single-channel roughness/AO)
//    PoeDdsFormat.Bc5               = DXGI 83 / PoE fmt 210 (two-channel tangent normals)
//    PoeDdsFormat.Bc7 / Bc7Srgb     = DXGI 98/99 / PoE fmt 213 (high-quality RGBA Mode 6, 1.6.0)
//    PoeDdsFormat.Rgba8 / Rgba8Srgb = DXGI 28/29 / PoE fmt 21  (2D icons 156x156 pets, 78x78 currencies)
DdsOutput iconDds = DdsTextureConverter.ConvertImageFile("icon.png", PoeDdsFormat.Rgba8, resizeWidth: 156, resizeHeight: 156);
DdsTextureConverter.WritePair(Path.Combine(outDir, "Art/2DItems/Pets/Mods/MyMod/MyPet.dds"), iconDds);

//    512x512 black-background PNG -> 78x78 flood-fill alpha-cutout RGBA8 currency icon:
DdsOutput orbIcon = DdsTextureConverter.ConvertCurrencyIconFile("siphon_orb_empty.png", targetWidth: 78, targetHeight: 78);
DdsTextureConverter.WritePair(Path.Combine(outDir, "Art/2DItems/Currency/Mods/Siphon/SiphonOrbEmpty.dds"), orbIcon);

// 3. Audio -> 48 kHz stereo Vorbis .ogg & read-only FMOD .bank inspection (1.6.0):
OggVorbisInfo oggInfo = AudioTranscoder.TranscodeToOggVorbis("theme.opus", Path.Combine(outDir, "Audio/Mods/MyMod/theme.ogg"));
FmodBankInfo bankInfo = FmodBankInspector.InspectFile("Master Bank.strings.bank");

// 4. VFX (.pet/.epk/.trl) parsing & validation (1.6.0):
VfxValidationResult vfxCheck = VfxAssetParser.ValidateFile("Metadata/Effects/Mods/MyMod/Pulse.pet");
```

> **VFX file shapes** follow the 3.29.3d formats, including rain effects that use `CameraFrustumPlaneEmitter`. Validation expects one document per file. The stock `ds_impact_midline.pet` contains extra documents after its GPU block and fails this check. A `.pet` is an optional `version N` line, the emitter count line, that many `{ ... }` emitter blocks, and an optional trailing JSON block (`{"gpu_emitters": [...]}`) that is not counted. The count line must match the blocks: the client stalls for minutes loading a `.pet` whose count is larger, so `ValidatePet` reports it as an error and `WritePet` always writes the count from `Emitters`. An emitter type the game's files never use is an error for the same reason, and so is a block after the JSON block. A `.trl` is the trail count line, an optional `version N` line, the trail blocks and the same optional JSON block. A `.epk` is a list of statement lines (`ParticleEffect`, `TrailEffect`, `AttachedObject`, ...; a line starting with a quote continues the previous one) with an optional `RenderPasses` line followed by a JSON object; a keyword the game's files never use is an error; `ValidateEpk` lists the quoted paths the statements reference in `ReferencedFiles`, and `nativemods inspect` prints them with the warnings. A statement continued on several lines is written back on one. The files are UTF-16LE with a BOM; bare LF line endings are accepted (the game's JSON blocks use them), and the writers use CRLF.

> **Checked before install:** `nativemods validate` (and so `pack`, `deploy` and the Waypoint installer, which share `DualModPackageValidator`) runs this parser over every `.pet`, `.epk` and `.trl` in the payload. A parser error is a `VFX001` error, so a mod with such a file is refused; a parser warning is `VFX002`; and a path the file references inside the mod's own `Mods/<id>/` (or `Mods/<last-hyphen-segment>/`) namespace (a material path of a `.pet` emitter, `.trl` trail or `.epk` render pass, or an `.epk` statement path) that the payload does not have is a `VFX003` warning. Any encoding the packer accepts (UTF-8, UTF-16LE or UTF-16BE, with or without a BOM) is checked the way it is converted for the game, so an empty `.epk` is only a warning. Paths outside the namespace are stock files and are not checked.

> **PBR glTF Extraction (`1.6.0`):** `GlbParser` and `PoeMeshHelpers.BuildMatJson(PoePbrMaterialSpec)` (with `RgbaImage.PackNormalRoughnessAo`) extract PBR normal maps (`normalScale`), metallic-roughness (`metallicFactor`/`roughnessFactor`), occlusion (`occlusionStrength`), emissive (`emissiveFactor`), and `MASK` `alphaCutoff` (`ForceAlphaTestWithShadow.fxgraph`) across `GlbToFmtConverter`, `GlbToSmdConverter`, and `GlbToPoeMeshConverter`.

### Looping & 3D World-Positioned Custom `.ogg` Audio + FMOD 2.03 Events (`IAudioService`)

`IAudioService` dynamically loads PoE's `fmod.dll` **2.03** (initializing with default left-handed `FMOD_INIT_NORMAL = 0x0` and keeping that flag if falling back to `FMOD_OUTPUTTYPE_NOSOUND` on headless machines; `LiveAudioManager`'s Core instance uses `max_channels = 64`, while PoE's own audio manager limit is `0x200` = `512`). Because PoE 3.29's world space is Z-down with a left-handed camera basis (`world_up = (0, 0, -1)`), listener `up` is set to `(0, 0, -1)` so FMOD's left-handed cross products (`right = up × fwd`, `up_ortho = fwd × right`) match all three live camera axes with zero elevation flip. As of **`1.2.0`** (upgraded to true FMOD 2.03 3D spatial attributes + Gram-Schmidt orthogonalized camera listener axes with clean single-rolloff attenuation fallback in **`1.6.0`**), it supports both 2D audio and **3D spatialized world-positioned audio** (`PlaySoundAtPosition` / `SetChannelPosition`) with automatic cleanup on mod unload:

```csharp
IAudioService audio = context.Game.Audio;

// 2D looping audio:
int handle = audio.PlaySoundFile("Audio/Mods/Maxwell/stock_market.ogg", volume: 0.75f, loop: true);
audio.SetChannelVolume(handle, 0.40f);
bool playing = audio.IsChannelPlaying(handle);
audio.StopChannel(handle); // Always stop in IClientMod.Unload()!

// 3D world-positioned audio (1.2.0; automatically updated against the live camera/listener each frame):
AudioChannelHandle spatial = audio.PlaySoundAtPosition(
    "Audio/Mods/MyLeague/altar_hum.ogg",
    x: altarX,
    y: altarY,
    z: altarZ,
    volume: 0.85f,
    maxDistance: 900f,
    loop: true);
audio.SetChannelPosition(spatial, newX, newY, newZ, maxDistance: 900f);

int sfx = audio.PlayEvent("event:/UI/ButtonClick", volume: 1.0f);
```

Mod `.ogg` sounds follow the game's volume: their volume is multiplied by the game's sound-effect slider times its master slider (`vca:/SoundEffect` × `vca:/Master`), so a player who turns sound effects down or off turns mod sounds down too. They do not follow the music or ambient sliders, the game's mute-in-background option or its output device (they play on the default device). `PlayEvent` plays a game event through the game's own audio, which already follows the sliders.

---

## 3. Multi-Mod Declarative `.datpatch.json`, `spritePatches` & `textPatches` (`1.0.0` → `1.6.0`)

Instead of shipping conflicting whole-file `.datc64` binaries or overriding stock `art/uiimages1.txt` / `.ui` files in `nativeClient.replaces`, content mods declare **`nativeClient.datPatches`** (e.g., `client/patches/<mod>.datpatch.json`), **`nativeClient.spritePatches`** (`1.6.0`), and **`nativeClient.textPatches`** (`1.6.0`). Multiple mods can compose deterministically into **`Client/Mods/.merged-cache/`** via **`DatPatchMerger`**, **`SpriteSheetMerger`**, and **`TextAssetPatcher`** (`LocalExile.Client.AssetPipeline`, bundled with the 3.29.3d `poe-dat-schema` via `Dat64SchemaRegistry`).

### What `.datpatch.json` Supports (`1.6.0`)

Waypoint and `nativemods deploy` support 92 appendable tables. The 22 additional [node tables](#node-tables) are supported only by standalone merge commands.

| Operation / Feature | Semantics & Automatic Safety Invariants |
|---|---|
| **`append`** | Appends rows to any of the **114 appendable tables** (`BaseItemTypes`, `ItemVisualIdentity`, `CurrencyItems`, `MtxTypes`, `MtxTypeGameSpecific`, `Pet`, `MonsterVarieties`, `NPCs`, `Chests`, `Projectiles`, `MiscObjects`, `MiscAnimated`, `HideoutDoodads`, `ExecuteGEAL`, `ClientStrings`, `Mods`, `ModType`, `BuffDefinitions`, `MinimapIcons`, `BuffVisuals`, `NPCTalk`, `Words`, plus **`1.6.0` additions**: `Tags`, `FlavourText`, `SoundEffects`, `UniqueStashLayout`, `ItemVisualEffect`, `DivinationCardStashTabLayout`, `HarvestCraftOptions`, `UniqueStashTypes`, `DropEffects`, plus `FragmentStashTabLayout`, `BlightStashTabLayout`, `CurrencyStashTabLayout`, `DeliriumStashTabLayout`, `DelveStashTabLayout`, `EssenceStashTabLayout`, `MetamorphosisStashTabLayout`, `WorldAreas`, `Maps`, `AtlasNode` for [mod areas](#mod-areas-worldareas-maps-atlasnode), `NPCTextAudio` for [voice lines](#new-npc-voice-lines-voicelines), `Topologies` for [mod layouts](#mod-layouts-topologies), `ItemisedVisualEffect` for cosmetic visual/slot links, `Ascendancy` for [detached ascendancies](#mod-ascendancies-ascendancy), `PassiveSkillTreeUIArtAscendancy` for [their frames](#atlas-ascendancy-frames-passiveskilltreeuiartascendancy), the [skill and art tables](#skills-gems-and-tooltip-filters), [gated ActionTypes](#action-aliases-and-client-prediction), and the [node tables](#node-tables)) via `cloneFromRow` / `cloneFromId` (deep-copying every `foreignrow[]`, `row[]`, `string[]`, `bool[]`, `i8[]`/`u8[]`/`i16[]`/`u16[]`/`i32[]`/`u32[]`/`i64[]`/`u64[]`/`f32[]`/`f64[]`, `enumrow[]`, `IsInterval` `[min, max]` pairs, and `string` via `CloneRowDeep` + schema-wide `VerifyNoPointerArrayAliasing`). Resolves cross-table **`$ref:TableName:EntryKey`** references across two passes and **`$lookup:TableName:RowId`** (`1.6.0`) stock foreign-key lookups by string `Id` (so mods no longer hardcode `ItemClassesKey: 30` or `InventorySoundEffect: 33`!). Auto-computes `HASH32`, allocates collision-free `HASH16` & unique `MtxTypes.__col18`, and enforces the `65,535` row ceiling except on the two 32-bit level tables (`Ascendancy` stops at `255`). Hard-rejects closed `Stats`/`ItemClasses` appends. |
| **`modify` & `arrayOps`** | In-place column updates by `rowIndex` or `id` (e.g., raising currency `StackSize` / `CurrencyTab_StackSize` to `65535`, or safe non-ID edits on existing `Mods` / `Stats` rows), plus **`1.6.0` incremental array operations** (`DatArrayOperation`: `appendItems`, `removeItems`, `setIndex` inline in `fields` or via `arrayOps`, preserving `IsInterval` 2-element pairs and zero `foreignrow[]` aliasing). Protects `Stats.Id` and `Stats.HASH32` from mutation. Cross-mod collisions on `(Table, Row/Id, Column)` are caught at validation (`CNF010` / `DPF006`). |
| **`allocateDeadStat` & Multi-Stat `StatDescriptions`** | Allocates a deterministic slot from the **30 verified dead stock `Stats` rows** (`old_do_not_use_*` / `currently_unused_*`, strictly excluding row `464`), **preserves each row's stock `Stats[row].Id` & `HASH32`**, wires `$ref:Stats:<key>` into `Mods.datc64`, and emits UTF-16LE BOM+CRLF **`Metadata/StatDescriptions/<mod>_custom_stats.txt`** overlays — including **`1.6.0` multi-stat templates** (`\t2 <stat1> <stat2>` min/max ranges via `statDescriptions` and `allocateDeadStat.additionalStats`). |
| **Upfront Type & Range Validation (`1.6.0`)** | `DatPatchValidator` catches field type mismatches (`DAT027`), numeric overflow/underflow (`DAT028`), invalid `$lookup` syntax/table mismatches (`DAT029`), `arrayOps`/`IsInterval` errors (`DAT030`), `statDescriptions` errors (`DAT031`), malformed `voiceLines` (`DAT032`), [`Ascendancy` rule violations](#mod-ascendancies-ascendancy) (`DAT037`), [Atlas ascendancy node violations](#atlas-ascendancy-nodes-passiveskills) (`DAT038`) and [ascendancy frame violations](#atlas-ascendancy-frames-passiveskilltreeuiartascendancy) (`DAT039`) at `nativemods validate` time. |

### Skills, gems and tooltip filters

Run `nativemods inspect-skill-tables` to see the schema strides, row limits, composite keys, hashes and enum bounds. Run `nativemods validate-skills <file-or-folder>` for offline checks. Add `--stock <client-directory>` to resolve stock IDs, check stock assets and run a full merge in memory. Offline validation checks package assets under `Mods/` and treats other `Metadata/` and `Art/` paths as stock candidates.

```json
{
  "modId": "ember",
  "skillGems": [{
    "id": "EmberBolt",
    "name": "Ember Bolt",
    "castTime": 750,
    "activeSkill": {
      "id": "ember_bolt",
      "displayedName": "Ember Bolt",
      "actionType": "Fireball",
      "description": "Launch a burning bolt.",
      "icon_DDSFile": "Art/2DArt/SkillIcons/iconfireball.dds",
      "projectiles": [{
        "id": "Metadata/Projectiles/Mods/ember/Bolt",
        "aoFiles": ["Metadata/Effects/Spells/fireball/fireball_new2.ao"]
      }]
    },
    "levels": [
      { "level": 1, "playerLevelReq": 1, "costs": { "Mana": 5 } },
      { "level": 2, "playerLevelReq": 2, "costs": { "Mana": 6 } }
    ]
  }],
  "statFilterOverrides": [{
    "skillId": "ember_bolt",
    "filters": ["$spell_damage", "$supports_all"],
    "descriptions": [{
      "identifier": "ember_damage",
      "stats": ["damage_+%"],
      "description": { "template": "{0}% increased Damage" }
    }]
  }]
}
```

The gem ID keys the new base item, gem, gem effect, granted effect, stat set and quality rows. Level keys use `EmberBolt.1`, `EmberBolt.2` and so on. The nested active skill owns its own ID. Put cast time, attribute, constant stats, quality stats and the consecutive level curve on the gem. A standalone `activeSkills` entry takes the same effect fields directly. Use `supportGems` with `supportGemLetter`, `supportText` and `allowedActiveSkillTypes` for supports. Active and support bases default to the Fireball and Added Fire Damage item templates. Supply `cloneFromId` or `itemVisualIdentity` to change them. Use a stock action or [declare an action alias](#action-aliases-and-client-prediction).

Use `customProjectiles` to add an arrow variant. Set `artId`, `variant` and `stockVariantName` on a projectile. The first free 3.29.3d indices are 2 for `burning_arrow`, 6 for `caustic_arrow` and 5 for `ice_shot`. The existing projectile slot stays in place. The default parent `Metadata/Projectiles/Projectile` needs no custom object template. For `customBuffs`, supply `id`, `name`, `grantedStats`, `isRecovery`, `__col44`, `id2`, `mergeMode` and `buffLimit` to match the server's buff message.

Each skill can have one filter owner. The merger preserves existing filters, adds identifiers from the descriptions and writes both the scoped description file and the merged popup filter as UTF-16LE with BOM and CRLF. Use `$ref:Stats:key` for allocated dead slots. Explicit `variants` and `languages` accept lists of rules with `condition`, `text` and `handlers`. Each condition needs one token per stat, for example `1|# #`.

Use `nativemods rebuild-cache --root <localExileDir>` (or `--check` / `--server-export-dir <dir>` / `--json`) to build or verify `Client/Mods/.merged-cache/` directly through LECE. Launchers such as Waypoint invoke LECE's `LocalExile.Client.Waypoint.LeceCacheBridge.InvokeJson(...)` directly from `Client/nativemods-host/` instead of vendoring DAT merger code.

### Action aliases and client prediction

C ABI 0.10.0+ (current: 0.12.0) adds action slots 224–232 and preserves slots 0–223. Deploy the matching host and shim together. The SDK stays on its 1.x version line. Mods can use `IActionRegistry` and `IActionPresentationService` through `IClientContext.Actions` and `IClientContext.ActionPresentation` without requesting raw access.

Pair every new `ActionTypes.Id` with an `actionAliases` declaration. This example reuses Burning Arrow's native factory and gives the appended row the symbolic key `arrow`.

```json
{
  "modId": "ember",
  "actionAliases": [
    { "newActionId": "Pr3Arrow", "baseActionId": "BurningArrow", "mode": "Both" }
  ],
  "tables": {
    "ActionTypes": {
      "append": [
        { "key": "arrow", "fields": { "Id": "Pr3Arrow" } }
      ]
    },
    "ActiveSkills": {
      "append": [
        {
          "key": "ember",
          "cloneFromId": "burning_arrow",
          "fields": { "Id": "ember_arrow", "ActionType": "$ref:ActionTypes:arrow" }
        }
      ]
    }
  }
}
```

Declare the patch in `nativeClient.datPatches`. You can also put the same `actionAliases` array under `nativeClient` in the mod manifest. The host registers aliases before the mod's `Load` method and disposes registrations in reverse order on unload. A runtime-only alias can use `context.Actions.RegisterAlias("ModArrow", "BurningArrow")`. Offline validation still requires a declaration to authorize a DAT append.

IDs are case-sensitive printable ASCII strings without spaces, up to 255 bytes. Use a stock factory or an earlier compatible alias as the base. `Both` is the default, and `Ranged0` or `Ranged1` restricts factory lookup to one branch. The merger computes the exact `Hash16ActionFold(Id)` and rejects zero, stock overrides and sibling collisions. Leave `HASH16` out of the patch. Use `QueryAction` or `ListRegisteredActionHashes` to inspect factory availability. On 3.29.3c these queries use the embedded stock catalog. Live alias registration, adapters and presentation overrides remain disabled until the factory map and hook sites are verified.

When the server sends the custom projectile, suppress the client's predicted primary emission for the skill. This leaves the server-spawned projectile visible. For example, in `Load(IClientContext context)` with the `LocalExile.Client.Sdk.Engine` namespace imported, use the following calls.

```csharp
context.ActionPresentation.SuppressClientPredictedProjectile("ember_arrow");
context.Actions.RegisterAdapter("Pr3Arrow", e =>
{
    if (e.Phase == ActionLifecyclePhase.EmitPrimary)
        context.Logger.Info("Ember Arrow reached primary emission");
});
```

For client prediction with a custom visual, use `OverrideProjectileRow("ember_arrow", rowIndex, artVariationIndex: 2)` with the merged `Projectiles` row index. An out-of-range row or unresolved variant keeps the stock selection. To change only the art index, use `SetProjectilePolicy("ember_arrow", new(ProjectilePolicyMode.OverrideArtVariation, ArtVariationIndex: 2))`. Exact skill IDs take precedence over action IDs. The latest registration for a given ID wins until disposed.

`SetAnimationOverride("ember_arrow", new(AnimationName: "SpellProjectile", SpeedMultiplier: 1.2f))` selects a stock Animation name. Numeric IDs range from 0 through 178. Playback scaling applies to the verified arrow animation timing calls. A fallback is an Animation row index used when the stock weapon selection returns no animation. These settings affect client presentation. Server gameplay still needs its own implementation.

`context.Actions.GetDiagnostics()` reports active handles, lifecycle calls, suppressed emissions and override counts. The hook mask uses bits 0–1 for lookup and preload, 2–4 for projectile selection, 5 for primary emission, 6 for animation selection, 7–8 for art, 9 for factory branch lookup and 10–11 for animation duration and rate. The simulator reports zero installed hooks.

### New NPC Voice Lines (`voiceLines`)

A `.datpatch.json` can list `voiceLines`: new lines for existing NPCs, each with its own `.ogg`. At merge time (`nativemods merge`, `nativemods deploy`, the Waypoint installer) every entry becomes an `NPCTextAudio` append. The new row is cloned from a stock line of the same NPC whose file uses the same FMOD event, so it gets that NPC's portrait, flags and timings; `Characters` and `Cooldown` are cleared so the new line is not limited to one class or tied to a stock cooldown. `Id` is also the row-map key. Only existing NPCs and their stock lines count; an NPC a mod adds cannot have voice lines yet.

```json
{
  "schemaVersion": 1,
  "modId": "voice-lines-example",
  "voiceLines": [
    {
      "id": "VoiceLinesExample_NessaGreeting",
      "npc": "Metadata/NPC/Act1/Nessa",
      "text": "[Voice lines example] A new line for Nessa.",
      "file": "Audio/Dialogue/NPC/Nessa/Mods/voice-lines-example/Greeting.ogg"
    }
  ]
}
```

- **Where the file goes:** the client plays a dialogue file through the FMOD event of its folder (`Audio/Dialogue/NPC/<Name>/...` plays through `event:/dialogue/npc/<name>`). New FMOD events cannot be added without new banks. So the file must sit in a folder whose event some stock line of the same NPC already uses. The merge rejects any other folder and names the folder the NPC uses. Ship the `.ogg` as an overlay under a `Mods/<id>/` subfolder of that folder. Subfolders only work for `Audio/Dialogue/NPC/<Name>/` and `Audio/Dialogue/Character/<Name>/`, where the event depends on `<Name>` alone; for any other folder (for example `NPC/BetrayalLeague/<Name>/` or `Audio/Dialogue/<Other>/`) the whole folder decides the event, so the file has to sit directly in the NPC's stock folder (and, not being under `Mods/<id>/`, be listed in `nativeClient.replaces`, or the package fails `PAY003`).
- **Checks:** `nativemods validate` (`DAT032`) needs `id`, `npc` and `file`, a plain relative `.ogg` path under `Audio/Dialogue/` (no `..`, no drive) and ids not reused inside the same patch. At merge time `id` must also be new (no stock `NPCTextAudio` Id, no other mod's key), `npc` must be an `NPCs` Id, and the folder rule above must hold. Whether the `.ogg` really ships in the mod's overlays is not checked.
- **Playing it:** the server sends S→C `0x01c7` (TextAudio: object id, `NPCs` row, `NPCTextAudio` row, delay) with the row from `content-row-map.json` (`ServerContentRowMap.RequireRowIndex("NPCTextAudio", id)`). The client plays the line through the NPC's dialogue FMOD event. This was checked with an FMOD trace; whether the text shows on screen was not checked.
- Example: [`examples/DualMod.VoiceLines/`](../../examples/DualMod.VoiceLines/).

### Multi-Mod Sprite Sheet Merger (`spritePatches`) & Structural Text Patcher (`textPatches`) (`1.6.0`)

- **`SpriteSheetMerger` (`nativeClient.spritePatches`):** Declaratively appends mod `.dds` sprite definitions into `.merged-cache/art/uiimages1.txt` with strict **No-BOM UTF-16LE CRLF** validation and duplicate-name collision detection (`CNF011`). Requires the stock `art/uiimages1.txt` base file (never wipes stock UI sprites if the stock directory is omitted).
  Only Waypoint applies `spritePatches`: a mod copied into `Client/Mods/` by hand (or one left out when the cache was last built) gets no sprites, and the game shows those pictures blank. The host logs a `WARN` at mod load naming up to five declared sprites that are in none of the `art/uiimages1.txt` copies the game reads at startup (stock, `files/` and `client/` of each `Client/Mods/<dir>`, `.merged-cache`, `LECE_MERGED_CACHE_DIR`, `LECE_OVERLAY_DIR`), so install or re-install such a mod with Waypoint, then restart the game.
- **`TextAssetPatcher` (`nativeClient.textPatches`):** Applies anchor-based structural edits (`InsertBefore`, `InsertAfter`, `Replace`, `ReplaceBlock`, `MergeBlock`, `Delete`, `AppendToList`) to stock `.ui`, `.ot`, `.ao` and `.act` files into `.merged-cache/`, validating virtual path traversal safety (`TXT003`), `{}` / `begin..end` structural balance (skipping `//` and `/* */` comments and strings), and exact PoE text encodings (12 BOM+CRLF vs. 3+1 No-BOM+CRLF).
- **Adding clips to an animation pool (`AppendToList`):** an `.act` maps each action to a pool of clips, `Melee = "attack1, attack2" ;`, and the game picks one per action (options such as `:weight=70` or `:attack_time=0.55` follow a clip). `appendToList` adds items to one such list without rewriting the line, so several mods can add to the same pool: `anchor` is the key, `content` the items (comma-separated, kept as written). Items already in the list are skipped, which leaves mods that add the same clip with one copy. The key must start its line (`OffMelee` is not `Melee`); `occurrence` picks a later assignment of the same key, as in player `.act` files that repeat keys inside conditions. Aliases (`Puncture = "@Melee";`) and `"delete"` are refused: add to the key they refer to. A key the file lacks is a new line in the `animated_object` block, which `mergeBlock` already adds. It works on any `Key = "a, b"` list.

  ```json
  {
    "schemaVersion": 1,
    "modId": "skeleton-taunts",
    "targetPath": "Metadata/Monsters/SkeletonSoldier/skeletonsoldier2.act",
    "operations": [
      { "kind": "appendToList", "anchor": "Melee", "content": "zz_overhead:weight=2" },
      { "kind": "mergeBlock", "anchor": "animated_object", "content": "\tTaunt2 = \"zz_taunt\";" }
    ]
  }
  ```

  The clip must exist in the rig's `.ast`/`.amd`. The server picks the same clip only when it has the same pool: a server that times monster hits from its own copy of the stock pools needs the mod's pool too, or it keeps the stock clip's timing.

### Unified Game Archive Reader (`IGameArchiveReader`, `GgpkReader` & `Bundles2Reader`) (`1.6.0`)

Open either a loose `Bundles2/` client directory **or** a standalone `Content.ggpk` archive through one thread-safe interface (`GameArchiveReader.Open`), with bounded LRU bundle/chunk caching and `ListPaths(prefix)` enumeration:

```csharp
using LocalExile.Client.AssetPipeline.Dat64;

// Opens Bundles2/ directory OR standalone Content.ggpk (including embedded Bundles2/_.index.bin):
using IGameArchiveReader archive = GameArchiveReader.Open("/path/to/LocalExile/Client");
IReadOnlyList<string> uiFiles = archive.ListPaths("Metadata/UI/InGameState/");
byte[]? escapeUi = archive.ReadFile("Metadata/UI/InGameState/EscapeMenu.ui");
```

### Reference Showcase: `examples/DualMod.ContentPackDemo/`

`ModAlpha.AetherRelics` (`aether-relics`) and `ModBeta.StackMastery` (`stack-mastery`) both patch `ItemVisualIdentity`, `BaseItemTypes`, `CurrencyItems`, `Mods`, and dead `Stats` slots with zero conflicts, raising `CurrencyRemoveMod` `StackSize` to `65535` and emitting order-independent `content-row-map.json` SHA-256 digests:

```bash
# 1. Validate both mods together (checks schema, closed tables, row 464, $ref, and cross-mod conflicts)
dotnet run --project src/LocalExile.Client.Cli -- validate \
  examples/DualMod.ContentPackDemo/ModAlpha.AetherRelics \
  --against examples/DualMod.ContentPackDemo/ModBeta.StackMastery

# 2. Merge into deterministic .merged-cache/ + content-row-map.json against stock 3.29.3d Bundles2
dotnet run --project src/LocalExile.Client.Cli -- merge \
  --stock /path/to/LocalExile/Client \
  --out ./Client/Mods/.merged-cache \
  examples/DualMod.ContentPackDemo/ModAlpha.AetherRelics \
  examples/DualMod.ContentPackDemo/ModBeta.StackMastery
```

### Runtime Row-Map Resolution (`IContentRegistry` & `ServerContentRowMap`)

- **Client side (`LocalExile.Client.Sdk`):** `ClientHostRuntime` mounts `.merged-cache/` at host startup and exposes `context.Game.Content.RowMap`, `context.Game.Content.ContentRowMapDigest`, and `context.Game.Content.TryResolveRow(table, key, out ContentRowEntry? entry)`.
- **Server side (`LocalExile.Client.ServerBridge`):** Call `ServerContentRowMap.TryLoadAndBind(bridge, mergedCacheDir)` to resolve `(table, entryKey) -> { RowIndex, Hash32, Hash16, StockId }` and verify every client's `ClientHandshake.ContentRowMapDigest` automatically (emitting `ClientBridgeHost.ContentRowMapDigestMismatch` on drift).
- **Waypoint installer (`LocalExile.Client.Waypoint`):** `WaypointModInstaller.Install` / `Uninstall` automatically builds, rebuilds, and cleans up `Client/Mods/.merged-cache/` whenever installed mods declare `nativeClient.datPatches`, recording `DeploymentLedger.MergedCacheDigest`.

### Re-skinning a Monster: `examples/MonsterReskin.CheckerCorpse/`

A new monster that keeps a stock monster's rig, mesh and animations but has its own texture is one appended `MonsterVarieties` row plus loose files:

- The `.datpatch.json` appends a row with `cloneFromId` = the stock variety and a new `Id`, `Name` and `AOFiles` (a new `.ao` under the mod's `Mods/<id>/` folder).
- The new `.ao` `extends` the stock `.ao`. Skins **add up** through `.ao` inheritance, so its `SkinMesh` first drops the stock skin with `remove_skin = "<stock .sm>"` and then adds its own with `skin = "<new .sm>"` (the game's own variants do the same). Only `skin` would draw both bodies. To change one shape's material and keep the rest, write `<ShapeName> = "<material>.mat:0"` inside `SkinMesh` instead.
- The new `.sm` points at the stock `.smd` and a new `.mat`; the `.mat` names the new `.dds` (from `convert-dds`).
- To add a sound to a stock clip, give the new `.ao` a `SoundEvents` block in `client { }`; its events add to the stock ones. The sound must be one the game already has (copy the name from a stock `.ao`): sound effects live in the FMOD banks, so a new name, or a mod `.ogg`, named in `SoundEvents` is silent (a mod `.ogg` plays through `IAudioService`, see above). See the example's README, "Adding a sound".

The server must know the row too, since it sends a monster's row index and HASH16. The example's `server/checker-corpse/` script for a LocalExile server reads both from `content-row-map.json` and registers a copy of the stock variety, so `/spawn_mob CheckerCorpse` spawns it. See the example's README.

### Mod Areas (`WorldAreas`, `Maps`, `AtlasNode`)

A mod can add a new area that reuses an existing area's tileset, topology and level generation, under its own `Id` and name:

```json
{
  "schemaVersion": 1,
  "modId": "lece-beach",
  "tables": {
    "WorldAreas": {
      "append": [
        { "key": "lece_beach", "cloneFromId": "MapWorldsBeach", "fields": { "Id": "MapLeceBeach", "Name": "Lece Beach" } }
      ]
    }
  }
}
```

- The appended row gets its own copy of every typed array (`LoadingScreens`, `Topologies`, `Bosses`, `Tags`, ...); untyped `array` columns are cleared (`WorldAreas` has one, its last column, empty in every 3.29.3d row). The 3.29.3d client crashes on area entry when a new `WorldAreas` row shares a `string[]` with another row, so `VerifyNoPointerArrayAliasing` checks every array type on appended rows, not only `foreignrow[]`/`row[]`.
- A clone keeps the template's links to other rows: `WorldAreas.Connections_WorldAreasKeys` (one way: neighbours don't link back), `Maps` `Shaped_Base_MapsKey` / `UpgradedFrom_MapsKey` / `MapsKey2` / `MapsKey3`, and `AtlasNode` `Connections`, `Area2`, `StartingNode`, `VoidstoneSlot`. Override the ones your area should not share.
- `HASH16` is allocated collision-free and written to `content-row-map.json` (`rowIndex`, `hash16`). This is the hash the server sends for the area, so the server must load the **same merged `WorldAreas` row** (same row index, `HASH16` and level generation fields); otherwise the client refuses the area (`Instance sent world area that does not exist with hash`).
- `content-row-map.json` also carries `areaRowsDigest`, and the client sends it in `ClientHandshake.AreaRowsDigest`: a SHA-256 over the appended `WorldAreas` rows only, so a server can tell a client whose areas differ from one whose other mod content differs. One line per row in row order, `rowIndex\tId\tHASH16\tcopyOf\toverrides\n`, where `copyOf` is the cloned stock row's `Id` lower-cased (empty without a clone) and `overrides` are the changed columns other than `Id`, `Name` and `HASH16`, written as `name=value` joined by `;`, names lower-cased and sorted. Each value is the one written to the row, by column type: `true`/`false`, integers in decimal, f32 and f64 in their shortest round-trip form, strings JSON-quoted (so `0` and `false`, or `"0x44"` and `68`, give the same text); row references use resolved indices and arrays use compact JSON of the final values. A column that a `modify` changed on the stock row an area is cloned from counts as an override of the area too (the append's own value wins), and `arrayOps` contribute the resulting array. This covers the selected `TopologiesKeys` indices. To verify the referenced rows or external assets, check their content separately. `AreaRowsDigest.CanonicalText` builds it. Set `ClientBridgeOptions.ExpectedAreaRowsDigest` or `LiteBridgeOptions.ExpectedAreaRowsDigest` to advertise the server digest. The full bridge also picks it up from a bound content row map. The client logs whether the two match. The server decides whether to admit the player.
- World area `Id` and `copyOf` values cannot contain control characters or unpaired UTF-16 surrogates. If the merged cache has appended `WorldAreas` rows but no area digest, or if its digest is malformed, the client logs a warning and omits the digest. For a deployment-managed cache, reinstall an installed mod with `nativemods deploy "<mod folder>" --target "<LocalExile folder>" --stock "<client folder>"`. Redeploy resets that mod's enabled state to its package default; record your current choice and restore it before restarting the server. Add `--allow-raw-access` only if you explicitly approve the package's RawAccess request. For a standalone cache, run `nativemods merge --stock "<stock folder>" --out "<new cache folder>" <original patch inputs>` with the full original patch set. Switch to the new cache after the merge succeeds, then restart the client.
- The cache also records `areaTableBinding`, a checksum of the lowercase area digest, a newline, and the lowercase `WorldAreas` table SHA-256. A cache without a matching binding needs a rebuild. The client omits the area digest if the startup or current effective table differs from the verified cache table, or if the client's file hooks and path-hash lookup are not all armed. Startup snapshots are limited to 16 MiB per `WorldAreas` table and 64 MiB across roots. A merged `WorldAreas` table that exceeds these limits, is missing or cannot be read when the client starts (for example while an installer or a virus scanner holds it) is not used for that session: restart the client. Remove competing `WorldAreas.datc64` overlays before restarting. Build standalone caches in a separate output folder and switch caches with the client stopped. Waypoint serializes install, uninstall, and rebuild for the same deployment root and, if publication fails, retains the previous merged cache and restores the mod's files and enabled state. If any remaining mod uses animation patches, a failed cache rebuild rolls back the uninstall. Otherwise, uninstall clears the cache when the last patch is removed. It also removes the mod when a remaining mod's DAT patch is missing or invalid, or when the remaining mods no longer merge: the merged cache is then removed and the result message gives the cause; repair or remove the mod at fault and rebuild.
- Append area rows with `cloneFromId` / `cloneFromRow`; a blank row (no clone source) has no tileset, topology or level and is not verified in the client. `Maps` has no string `Id`: clone it with `cloneFromRow`.
- `Maps` and `AtlasNode` rows can point at the new area with `"$ref:WorldAreas:<key>"`. `Maps.BaseItemTypesKey` is unique, so a map row needs its own base item. Atlas placement and unlocks also need server support.

### Mod Ascendancies (`Ascendancy`)

A mod can add an ascendancy that belongs to no class, for example for a separate passive tree that the client draws with an ascendancy background. The new row is detached: it has no class, so it never appears among a class's Labyrinth choices.

```json
{
  "schemaVersion": 1,
  "modId": "my-ascendancy",
  "tables": {
    "Ascendancy": {
      "append": [
        { "key": "MyAsc_Wanderer", "cloneFromId": "Elementalist", "fields": { "Name": "Wanderer", "FlavourText": "", "BackgroundImage": "Art/2DArt/UIImages/InGame/Classes/Int/Elementalist/PassiveSkillScreenBackground" } }
      ]
    }
  }
}
```

The validators and the merger reject violations of these rules with `DAT037`:

- `Ascendancy` is append-only; a `modify` entry is rejected, so stock ascendancies keep their class and slot.
- Clone a stock ascendancy with `cloneFromId` or `cloneFromRow`; only such clones were verified in the 3.29.3d client. Columns the append does not set keep the template's values, including `CoordinateRect`, `PassiveTreeImage`, `OGGFile` and `LeagueIcon`.
- `Character` stays `null` and `ClassNo` stays `0`; the merger writes both over the clone. Any other value is rejected because a class reference or slot adds the row to that class's Labyrinth choices.
- `Disabled` stays `false`; the merger writes it over the clone, and `true` is rejected, because the host does not open the choice window while an Atlas ascendancy row is disabled.
- `Id` equals the entry key (omit it or repeat the key). Refer to the new row with `"$ref:Ascendancy:<key>"` and to stock rows with `"$lookup:Ascendancy:<Id>"`, never with a row index. An `Id` already used by a stock row or another mod is rejected (case-insensitive).
- `Name` and `BackgroundImage` must not be empty. Unless the append sets them, `LeagueName`, `LeagueFlavourText`, `LeagueBackgroundImage` and `LeaguePassiveTreeImage` copy `Name`, `FlavourText`, `BackgroundImage` and `PassiveTreeImage`; the template's values belong to its alternate-league ascendancy.
- New rows follow the stock rows in mod order (dependencies first, then mod ID) and in file order within a mod. The table holds at most 255 rows because the server's `0x39` reply carries the row index in one byte. `content-row-map.json` lists each new row's index for the server.
- The localized variants (`Data/Ascendancy.datcl64` and `Data/<language>/Ascendancy.*`) get the new rows with the English text.

`PassiveSkills` is a [node table](#node-tables). It reaches the runtime cache only as [Atlas ascendancy nodes](#atlas-ascendancy-nodes-passiveskills) of such a row.

### Atlas ascendancy nodes (`PassiveSkills`)

A mod ascendancy can have its own nodes in the Atlas tree. Append them to `PassiveSkills` and ship the matching Atlas graph as a whole-file replacement of `Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg` (`replaces`); LECE does not merge `.psg` files.

```json
"PassiveSkills": {
  "append": [
    { "key": "MyAsc_Wanderer_Start", "cloneFromId": "atlas_map_tier_1_3", "fields": { "Name": "Wanderer", "PassiveSkillGraphId": 45960, "AscendancyKey": "$ref:Ascendancy:MyAsc_Wanderer", "IsAscendancyStartingNode": true, "Stats": [] } },
    { "key": "MyAsc_Wanderer_A1", "cloneFromId": "atlas_map_tier_1_3", "fields": { "Name": "First Step", "PassiveSkillGraphId": 45961, "AscendancyKey": "$ref:Ascendancy:MyAsc_Wanderer", "FlavourText": "Node text", "Stats": [] } }
  ]
}
```

A `PassiveSkills` patch follows these rules as soon as one appended row sets `AscendancyKey` to `$ref:Ascendancy:<key>`. Other `PassiveSkills` patches stay offline-only. The validators and the merger reject violations with `DAT038`:

- The patch only appends; a `modify` entry is rejected. Every row sets `AscendancyKey` to `"$ref:Ascendancy:<key>"` of an `Ascendancy` row appended by the same mod or by a mod it depends on, directly or indirectly. Stock ascendancies cannot be referenced.
- Clone a stock Atlas node with `cloneFromId` or `cloneFromRow`. The merged row keeps `SkillType` 1 (Atlas).
- A patch can set only `Id`, `Name`, `Icon_DDSFile`, `FlavourText`, `PassiveSkillGraphId`, `AscendancyKey`, `IsAscendancyStartingNode`, `IsNotable`, `SkillType` (1), `SoundEffect`, `ReminderStrings`, the stat columns (`Stats`, `Stat1Value`–`Stat5Value`) and their hardmode variants (`NameHardmode`, `HasHardmodeAlternate`, `StatsHardmode`, `Stat1ValueHardmode`–`Stat5ValueHardmode`). Every other column must stay false, 0, `null` or empty in the merged row, whether the patch or the clone fills it. This excludes keystones, jewel sockets, masteries, Atlas groups and wormholes, buffs, granted skills, skill points, classes, cluster and anointment data. Stats only change the tooltip; the server applies the node's effect.
- `Id` equals the entry key (omit it or repeat the key) and must not be used by a stock row or another mod.
- `PassiveSkillGraphId` is required, from 1 to 65534 (the client reads 65535 as "no node") and unique across the stock trees and all mods. It must match the node in the shipped `.psg`. LECE checks only for collisions and does not reserve ranges. Keep a mod's graph ids stable across versions, because players' Atlas allocations store them.
- Each ascendancy has exactly one row with `IsAscendancyStartingNode` and at most 128 rows. The largest 3.29.3d ascendancy has 104.
- New rows follow the stock rows in mod order (dependencies first, then mod ID), and in file order within a mod. The localized variants get the new rows with the English text, as for `Ascendancy`.

Waypoint installs such a patch and publishes the merged table to the runtime `.merged-cache` with the other rows of `content-row-map.json`. The server then needs the mod to join. The node layout and the wheels are verified on 3.29.3d only, and the merge does not check the client build, so do not ship such a patch for 3.29.3c. If another mod's `PassiveSkills` patch in the same merge is offline-only, the whole merge stays offline.

### Atlas ascendancy frames (`PassiveSkillTreeUIArtAscendancy`)

This table holds the start node art and node frames of an ascendancy wheel. The client draws every ascendancy with the stock `Default` row. For an ascendancy registered with `IAtlasAscendancyService`, the host uses the row whose `Id` equals the `AscendancyId` instead, both on the Atlas and in the ascendancy chooser. Without such a row it keeps `Default` and logs that once per ascendancy.

```json
"PassiveSkillTreeUIArtAscendancy": {
  "append": [
    { "key": "MyAsc_Wanderer", "cloneFromId": "Default", "fields": { "StartNode": "Art/2DArt/UIImages/InGame/MyAsc/Start", "NotableFrameNormal": "Art/2DArt/UIImages/InGame/MyAsc/NotableNormal" } }
  ]
}
```

The columns are `Id`, `StartNode`, then `Normal`, `CanAllocate`, `Active` and `Mask` for `PassiveFrame`, `NotableFrame` and `SocketFrame`. `StartNode` and the frames are sprite names (ship new ones with `spritePatches`); the masks are `.dds` paths.

The validators and the merger reject violations of these rules with `DAT039`:

- The table is append-only; a `modify` entry is rejected, so stock ascendancies keep their art.
- Clone a stock row with `cloneFromId` or `cloneFromRow`. Columns the append does not set keep the template's values.
- `Id` equals the entry key (omit it or repeat the key) and must not be used by a stock row or another mod. Use the ascendancy's `Id` as the key.
- `StartNode` and the three passive and notable frames must not be empty. Masks and socket columns may be empty, as they are in `Default`.
- The localized variants get the new rows with the English values.

### Node tables

Node DAT patches are offline-only, except [Atlas ascendancy nodes](#atlas-ascendancy-nodes-passiveskills). Use `nativemods merge --stock <stock> --out <new-directory> <patch>` or AssetPipeline's `merge-dat-patches` to validate against stock and write the offline output. Use a new or empty standalone output directory. Each DAT patch file, including packaged and installed patches, must be at most 16 MiB and contain valid UTF-8 or BOM-marked UTF-16 or UTF-32. Edit each column of a stock node row at most once per merge; combine its array changes in a single `arrayOps` entry. Custom schemas may add lookup tables; the bundled node layouts must be preserved. The output is marked as offline and is not a runtime cache. The ClientExtender Waypoint library and `nativemods deploy` reject these declarations, and packages that ship a raw `.datc64` or `.datcl64` for a node table or one of its reference tables (`DAT033`), before installation; their deployable set still contains 92 appendable tables, plus `PassiveSkills` for Atlas ascendancy nodes.

`append` accepts `PassiveSkills`, `PassiveSkillMasteryGroups`, `PassiveSkillMasteryEffects`, `PassiveSkillOverrides`, `PassiveSkillTattoos`, `AlternatePassiveSkills`, `PassiveTreeExpansionSkills`, `MapDeviceRecipes`, `MapPins`, `MapConnections`, `PassiveJewelSlots`, `MemoryLineType`, `DelveRooms`, `LabyrinthSection`, `LabyrinthSectionLayout`, `PantheonPanelLayout`, `VillageShippingPorts`, `DeepwaterRooms`, `SanctumRoomTypes`, `SanctumRooms`, `IncursionRooms` and `DelveFeatures`. Use `$ref` for links between appended rows, such as a mastery group and its effects. Integer row references must point at stock rows of a known target table. Preserve `PassiveSkills.SkillType` and `AlternatePassiveSkills.PassiveType` by cloning: their engine enum values are not validated as row indices. Use `null` for an absent reference where the game permits it. A `MapConnections` row needs two map-pin references; cloning a row with a populated opaque array is rejected.

Use 3.29.3d stock data for these layouts; other builds have not been qualified for offline node merging. An appended `PassiveSkills` row needs an explicit, unused nonzero `PassiveSkillGraphId`. For a static character or Atlas tree, this ID must match its separately supplied `.psg` entry. Expansion rows also depend on the appropriate table-driven cluster behavior and server support. Graph-enabled multiplayer is outside this offline workflow; the content row-map digest does not verify the mounted graph or jewel-distance data.

Named `$lookup` requires a schema for the target table. The bundled schema cannot look up names in `QuestFlags`, `PassiveSkillTattooTargetSets`, or `GrantedEffectsPerLevel`. Clone a row with a suitable stock link, use a verified stock row index, or supply a custom schema via `--schema`.

### Mod Layouts (`Topologies`)

A mod area can use a layout of its own: its own `.dgr` graph, the `.tsi` tile set the graph names, `.arm` rooms and tiles, all served as new paths from the mod's `files/` folder. Append a `Topologies` row for the graph and point the area at it:

```json
{
  "schemaVersion": 1,
  "modId": "lece-room",
  "tables": {
    "Topologies": { "append": [ { "key": "lece_room", "cloneFromId": "HideoutBlankBlack",
                                  "fields": { "Id": "LeceRoom", "DGRFile": "Metadata/Terrain/Mods/LeceRoom/graphs/room.dgr" } } ] },
    "WorldAreas": { "append": [ { "key": "lece_room_area", "cloneFromId": "HideoutBlankBlack",
                                  "fields": { "Id": "LeceRoom", "Name": "Lece Room", "IsHideout": false,
                                              "EnvironmentsKey": 996,
                                              "TopologiesKeys": [ "$ref:Topologies:lece_room" ] } } ] }
  }
}
```

- `Topologies` is 48 bytes a row: `Id`, `DGRFile`, three `i32`, `Orientations` (`i32[]`) and `Variant`. The level generator picks one of the area's topologies by `Variant` (60 for most areas), then an orientation from `Orientations`. Clone a topology whose `Orientations` and `Variant` suit your graph.
- The `.dgr` names its tile set (`MasterFile`, a `.tsi`); leave `WorldAreas.TSIFile` as the clone has it (empty for `HideoutBlankBlack`).
- `IsHideout: false` turns the level randomness back on (hideouts always pick the first fill tile). `EnvironmentsKey` picks the lighting: `HideoutBlankBlack`'s environment has no directional light, so raised surfaces render near black; 996 (`HideoutBlankGrass`, a 3.29.3d `Environments` row index; that table has no schema here, so `$lookup` cannot name it) lights them.
- The server must generate the same layout: it needs the same files and the same `Topologies` and `WorldAreas` values, or the client and server tile hashes differ.

### Minimap Pictures for New Tiles (`build-minimap`, `.mtp`)

The minimap draws two layers: the walkable area (`minimap_walkability_alpha` in the game's config `.ini`) and a picture of each tile (`minimap_geometry_alpha`). The pictures come from one **tile pack** per tile directory: `Minimap/<directory>.mtp`, named after the `.tdt` directory in lower case with `/` turned into `_` (`Metadata/Terrain/Mods/MyRoom/tiles/a.tdt` -> `Minimap/metadata_terrain_mods_myroom_tiles.mtp`), plus its picture pages `Minimap/<Directory>.dds`, `<Directory>_1.dds`, .... A new tile directory has no pack, so its tiles have no picture (the walkable area still shows). The 3.29.3d client loads a pack that a mod adds for a new directory (checked live on a mod room, magenta pictures on, none off). If `minimap_geometry_alpha=0` in the config, no tile pictures are drawn at all, stock or modded.

`build-minimap` writes the pack and pages from a manifest. Paths are relative to the manifest; each tile gets one picture used for all four rotations, or four (rotation 0, 1, 2, 3):

```json
{ "tiles": [
  { "tdt": "Metadata/Terrain/Mods/MyRoom/tiles/a.tdt", "images": ["minimap/a.png"] },
  { "tdt": "Metadata/Terrain/Mods/MyRoom/tiles/b.tdt", "images": ["b0.png", "b1.png", "b2.png", "b3.png"] }
] }
```

- A picture is the tile seen from the game camera: an isometric diamond **40 px wide per tile of the `.tdt` size** (`size = ceil((x + y) / 2)` in stock packs, so a 1x1 tile is 40 px wide), the ground diamond at the bottom of the picture (32 px high for a 1x1 tile, 16 px per `(x + y)`), and anything taller than the ground above it. On rotation 0, tile `+x` runs up-right on the screen and `+y` up-left. Which way rotations 1-3 turn the picture was not checked; a tile placed only at rotation 0 needs only that one.
- The command checks that each width is a multiple of 40 and each height at most 4094, that a tile has 1 or 4 pictures and that no `.tdt` is listed twice. It packs the pictures of each directory into power-of-two pages of at most 4096x4096 with a clear 1 px border, starts a new page when one is full, and writes them BC3 sRGB without mipmaps like the stock pages.
- Put the output in the mod's `client` folder. `LocalExile.Client.AssetPipeline.Minimap.MinimapTilePack` reads and writes `.mtp` files (all 896 stock packs of 3.29.3d write back byte-identical; set `LECE_STOCK_MINIMAP` to an extracted stock `Minimap` folder to run that check in the tests), and `MinimapAtlasBuilder` packs pictures without writing files.
- LECE does not draw the pictures: render each tile from your own tile geometry or paint them.

---

## 4. `.datc64` Hashing, Low-Level `Dat64TablePatcher` & `foreignrow[]` Deep-Copy Rule

Path of Exile 3.29 computes `HASH32` (and `S→C 0x02bb` `ObjectTypeHash`) via **32-bit MurmurHash2 (seed `0`) over narrow UTF-8/ASCII bytes** (`Game.exe 0x140df6e10`), and `Pet.HASH16` via XOR fold `((hash32 >> 16) ^ (hash32 & 0xFFFF))`:

```csharp
// Identical results from PoeContentHash (ServerBridge) and PoeHashing (AssetPipeline.Dat64):
uint mtxHash32   = PoeContentHash.MurmurHash2("Metadata/Items/Pets/Mods/MaxwellPet");   // 0xA1EB592E
uint petHash32   = PoeContentHash.MurmurHash2("Metadata/Pet/Mods/Maxwell/MaxwellPet");  // 0x1F3AB11A
ushort petHash16 = PoeContentHash.FoldHash16(petHash32);                                 // 0xAE20
```

### Generic `Dat64TablePatcher`

See [Capabilities & Limits](capabilities-and-limits.md#what-you-can-do-vs-what-you-cannot-do) for appendable tables and the closed `ItemClasses` and `Stats` registries.

> **Critical `foreignrow[]` Deep-Copy Rule:** PoE resolves `foreignrow[]` entries in-place inside the variable-data section. **Never** leave a cloned row pointing at the template row's `foreignrow[]` variable-section offset (causes a `+0x129838` crash on town entry). Always use `DatPatchMerger` (`CloneRowDeep`) or deep-copy/clear every `foreignrow[]` array column via `SetForeignRowArray(...)`.

```csharp
using LocalExile.Client.AssetPipeline.Dat64;

Dat64Table table = Dat64Table.Parse(stockTableBytes);
var patcher = new Dat64TablePatcher(table);

byte[] row = patcher.CloneRow(templateRowIndex: 0);
patcher.SetString(row, columnOffset: 0, "Metadata/MiscellaneousObjects/Mods/MyMod/Thing");
Dat64TablePatcher.WriteUInt32(row, columnOffset: 8, PoeHashing.Hash32("Metadata/MiscellaneousObjects/Mods/MyMod/Thing"));
Dat64TablePatcher.WriteForeignRow(row, columnOffset: 16, targetRowIndex: 42UL);
patcher.SetInt32Array(row, columnOffset: 32, [18, 19]);

int newRowIndex = patcher.AppendRow(row);
byte[] outputBytes = patcher.BuildAndVerify().Serialize();
```

---

## 5. Brand-New Pet MTXs (Cosmetics `K` Menu Integration)

Appends **1 row** to each of 3 tables (`MtxTypes` `8557`, `MtxTypeGameSpecific` `7849`, `Pet` `516`) with zero `BaseItemTypes` edits:

| Table (3.29.3d) | Stride | Stock Rows | Critical Columns |
|---|---:|---:|---|
| `Data/MtxTypes.datc64` | `180 B` | `8557` | `Id` `@0`, `HASH32` `@8`, `Name` `@12`, `Description1` `@28`, unique `__col18` `@137` (clone `Kiwi1` row `5730`) |
| `Data/MtxTypeGameSpecific.datc64` | `68 B` | `7849` | `Type` `@0` → new `MtxTypes` row, **`HASH32` `@16` == `MtxTypes.HASH32`**, `DDSFile` `@20`, `Category` `@28` = `14`, `__col4` `@32` = `[15]`, `__col6` `@52` = `[18, 19]` (Pet Slots 1 & 2) |
| `Data/Pet.datc64` | `138 B` | `516` | `Id` `@0` = **singular** `Metadata/Pet/Mods/...` (no `.ot`), `MtxTypeGameSpecificKey` `@8`, `HASH32` `@24`, `HASH16` `@28`; deep-copy `__col7` `@36` & `Skills` `@68` |

```csharp
// Asset pipeline (reads stock .datc64 read-only from Client/Bundles2/ & verifies non-aliasing):
using Bundles2Reader bundles = Bundles2Reader.Open("/path/to/LocalExile/Client");
PatchedPetMtxResult patched = MaxwellDatPatcher.AppendPetMtx(
    bundles.ReadFile("Data/MtxTypes.datc64"),
    bundles.ReadFile("Data/MtxTypeGameSpecific.datc64"),
    bundles.ReadFile("Data/Pet.datc64"),
    new PetMtxPatchSpec
    {
        MtxTypeId   = "Metadata/Items/Pets/Mods/MyCustomPet",
        DisplayName = "My Custom Pet",
        Description = "Summons your brand-new custom pet.",
        PetId       = "Metadata/Pet/Mods/MyMod/MyCustomPet",
        IconDdsPath = "Art/2DItems/Pets/Mods/MyMod/MyCustomPet.dds",
    });

// Server-side registration (Cosmetics K menu + 29-byte S->C 0x0204 grant + OnCosmeticChanged):
var myPet = new CustomPetMtxDefinition
{
    MtxTypesRowIndex            = CustomPetMtxDefinition.Stock3293dMtxTypesCount,            // 8557
    MtxTypeGameSpecificRowIndex = CustomPetMtxDefinition.Stock3293dMtxTypeGameSpecificCount, // 7849
    PetRowIndex                 = CustomPetMtxDefinition.Stock3293dPetCount,                 // 516
    MtxTypeId                   = "Metadata/Items/Pets/Mods/MyCustomPet",
    DisplayName                 = "My Custom Pet",
    Description                 = "Summons your brand-new custom pet.",
    PetMetadataPath             = "Metadata/Pet/Mods/MyMod/MyCustomPet",
    IconDdsPath                 = "Art/2DItems/Pets/Mods/MyMod/MyCustomPet.dds",
    AllowedSlots                = [CustomPetMtxDefinition.PetSlot1, CustomPetMtxDefinition.PetSlot2],
};
using var registrar = new LocalExilePetMtxRegistrar();
registrar.Register(myPet);
registrar.ApplyToLiveCatalogs(Game.Mtx, Game.MtxEffects, mod.Log);
byte[] grantPacket = LocalExilePetMtxRegistrar.EncodeRecordUpsertPacket(myPet, justReceived: true);
```

---

## 6. Brand-New Custom Currencies & Natural World Drops (`DualMod.SiphonOrb` `1.0.0`)

Custom currencies append rows across 3 tables (`BaseItemTypes`, `ItemVisualIdentity`, `CurrencyItems`) — zero overlap with Pet MTX tables, and now fully composable with any other content mod via declarative `.datpatch.json` (see `examples/DualMod.SiphonOrb/client/patches/siphon-orb.datpatch.json`):

| Table (3.29.3d) | Stride | Stock Rows | Critical Columns & Invariants |
|---|---:|---:|---|
| `Data/BaseItemTypes.datc64` | `374 B` | `5461` | Unique `Id` `@0`, `HASH32` `@140`, `ItemClassesKey` `@8` = `30` (`StackableCurrency`), `ItemVisualIdentity` `@124`. Deep-copy/clear all 11 `foreignrow[]` array columns. |
| `Data/ItemVisualIdentity.datc64` | `604 B` | `15516` | Unique `Id` `@0`, unique non-zero **`HASH16` `@40`** (indexed directly by `Base::Read` `0x1421ed3ea`), `DDSFile` `@8`, `AOFile` `@16`, `InventorySoundEffect` `@24` = `33`. Clear all 16 array columns. |
| `Data/CurrencyItems.datc64` | `205 B` | `1962` | Unique `BaseItemTypesKey` `@0`, `StackSize` `@16`, `CurrencyUseType` `@20` = `2` (right-click → left-click item), `Action` `@24` = `"remove_random_mod"` (emits `C→S 0x0071`/`0x0072`). |

### Pairing Client Overlays with Server Runtime Catalog & Drop-Pool Overlays (LocalExile Part 2b)

`examples/DualMod.SiphonOrb/Server/SiphonLocalExileEntry.cs` demonstrates the `1.0.0` Part 2b pattern with **zero SQLite mutation and zero private-field reflection**:
1. Register custom base items via **`ItemCatalog.RegisterOverlay`** (`Row: -1` synthetic allocation, `VisualIdentityId`, `CurrencyAction`, `Components: ["Base", "Stack"]`) — visible across Standard, HardMode, and CharacterSaves and preserved across `/reload`.
2. Register natural world drops via **`DropDataProvider.Default.RegisterOverlay`** (`DropPoolCategory.Currency`, configurable `settings.json` weight, `minAreaLevel`/`maxAreaLevel`, `sources` across `MonsterKill`/`Container`/`Strongbox`/`BossBonus`/`MapCurrency`, and `monsterRarity` filters), triggering LocalExile's lock-free lazy `ItemDrops` rebuild automatically.
3. All registrations bind to **`GameEventOwners`** for leak-free mod unload.

> **Fallback / Reflection API:** Mods compiling strictly against `LocalExile.Client.ServerBridge` without direct `GameServer.Gateway` references can register the same Part 2b overlays via `gatewayHost.RegisterCustomBaseItem(...)`, `gatewayHost.RegisterCustomUnique(...)`, and `gatewayHost.RegisterDropPoolEntry(...)`, or via `LocalExileCurrencyRegistrar.ApplyToLiveCatalog(...)` (which automatically uses Part 2b `ItemCatalog.Register`/`RegisterVisual` when available). See [ServerBridge Guide](server-bridge.md#6-content-row-map-handshake-digest-and-localexile-part-2b-overlays-100).

---

## 7. Validation, Compressed `NMB1` Bundling & Waypoint Packaging (`1.6.0`)

Before shipping any mod, run `nativemods validate` / `nativemods pack` / `nativemods deploy` (or `DualModPackageValidator`, `UiLayoutLinter`, and `ModBundlePacker`). Starting in **`1.6.0`**:
- **`ModBundlePacker` Compression Modes (`BundleCompressionMode`):** Supports `Stored` (`0xCC 0x06`, default), `Deflate` (`0xCC 0x07`), and `Brotli` (`0xCC 0x08`) with zip-bomb/OOM decompression bounds.
- **Configurable Validation Limits (`PackageValidationOptions`):** Override package size/file/manifest ceilings cleanly on `DualModPackageValidator` and `InstallOptions` (keeping safe `64 MB` / `512`-file / `256 KB` defaults).
- **Non-Destructive Upgrade Settings Merge:** `WaypointModInstaller.Install` preserves customized user `settings.json` + `settings.user.json` overrides across mod upgrades while merging new schema keys and writing pristine defaults to `settings.defaults.json`.
- **Stricter `UiLayoutLinter`:** Flags quoted `id = "foo"` as fatal Error **`UI018`**, validates `$const` declarations (`UI020`–`UI022`) and color literals (`UI023`), and provides `UiLayoutLinter.LintBytes` (`ENC002`/`ENC003` UTF-16LE BOM+CRLF enforcement).

```csharp
using LocalExile.Client.Sdk;
using LocalExile.Client.Waypoint;

ValidationReport report = DualModPackageValidator.ValidatePackageDirectory(packageDir, SemVer.Parse(SdkVersion.Current));
if (!report.IsValid)
    throw new InvalidOperationException(string.Join('\n', report.Errors));

var installer = new WaypointModInstaller();
// Automatically builds/rebuilds Client/Mods/.merged-cache/ (+ datPatches, spritePatches, textPatches):
InstallAuditReport audit = installer.Install(packageDir, localExileRoot, new InstallOptions
{
    PackClientBundle = true,
    BundleCompression = BundleCompressionMode.Brotli,
    StockClientDirectory = poeClientDir,
});
```

See [Waypoint Integration](../architecture/waypoint-integration.md) for the complete `mod.json` schema, security limits, and installer ledger format.

---

### Effects generated by a client DLL

When your managed client DLL generates a virtual effect during loading, add its exact path to
`runtimeAssets` inside `nativeClient` in `mod.json`. For a mod with ID `test-aura`, the field might look like this.

```json
{
  "runtimeAssets": [
    "Metadata/Effects/Mods/test-aura/glow.epk",
    "Mods/test-aura/spark.pet"
  ]
}
```

- Use forward slashes and the full mod ID under `Metadata/Effects/Mods/<id>/` or `Mods/<id>/`.
  Only `.epk`, `.pet` and `.trl` qualify. Paths are matched case-insensitively. List each generated file once.
- Ship the managed DLL named in `nativeClient.assembly`. Keep physical files in the payload and out of this list.
  A declaration cannot replace an overlay, texture or DAT patch. Keep the entire manifest within 128 KiB.
- Supplying the array enables strict checks. Missing eligible effects referenced by DAT patches or packaged
  effects must be declared. Use `[]` if all effects ship in the package. An explicit `null` is invalid.
- Older packages that omit the field can pass with one `VFX005` warning for missing mod-owned DAT effects
  when a managed DLL is present. Invalid declarations fail validation.

Validation never runs the mod. Test the effect in game to confirm that the DLL registers each path.

## 8. Animate a player rig in Blender

This workflow targets the seven 3.29.3d player rigs. Use a stock client directory containing `Bundles2` or `Content.ggpk`, or the extracted directory containing `Art` and `Metadata`. Set `LOCALEXILE_STOCK_CLIENT_DIR` to reuse the stock decoder for standalone verification. The player files contain mixed Oodle codecs. Install Node.js and the dependencies of LocalExile's `Tools/ooz/ooz_worker.mjs` for chunks unsupported by OozSharp. The tools discover the worker beside `Client` and in the standard extraction tree. For a different layout, set `LOCALEXILE_OOZ_WORKER` to the absolute path of your trusted worker or pass `--ooz <worker.mjs>` to a rig command.

| Class | Attribute alias | Model directory | Action file |
| --- | --- | --- | --- |
| Witch | Int | Witch | Int.act |
| Marauder | Str | Warrior | Str.act |
| Ranger | Dex | Hunter | Dex.act |
| Duelist | StrDex | Swordsman | StrDex.act |
| Shadow | DexInt | Trickster | DexInt.act |
| Templar | StrInt | Templar | StrInt.act |
| Scion | StrDexInt | Adventurer | StrDexInt.act |

### Export, animate and verify

Start in a separate working directory. The example uses the Witch. Add `--reference-clip attack1_unarmed` to include a stock reference animation. You can also supply a v12 AST file as the first argument.

```bash
export LOCALEXILE_STOCK_CLIENT_DIR=/path/to/LocalExile/Client
nativemods export-character-rig witch --stock "$LOCALEXILE_STOCK_CLIENT_DIR" --out Witch.glb
```

1. Import `Witch.glb` with Blender's glTF importer. Select the **Blender** bone heuristic to keep the original local axes. Keep the armature at its original scale and preserve bone names, parents and rest pose.
2. In Pose Mode, create an Action and key the bones. Keep the root bone in the export. Animate the bones directly and bake any constraints. Leave object transforms alone.
3. Export a binary glTF with the armature, skins, animations, sampling and +Y up enabled. Export only the new Action to `Slash.glb`, or select it with `--glb-clip-name` when the GLB contains several Actions. LINEAR and STEP channels are supported. Bake cubic curves before export.
4. Import into a scratch directory. This example retimes the animation to 850 ms, adds contact and cancellation markers, binds an action and saves a reusable patch template.

```bash
nativemods import-player-clip Slash.glb --rig witch --stock "$LOCALEXILE_STOCK_CLIENT_DIR" \
  --clip-name MyCustomSlash --length-ms 850 --contacts 320 --cancel 680 \
  --action Unarmed:MyCustomAction --mod-id custom-slash --out-dir preview
nativemods verify-player-rig preview/rig.ast --amd preview/rig.amd --act preview/Int.act \
  --contacts preview/animation-contacts.json --json
```

Use comma-separated milliseconds for multiple contacts. Omitting `--length-ms` uses the GLB duration. A file supplied to `--rig` can use the stock companions for its class. Supply `--amd` and `--act` for a custom rig with different companion paths. The verifier checks every Oodle chunk, track bounds, skeleton links and supplied sidecars. For a multi-rig contacts file, pass the corresponding ACT or specify `--ao Metadata/Characters/Int/Int.ao`.

### Package the source files

Copy only `preview/player.animpatch.json` and `preview/Slash.glb` into your mod's `client/animations/` directory. Add the following property to the existing `nativeClient` section in `mod.json`.

```json
"animationPatches": ["animations/player.animpatch.json"]
```

The patch's `modId` must match the manifest. GLB paths are relative to the patch file. Absolute paths, parent traversal and linked inputs are rejected. Use a class name, its attribute alias, the exact AO path, or `all-players` for shared bindings and animations targeting bones common to every class. For class-specific motion, use separate GLBs.

```json
{
  "schemaVersion": 1,
  "modId": "custom-slash",
  "rigs": {
    "witch": {
      "clips": [{
        "name": "MyCustomSlash",
        "glbFile": "Slash.glb",
        "lengthMs": 850,
        "contactsMs": [320],
        "positions": [[0, 10, 0]],
        "cancelMs": 680,
        "events": { "sound": [150] },
        "meleeWindows": [[250, 450]],
        "loop": false,
        "blendInMs": 30,
        "blendOutMs": 60
      }],
      "views": {
        "MyCustomSlash_Fast": { "source": "MyCustomSlash", "beginMs": 0, "endMs": 600 }
      },
      "actions": {
        "Unarmed": {
          "MyCustomAction": [{ "animation": "MyCustomSlash", "budgetSeconds": 0.85 }]
        },
        "Shield": {
          "MyShieldAction": [{ "alias": "MyCustomAction" }]
        }
      }
    }
  }
}
```

Use `glbClipName` to select a source Action. Unanimated channels use the stock bind pose. Blends fade from or to that pose. Contacts must be sorted and within the clip. Positions use PoE rig coordinates in contact order. Window endpoints and view bounds use milliseconds. Only `budgetSeconds` uses seconds. Each action entry selects either an animation or an alias. Multiple animations form a `then` sequence. The merger writes ACT stance names with their stock casing in `animation-contacts.json`. Both `Default` and `unarmed` map to `Unarmed`. A binding still needs a matching action identifier in the game.

### Rebuild the client cache and export the server bundle

```bash
nativemods validate ./custom-slash
nativemods deploy ./custom-slash --target /path/to/LocalExile --stock "$LOCALEXILE_STOCK_CLIENT_DIR"
nativemods rebuild-cache --client-dir "$LOCALEXILE_STOCK_CLIENT_DIR" \
  --stock "$LOCALEXILE_STOCK_CLIENT_DIR" --server-export-dir ./server-bundle
nativemods rebuild-cache --client-dir "$LOCALEXILE_STOCK_CLIENT_DIR" --check
```

Enabled mods share one append pass per rig. Existing clip indices and complete compressed chunks remain intact. The partial tail and new tracks use stored Oodle blocks. Duplicate clip or view names and duplicate bindings in one stance fail the merge. The cache contains the resulting AST, AMD and ACT at their game paths. Stock 3.29.3d stores views in the inherited `NoWind.ao` AnimationController and melee patterns in its Melee component. Patches using these features also generate that AO. Window times are converted to clip fractions for the client's stock-style right-facing cone pattern.

Use the exported bundle from the same rebuild on the server. The row map records SHA-256 hashes for the overlays. The root `animation-contacts.json` contributes to the gameplay digest. Changing only keyframe values leaves that digest unchanged when timing, bindings and clip indices stay the same.

## 9. Live Effects: Composable `shaderNodes`, `.ffx`/`.fxgraph` Encoding & Neutral VFX Importer

Mods can ship custom GPU particles (`.pet` v4/v5 `gpu_emitters`), shader graphs (`.fxgraph`), trails (`.trl`), volumetric effects, Vertex Animation Textures (VAT), and composable custom shader nodes (`.ffx`) without replacing stock shader node files.

### Composable `shaderNodes` Manifest Patches

Declare `shaderNodes` inside `nativeClient` in `mod.json` to append custom `DECLARATIONS` and `FRAGMENT` blocks onto stock `shaders/renderer/nodes/*.ffx` files during `.merged-cache` builds (`ShaderNodeMerger`):

```json
{
  "nativeClient": {
    "payloadDir": "client",
    "shaderNodes": {
      "shaders/renderer/nodes/effects.ffx": [
        "shaders/boss_glow.ffx"
      ]
    }
  }
}
```

- **Target paths** must be canonical relative paths under `shaders/renderer/nodes/*.ffx` (no `..`, leading slashes, or empty segments).
- **Append-only merge:** Stock `DECLARATIONS` and `FRAGMENT` blocks are preserved verbatim; modifying or deleting stock blocks is rejected.
- **Mod-ID namespacing:** Every added `DECLARATIONS` and `FRAGMENT` identifier must begin with `<normalized_mod_id>_` (for example `my-boss` -> `my_boss_GlowTint`). Duplicate names across stock or multiple mods fail validation and cache merge.

### `.ffx` & `.fxgraph` Text Encoding

`ClientTextEncoding` enforces PoE 3.29's strict UTF-16LE encoding rules:

- **UTF-16LE with BOM (`0xFF 0xFE`) + CRLF:** `.ffx`, `.fxgraph`, `.pet`, `.epk`, `.trl` (along with `.ot`, `.ao`, `.ui`, etc.).
- **UTF-16LE without BOM + CRLF:** `.mat`, `.sm`, `.amd`, and `art/uiimages1.txt`.

Asset hot reload watches `.fxgraph`, `.ffx`, `.pet`, `.epk`, and `.trl` alongside `.mat` and `.hlsl`.

### Neutral VFX Spec (`NeutralVfxSpec` JSON)

Export an engine-neutral JSON description (for example from Unreal Niagara / Houdini / Blender) and compile it into validated `.pet`, `.mat`, `.fxgraph`, `.trl`, and optional `_vat.ffx` assets using `NeutralVfxBuilder` or `nativemods build-vfx`:

```json
{
  "name": "boss_beam",
  "namespaceRoot": "Metadata/Effects/Mods/my-boss/beam",
  "petVersion": 5,
  "emitters": [
    {
      "name": "embers",
      "emitterDurationMin": 0.25,
      "emitterDurationMax": 0.75,
      "particleDurationMin": 0.5,
      "particleDurationMax": 1.5,
      "continuous": true,
      "rateCurve": [
        { "time": 0.0, "value": 12.0, "mode": "Linear" },
        { "time": 1.0, "value": 24.0, "mode": "Linear" }
      ],
      "forces": { "gravity": -9.8, "drag": 0.2, "curlNoiseStrength": 1.5 },
      "flipbook": {
        "texturePath": "Art/Textures/Mods/my-boss/smoke.dds",
        "rows": 8,
        "columns": 8,
        "motionVectors": true,
        "motionVectorTexturePath": "Art/Textures/Mods/my-boss/smoke_mv.dds"
      }
    }
  ],
  "trails": [
    { "name": "ribbon", "width": 14.0, "lifetime": 0.35, "segments": 20 }
  ],
  "graph": {
    "shaderGroup": ["Material"],
    "customNodeType": "my_boss_BeamTint",
    "customParameters": { "phase": [0.0, 1.0] }
  },
  "volumetric": {
    "mass": 2.0,
    "temperature": 750.0,
    "velocity": [0.0, 3.5, 0.0],
    "viscosity": 0.25,
    "densityTexturePath": "Art/Textures/Mods/my-boss/smoke_density.dds"
  },
  "vat": {
    "modId": "my-boss",
    "positionTexturePath": "Art/Textures/Mods/my-boss/shatter_pos.dds",
    "normalTexturePath": "Art/Textures/Mods/my-boss/shatter_nrm.dds",
    "frameCount": 90,
    "fps": 60.0,
    "boundsMin": [-150.0, -20.0, -150.0],
    "boundsMax": [150.0, 220.0, 150.0]
  }
}
```

- **`emitters`:** Compiles to typed `.pet` v4/v5 `gpu_emitters` with update/render materials, rate curves, forces, and optional motion-vector flipbook textures.
- **`trails`:** Compiles to a validated `.trl` ribbon definition.
- **`volumetric`:** Emits validated `.fxgraph` (`Volumetric` shader group when no custom `graph` overrides it, `volumetric_mass` / `volumetric_temperature` / `volumetric_velocity` / `volumetric_viscosity` `custom_parameter` entries, and `Texture2D` density binding) plus matching `.mat` parameters.
- **`vat`:** Generates a **starter/placeholder** mod-prefixed custom shader node `<name>_vat.ffx` (`FRAGMENT <modId>_<name>_VatSample`, where non-alphanumeric characters in `<modId>` and `<name>` normalize to `_` and digit-leading `<modId>` values are prefixed with `_`, UTF-16LE BOM + CRLF, validated against `ShaderNodeMerger` rules) and `.fxgraph`/`.mat` scaffolding wiring `InputPosition` / `InputUv` -> VAT fragment -> `Position` (and optional `Normal`). The generated `_vat.ffx` records texture paths as HLSL comments, uses placeholder output math (`lerp` / `float3(0, 0, 1)`), and leaves `in_time` unlinked in `.fxgraph` for the mod author to wire to a time source and texture sampler. Register the generated `_vat.ffx` under `nativeClient.shaderNodes`.

### VFX CLI Commands (`nativemods`)

```bash
# Compile a NeutralVfxSpec JSON into validated .pet/.fxgraph/.mat/.trl/.ffx files under --out
nativemods build-vfx boss_beam.vfx.json --out ./client --stock-nodes "$EXTRACTED_DIR/shaders/renderer/nodes" [--force]

# Validate a single .pet/.fxgraph/.trl/.epk file or recursively validate a directory
nativemods validate-vfx ./client --stock-nodes "$EXTRACTED_DIR/shaders/renderer/nodes"
```

- `build-vfx` rejects path traversal in `name` / `namespaceRoot`, validates generated assets strictly, writes files safely under `--out`, prints a per-file byte summary, and returns non-zero on any error. When `--stock-nodes` is passed, any `graph.customNodeType` (such as `my_boss_BeamTint` in the sample above) must be declared in a `.ffx` snippet under `--stock-nodes`.
- `validate-vfx` runs `VfxAssetParser` (`.pet`, `.trl`, `.epk`) and `FxGraphParser` (`.fxgraph`) with strict UTF-16LE BOM checks (and optional `--stock-nodes` fragment-name verification, also discovering `.ffx` fragments inside the target directory so generated `_vat.ffx` bundles validate cleanly), printing per-file diagnostics and returning non-zero on any failure.

### Skeleton `.ast` v7 Bone Limit & Upcoming Phase 2 Runtime APIs

- **254-bone `.ast` v7 limit:** `PoeAstWriter` and `GlbToAstConverter` currently enforce up to **254 bones** in `.ast` v7 skeletons.
- **Live Effects Phase 2 (`ABI 0.11.0`, PR #114):** Runtime handle-based effect control (`IWorldService`), animation progress telemetry (`ActorStateInfo`), and shader/graph compile-error forwarding ship separately in PR #114.

## Related API Reference

- [AssetPipeline API Reference](../api/asset-pipeline.md)
- [Waypoint API Reference](../api/waypoint.md)
- [`LocalExilePetMtxRegistrar` & `LocalExileCurrencyRegistrar`](../api/server-bridge.md)
- [`IFileOverlayService` & `ClientTextEncoding`](../api/sdk-net-files-raw-extend.md)
