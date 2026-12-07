# Phase 6 (`1.6.0` / C ABI `0.9.0`) Implementation & Release Notes

> Living handoff log for **LECE `1.6.0`** (C ABI `0.9.0`, `NM_ABI_VERSION = 0x00000900u`), tracking verified `3.29.3d` / `3.29.3c` RE findings, verified worker commits, new public APIs, and test counts across all swarm tracks.

---

## 1. Reverse Engineering (`re-gamestate`, All 5 Batches + #14 Verified on `3.29.3d` `328228`)

- **Local Chat & `EscapeMenu` (`#18`):**
  - `ui.chat_box_add_message` (`0x1796b0`, 6 args, `InGameUI+0x540` `ChatBox*`, **critical `channel < 7` guard**, zero `C→S 0x15` traffic) & `ui.ingame_ui_post_local_chat` (`0xdb7350`, `InGameUI` vtable[364] `+0xb60`).
  - `ui.escape_state_enter` (`0xcf0f10`), `ui.escape_menu_ctor` (`0x276b70`), `EscapeState+0x7b0` points to `EscapeMenu+0x298` (`ui.vtable_escape_menu` `0x3053d80`, `ui.vtable_escape_menu_iface` `0x3056260` on `3.29.3d`). Subtract `0x298` (or call `vtable[2]` `GetControl()`) to obtain the `UI::Control*`.
- **Batch 1 — Deep Item Inspection (`#18`):**
  - 10 component accessors (`Sockets`, `SkillGem`, `Map`, `MapKey`, `Armour`, `Weapon`, `Flask`, `Charges`, `LocalStats`, `AttributeRequirements`; `Shield` via `components.map_lookup("Shield")`), `MagicProperties` (`Mods+0x38`), `ModRecord` (`0x38` B), `fractured_count` (`+0xb2`), crafted (`ModsRow+0x5e == 9`), `Quality+0x18`, `Base+0xc6` 6-bit influence mask, `SocketsComponent` (`+0x10` colors, `+0x28` links, `+0x48` socketed gems), `Weapon+0x10` subobject for getters.
- **Batch 2 — Active Buffs / Debuffs / Flasks (`#19`):**
  - `components.get_buffs` (`0x1ebff0`), `buffs_get_remaining_time` (`0x1e13da0`), `buffs_add_buff` (`0x1e15420`), `buffs_remove_buff` (`0x1e15610`); `Buffs+0x160/+0x168` vector; `Buff` (`0x1a8` B: `buff_def_row +0x08`, `duration +0x18`, `time_left +0x1c`, `source_entity_id +0x28`, `skill_id +0x3e`, `charges +0x40`, `flask_slot +0x42`, `flags +0xd0` where bit `0x10` = removed/inactive).
- **Batch 3 — Player Identity, Lifecycle & Actor/Skills (`#20`):**
  - `components.get_player_class` (`0x134d0b0`), `components.get_actor` (`0x13dbf0`), `components.life_die` (`0x1e72cb0`), `components.life_revive` (`0x1e72d00`), `components.player_on_level_up` (`0x15e2e60`), `skills.get_vaal_soul_budget` (`0x1ef0e10`), `skills.tick_cooldowns` (`0x1ef25a0`).
  - `PlayerClass+0x158` (`base_class = b & 0x1f`, `ascendancy = (b >> 6) | ((b >> 3) & 4)`), `Player` (`character_name +0x168`, `experience +0x18c`, `level +0x1ac`), `Life+0x269` `die_processed`, `Actor` (`current_action +0x1b0`, `flags +0x218`, `current_animation_id +0x248`, `SkillManager +0x598`, `ActorSkill` vector `+0x6f0`, `SkillCooldown` `0x48` B vector `+0x708`, `VaalSoulEntry` `0x20` B vector `+0x720`, `DeployedObject` `0x0c` B vector `+0x740`).
- **Batch 4 — Terrain / Minimap, Passive / Atlas Tree, Monster Mods, Projectile / GroundEffect (`#21`):**
  - `ClientWorld+0xbf0` embedded `TerrainGrid` (`tiles_x/y * 23`, nibble-packed walk layer 0 `+0xd0` & projectile layer 1 `+0xe8` ONLY, `row_stride_bytes +0x100`, `world.terrain_get_walkability` `0x1d888f0` & height helpers), `MinimapIcon`, `InstanceClient` Character (`+0xc2e0`) & Atlas (`+0xc2f0/+0xc2f8`) passive states + search/highlight hooks (`0x9e22f0`, `0x9e2560`, `0x998570`, `0x98e420`), `ObjectMagicProperties+0xc8` embedded `MagicProperties`, `GroundEffect` (`0x20bc9b0`) & `Projectile` (`0x20` B via `components.map_lookup("Projectile")`).
