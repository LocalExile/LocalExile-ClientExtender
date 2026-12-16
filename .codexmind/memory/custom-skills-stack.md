# Custom Skills, Gems, Native Actions, Blender Player Animations & Waypoint Delegation Stack

Completed 8-PR stacked implementation across all 3 LocalExile repositories (2026-12-16):

## Pull Request Stack & Merge Order

| Order | Repo | PR | Branch | Base | Head SHA |
|---|---|---|---|---|---|
| 1a | `LocalExile-ClientExtender` | #85 (`LECE-PR1`) | `feat/dat-engine-v2-policies` | `main` | `26f4098` |
| 1b | `LocalExile` | #2359 (`LE-PR1`) | `feat/merged-content-snapshot-and-handshake` | `main` | `8ebfed6b3f` |
| 2a | `LocalExile-ClientExtender` | #86 (`LECE-PR2`) | `feat/custom-skills-gems-art-tables` | `feat/dat-engine-v2-policies` | `d6439d2` |
| 2b | `LocalExile` | #2362 (`LE-PR2`) | `feat/executable-mod-skills-and-custom-gems` | `feat/merged-content-snapshot-and-handshake` | `aa10f5a396` |
| 3a | `LocalExile-ClientExtender` | #87 (`LECE-PR3`) | `feat/native-action-extensibility` | `feat/custom-skills-gems-art-tables` | `f579980` |
| 3b | `LocalExile` | #2368 (`LE-PR3`) | `feat/causal-combat-and-skill-lifecycle-events` | `feat/executable-mod-skills-and-custom-gems` | `7754673378` |
| 4 | `LocalExile-ClientExtender` | #88 (`LECE-PR4`) | `feat/blender-player-animations-ast-v12` | `feat/native-action-extensibility` | `80f5caf` |
| 5 | `Waypoint` | #99 (`WP-PR1`) | `feat/delegate-dat-merging-to-lece` | `main` | `a5e4b56` |

## Key Verified Technical Facts (PoE 3.29.3d)

1. **DAT Engine & Skill Tables (`LECE#85`, `LECE#86`)**:
   - 88 AssetPipeline / 78 Waypoint appendable tables; 45 skill/gem/art/buff/MTX layouts verified byte-for-byte against 3.29.3d.
   - `GrantedEffectsPerLevel` and `GrantedEffectStatSetsPerLevel` are `u32` indexed; `SkillArtVariations.__col7` stores folded 16-bit `Hash16ActionFold` inside 32-bit array elements (1,352/1,352 verified).
   - `GrantedEffects.HASH32` uses `Murmur2Utf8SeedC58F1A7B`; `SanctumPersistentEffects` uses non-unique `Name` hashes; `MiscObjects`/`MiscAnimated` are gameplay-critical (not cosmetic).
   - LECE owns `.merged-cache/` via `LeceCacheBridge.InvokeJson(...)`, `nativemods rebuild-cache`, and startup auto-rebuild; Waypoint#99 deleted all 15 vendored DAT/Text/VFX files and `OozSharp` (−23,452 lines) and invokes `LeceCacheBridge` via stream-loaded collectible `AssemblyLoadContext`.

2. **Native Action Extensibility & C ABI `0.10.0` (`LECE#87`)**:
   - Slots `224..232` appended cleanly after ABI `0.9.0` slot `223` (`files_oodle_decompress`).
   - Narrow client-predicted projectile emitter is `FUN_141ba7c30` (RVA `0x1ba7c30`, `4055574156488dac`, 3rd arg `float` in `XMM2`), NOT the broader action tick `0x1ba73c0`.
   - `skills.action_factory_map` is `0x47603e8` on 3.29.3d (`unverified` on 3.29.3c*).
   - `skills.action_select_projectile` (`0x1bb9130`) throws if `action_this[0x6b] == NULL`; override calls stock first and validates owner/stride/bounds before replacing `RowRef`.

3. **Blender `.ast` v12 Player Animations (`LECE#88`, `LE#2362`)**:
   - All 7 player archetypes (`witch`, `marauder`, `ranger`, `duelist`, `shadow`, `templar`, `scion`) use `.ast` v12 and `.amd` v5; views & melee windows live in inherited `NoWind.ao`.
   - Lossless append preserves full stock Oodle chunks verbatim (3,945 clips / 91,267,935 bytes verified with native `liboo2corelinux64.so.9`), appending Blender tracks as stored `0xCC 0x06` Oodle blocks.
   - Server `AnimationContacts.Overlays` (`LE#2362`) does case-sensitive `StringComparer.Ordinal` stance lookup; LECE canonicalizes `Default` → `Unarmed` and exact ACT stance casing in `.merged-cache/animation-contacts.json`.

4. **Server Skill Execution & Causal Combat (`LE#2359`, `LE#2362`, `LE#2368`)**:
   - `MergedContentSnapshot` + `LeceHandshake` enforce `GameplayDigest` compatibility before initial area output while leaving stock `client.db` untouched.
   - `ModSkillGrant` + legacy `ExtraSkills` resolve through `GemSkillEffects` across all 3 cast routes (`Messages.cs`, `Combat.cs`, `Travel.cs`) with stable 14-bit wire IDs (`0x0103..0x3fff`) and `ItemSocket`-embedded unavailable-gem preservation across crafting/rerolls.
   - Zero-alloc `CombatSourceContext` + additive `init`-only `Overkill` (after Ward & Somatic Shell, `long` clamped) + 9 unsubscribed-zero-alloc lifecycle events (`SkillCastStarted/Completed/Cancelled`, `ProjectileSpawned/Hit/Expired`, `BuffApplied/Removed`, `AilmentApplied`) maintain 100% binary compatibility with all 8 published mods (1,103/1,103 references).