- **Batch 5 — Missing `InGameUI` Panels & Stock Packet/Ruleset Observers (`#26`):**
  - Verified all 9 `InGameUI` offsets & `3.29.3d` vtables (`DeathScreen +0xb78`, `CharacterPanel +0x670`, `HideoutMapDevice +0x908`, `MapReceptacle +0x7d8`, `CraftingBench +0x880`, `DynamicCraftBench +0xa88`, `TradeMarket +0xb50`, `CurrencyExchange +0xa78`, `AtlasPassiveTree +0x668`, `NpcDialogue +0x790`, `PlayerTrade +0x7c0`).
  - Safe `<= 3`-arg observer hooks & SRW lock (`stream+0x248`) rules for S→C (`0x2150ae0` typed / `0x29a77a0` raw ring-buffer), C→S (`0x21752b0` lock-free / `0xdfa000` lock-held), and stock `0x02C9`/`0x02CA` (`0x15a6b50`, `0x1fa7c10`).
- **`3.29.3c` Caveat:** Code RVAs/bytes are `code_shared_3_29_3c` (0 diff across 347/347 existing code symbols); new `3.29.3c` vtable RVAs remain `rva: null` / `unverified_3_29_3c` until resolved against a `3.29.3c` binary.

---

## 2. Verified Worker Deliverables

### Pause Menu MCM & Startup Chat Banner (`mcm-dev`, verified `d55e1f5` in `#33`)
- Files: `StartupChatBannerService.cs`, `ModConfigMenuService.cs`, `ModConfigMenuAndBannerTests.cs` (`12/12` MCM tests, `200/200` `Client.Tests` PASS, 0 warnings, zero STJ pinning, zero `C→S 0x15` traffic).
- Local world-entry greeting (`LECE_STARTUP_CHAT_BANNER`, persisted in `.data/lece.host/user-settings.json`) + composable `EscapeMenu.ui`/`HotCoolEscapeMenu.ui` `'Mods'` button + Skyrim-MCM two-pane settings/keybinds UI (Dear ImGui `"lece.mcm.window"` / `"lece.mod_settings"` + native `.ui` fallback `ModConfigMenu.ui`, plus `mcm.state`/`mcm.open`/`mcm.close` control actions).

### ServerBridge `1.6.0` (`serverbridge-dev`, verified `eb8a3b7` in `#36`)
- Files: 13 files under `src/LocalExile.Client.ServerBridge/**` & `tests/LocalExile.Client.Tests/ServerBridge160Tests.cs` (`70/70` `ServerBridge*Tests`, `209/209` `Client.Tests` PASS, 0 warnings; standalone zero-dep `ServerBridgeLite.cs` public & internal builds 0w/0e).
- `ServerBridgeLite` (`LiteJsonCodec`, `LiteWireCodec`, `LiteChunkReassembler`, `ServerBridgeLiteSource`, NuGet `content/lite/ServerBridgeLite.cs`), `NMCK` 22 B BE multi-frame chunking (`16 MiB` cap), `IServerModChannel` + correlated `RequestAsync`/`OnRequest` RPC, and Tier 1 `IClientOverlaySession`, `IClientGameStateSession`, and `IClientPhase5Session`.

### Overlay `1.6.0` (`overlay-eng`, verified `c6c1aff` in `#49`)
- Files: 21 owned files (`overlay_{protocol,runtime,dx12,vulkan}`, `OverlayTypes.cs`, `OverlayService.cs`, `OverlayControlServer.cs`, `Overlay160Tests.cs`, `OverlayAndControlPlane150Tests.cs`, `examples/DualMod.OverlayWorkbench/**`).
- Tests: C++20 Linux Release `nativemods_shim_tests` `38/38` PASS + `run_overlay_160_selftests() == 0` (incl. `MergeMode` atlas rebuild & `!fresh_frame` idempotence), Win64 MinGW-w64 cross-compile PASS, `LocalExile.Client.Tests` `197/197` PASS (`28/28` `Overlay*`), `DualMod.OverlayWorkbench.Tests` `3/3` PASS (collectible ALC clean unload).
- Highlights: click-through `BeginScreenDraw(Background|Foreground)` + shared `Draw*` primitives, interactive `drawWhenHidden: true` HUDs, per-renderer aggregated `SetPassthroughHotkeys`, default `<ModsRoot>/overlay.ini`, `LOV1` custom `.ttf`/`.otf` font loading + `WM_CHAR` UTF-16 surrogate pairs, full ImGui `1.92.9b` widget + sortable/clipped table + ImPlot expansion, `512` texture budget (DX12/Vulkan `1024` descriptors) + pure-C# `LoadGameTexture`/`CreateTextureFromDds`(BC1–BC7)/`CreateTextureFromPng`, `GET /actions` + namespaced `POST /action/<modId>/<name>`, and `examples/DualMod.OverlayWorkbench/`.

### AssetPipeline, Waypoint & CLI `1.6.0` (`asset-pipeline`, verified `ff34fb1` in `#54`)
- Files: 34 owned files across `src/LocalExile.Client.{AssetPipeline,Waypoint,Cli}/**` and `tests/LocalExile.Client.{AssetPipeline,Waypoint,Cli}.Tests/**`.
- Tests: **`182/182` PASS** (0 warnings: `AssetPipeline.Tests` 80/80, `Waypoint.Tests` 90/90, `Cli.Tests` 12/12) + live 3.29.3d `Bundles2`/`FMOD` smoke checks.
- Highlights: `.datpatch.json` `$lookup:TableName:RowId`, incremental `arrayOps` (`IsInterval`-safe), full `i8`/`u8`/`i64`/`u64`/`f64` & array & `IsInterval` support, `CNF010`/`DAT027..DAT031`, multi-stat `StatDescriptions`, **22 → 31** verified appendable tables (`+Tags`, `FlavourText`, `SoundEffects`, `UniqueStashLayout`, `ItemVisualEffect`, `DivinationCardStashTabLayout`, `HarvestCraftOptions`, `UniqueStashTypes`, `DropEffects`), `SpriteSheetMerger` (`art/uiimages1.txt` No-BOM, `CNF011`), `TextAssetPatcher` (`TXT003` safe paths, comment-aware balance), `IGameArchiveReader` + `GgpkReader` + `Bundles2Reader` LRU/`ListPaths`, pure-C# `PureImageCodec` + BC4/BC5/BC7/sRGB DDS, PBR GLB extraction, `VfxAssetParser`, `FmodBankInspector`, non-destructive `WaypointModInstaller` settings merge, `UiLayoutLinter` `UI018`/`UI020`–`UI023`/`ENC002`–`ENC003`, configurable `PackageValidationOptions`, `Deflate`/`Brotli` `NMB1` compression, and `nativemods` CLI `new overlay`/`build`/`pack`/`deploy`/`watch`/`inspect`.

### Native Shim & Address Library (`native-shim-dev`, verified `865b080` in `#58`)
- Files: 22 owned files across `src/native-shim/**` (excluding `overlay_*`), `data/addresses/**`, and `scripts/generate-address-table.py`.
- Tests & Checks: `python3 scripts/generate-address-table.py --check` OK (`528` symbols, `540` offsets, `18` constants; `528/528` PE-verified on `3.29.3d` with 0 mismatches; `516/528` on both `3.29.3c` builds `327984` & `328126` with 12 new P2/EscapeMenu vtables `null`); Linux Release `ctest` **`40/40` PASS**; Win64 MinGW-w64 cross-compile (`LocalExile.ClientHost.dll`, `version.dll`, `nativemods_shim_tests.exe`, `r1_wine_smoke.exe`) **PASS**, 0 warnings (`-Wall -Wextra -Wpedantic -Werror`), **245/245 `.def` exports**.
- C ABI `0.9.0`: `NM_ABI_VERSION = 0x00000900u`, `sizeof(nm_abi_table_t) = 1792 B`, **`223` slots (`0..222`)** (`0..161` untouched, Stage 1 `162..200`, Stage 2 `201..222`).
- Key Fixes & Safety Rules: GEAL `0xC278` + `0xE0` call frame + flat 16B `ObjectType` ComponentMap `strcmp` scan (`Phase6Services::find_component_index_in_flat_table`, fixing `components.map_lookup` pointer-identity misses), tooltip `<rgb(r, g, b)>{text}` color markup, `WM_MOUSEWHEEL` `ScreenToClient`, `ui_picture_set_texture_ex` `resize_to_image`, `world_play_effect` `.ao`/`.epk` via `world.effect_task_vtable` (keeping `.ot`-only guard on `create_client_object`), FMOD 3D Gram-Schmidt axis orthogonalization, `filter_select` via `ConfigStore::SetString`, `filter_parse_and_evaluate` arg order & `vtable_filter_ctrl_block[0]` cleanup, `world.terrain_get_bilinear_height` `const float xy[2]` arg, `WeaponStatic+0x18` range fallback, S→C `ring_begin0`/`ring_end0` guard, C→S lock-free `socket_send_locked` + TLS `socket_write` accumulation.

### Pending Tracks (Will Be Added Upon Verification)
- `sdk-host-dev`: Managed P1/P3 platform DX (`IModSettingsService`, public `CollectibleJsonCodec`, IPC/EventBus, hot-reload, `IDatTableService`, `RegisterSprite`/`RegisterTextPatch`, UI/input fixes) + C ABI `0.9.0` wiring (`Platform DX & Game-State` guide + final `README.md`, `CHANGELOG.md`, `.codexmind/index.md`, `architecture-decisions.md` updates).
