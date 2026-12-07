# Changelog

All notable changes to **LECE (LocalExile Client Extender)** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.6.0] - 2026-12-07

### Added
- **Overlay & Dear ImGui / ImPlot (`1.6.0` over `LOV1`, zero C ABI slot breakage):**
  - **Click-Through Screen DrawList:** Added `BeginScreenDraw(OverlayDrawLayer.Background | Foreground)` / `EndScreenDraw()` with shared `Draw*` primitives (`DrawLine`, `DrawRect` with `rounding`, `DrawCircle`, `DrawTriangle`, `DrawPolyline`, `DrawConvexPolyFilled`, `DrawBezierCubic`, `DrawText` with `fontScale`, `DrawImage` with `tintAbgr` & UV) for zero-capture world-space markers and HUD geometry.
  - **Interactive Always-On HUDs, Multi-Mod Isolation & Layout Persistence:** Fixed `is_input_active()` so `drawWhenHidden: true` windows without `NoMouseInputs`/`NoInputs` accept mouse/keyboard input when hovered/focused without stealing game clicks outside their bounds; aggregated `SetPassthroughHotkeys` across renderers with rollback safety; added mod-namespaced `RegisterControlAction(modId, name, ...)` + `GetRegisteredControlActions()` + `GET /actions` + `POST /action/<modId>/<name>`; defaulted ImGui layout persistence to `<ModsRoot>/overlay.ini` (explicit `IniPath = ""` disables).
  - **Custom Fonts & Full Unicode Input:** Added `LoadFontFromBytes` (2 MiB/frame chunked `LOV1` streaming), `LoadFontFromFile` (disk or virtual path), `DestroyFont`, `PushFont`/`PopFont`, `SetWindowFontScale`, `OverlayFontGlyphRange` (Latin/Cyrillic/Greek/CJK/Thai/Vietnamese/Icons + `mergeIntoPrevious` with safe pre-frame atlas rebuilds), and `WM_CHAR` UTF-16 surrogate pair + `WM_UNICHAR` + non-BMP `send_input` decoding.
  - **Complete ImGui `1.92.9b` & ImPlot Widget Expansion:** Fixed dead `OverlayWindowFlags.MenuBar` (`BeginMenuBar`/`BeginMainMenuBar`/`BeginMenu`/`MenuItem`) and `Selectable` right/double-click bits (`SelectableEx` returning `OverlaySelectableResult`); added `BeginTreeNode`/`EndTreeNode`, `RadioButton`, `InputFloat`/`InputDouble`, `InputTextMultiline`, `DragFloat`/`DragInt`/`DragFloat2`/`DragFloat3`, `SliderFloat2`/`SliderFloat3`, `ColorEdit3`/`ColorEdit4`/`ColorPicker4`/`ColorButton`, tinted `Image`, `ImageButton`, `ArrowButton`, non-modal popups (`OpenPopup`/`BeginPopup`/`BeginPopupContextItem`/`BeginPopupContextWindow`/`BeginTooltip`), `DragDrop`, item/layout queries (`IsItemHovered`/`Active`/`Clicked`/`Edited`, `GetContentRegionAvail`, `CalcTextSize`, `GetWindowPos`, `GetWindowSize`), virtualized `BeginListClipper`/`EndListClipper`/`DrawClippedList`, sortable tables (`Sortable`/`SortMulti`/`Hideable`, `TableSetupColumn(..., userId)`, `TableGetSortSpecs`, `TableSetBgColor`), typed `OverlayStyleColor`/`OverlayStyleVar` enums, extended `OverlayCanvasInput` (middle/right drag, double-click, modifiers), extended Win32 keys (`F13`–`F24`, `VK_APPS`, media/browser, numpad Enter), and expanded ImPlot (`PlotBars`/`BarsXY`/`Scatter`/`Histogram`/`Heatmap`/`Stairs`/`Shaded`/`VerticalLine`/`Text`/`Annotation`, X/Y/Y2 limits, `Log10`/`Time` scales, `OverlayPlotFlags`, `Y2` secondary axis, configurable `fillAlpha`, `IsPlotHovered`/`GetPlotMousePos`).
  - **Pure-C# Game `.dds`/PNG Loader & `512` Texture Budget:** Raised dynamic texture cap from `128` → **`512`** (DX12 SRV heap `1024`, Vulkan descriptor pool `1024`) and added pure-C# `LoadGameTexture` (cached `.dds`/`.png`/`.dds.header`), `CreateTextureFromDds` (RGBA8/BGRA8/BGRX8/BC1/BC2/BC3/BC4/BC5/all 8 BC7 modes 0..7), `CreateTextureFromPng` (all 5 filters, 1/2/4/8/16-bit, PLTE+tRNS, Adam7), `TryGetTextureSize`, and `InvalidateGameTextureCache`.
  - **Official Showcase (`examples/DualMod.OverlayWorkbench/`):** End-to-end showcase demonstrating Mod-Tab Hub menus, click-through `BackgroundDrawList` markers, interactive `drawWhenHidden: true` mini HUD + `F9` passthrough hotkey, multi-axis ImPlot charts, `.dds` icon loading, sortable clipped tables with context menus + drag-drop, and namespaced control actions with clean collectible ALC unloading.
- **Pause Menu (`EscapeMenu`) `'Mods'` Button, Centralized MCM & Startup Chat Banner:**
  - Added **`StartupChatBannerService`** emitting a strictly local client-side chat greeting (`LECE v<SdkVersion> Initialized. <N> mod(s) loaded.`) once per connection session on first `AreaEntered` (resetting on `Disconnected`), using native `ChatBox::AddMessage` (`0x1796b0` on `InGameUI+0x540`, zero `C→S 0x15` network traffic) and configurable via `LECE_STARTUP_CHAT_BANNER`, `ClientHostOptions.StartupChatBannerEnabled`, or persisted MCM `"LECE Host"` preferences (`<ModsRoot>/.data/lece.host/user-settings.json`).
  - Added **`ModConfigMenuService`** & **`EscapeMenuPatcher`** composably patching `EscapeMenu.ui` and `HotCoolEscapeMenu.ui` (with automatic dynamic button injection fallback via `EscapeModsButton.ui`) to append a stock-styled **`Mods`** button immediately after `Options`, wired via `GamePanel.EscapeMenu` (`EscapeState + 0x7b0 - 0x298`).
  - Renders a Skyrim-MCM-style two-pane configuration screen (searchable mod list with version/author/status/fault badges, live editable `settings.json` controls for `bool`/`integer`/`number`/`string`/`choice`/`choices`/`range`/`group`/`when`/`renamed`, Apply/Discard/Reset to Defaults, and rebindable `IKeybindRegistry` keybinds) via Dear ImGui (`"lece.mcm.window"` + Mod-Tab Hub `"lece.mod_settings"`) on DX12/Vulkan with a full native `.ui` fallback (`ModConfigMenu.ui`) on DX11/headless, plus `mcm.state`, `mcm.open`, and `mcm.close` loopback control actions.
- **ServerBridge `1.6.0` Tier 1 Parity, Chunking, Correlated RPC & `ServerBridgeLite`:**
  - Added zero-dependency, collectible-ALC-safe **`ServerBridgeLite`** (`LocalExile.Client.ServerBridge.Lite`: `ServerBridgeLite<TClient>`, `LiteJsonCodec`, `LiteWireCodec`, `LiteChunkReassembler`, `ServerBridgeLiteSource`, plus NuGet `content/lite/ServerBridgeLite.cs`) enabling single-file Roslyn server mods to share `GatewayBridgeBus`, deduplicate `ServerHandshake`, and use `HostRuleset 0xA0` / `ChatFallback` / `NMCK` chunking / per-client scoped `RequestAsync`/`OnRequest` with zero copy-pasted protocol boilerplate.
  - Added transparent **`NMCK`** multi-frame envelope chunking and reassembly (`ServerBridgeChunkCodec` / `ServerBridgeChunkReassembler`, 22-byte big-endian header, `60,000` B `HostRuleset` slices & `1,200` B `ChatFallback` `##NM chk`/`/nm chk` slices, bounded `16 MiB` / `32` concurrent transfers / `30 s` eviction).
  - Added **`IServerModChannel`** (`session.GetChannel`, `host.GetChannel`) and bidirectional correlated **`RequestAsync<TReq, TResp>`** / **`OnRequest<TReq, TResp>`** (`__rpc_req:`/`__rpc_resp:`) with timeouts, cancellation, and remote error propagation.
  - Added three backward-compatible Tier 1 surfaces onto `IClientSession` (with default interface implementations and new `ServerCapabilities`):
    - **`IClientOverlaySession` (`session.Overlay`):** Declarative server-owned Mod-Tab Hub tabs (`RegisterOverlayTabAsync`, `UpdateOverlayTabContentAsync`, `UnregisterOverlayTabAsync`, `ServerOverlayElement` widgets/tables/plots/canvases, `OnOverlayWidgetEventAsync`), `SetOverlayVisibleAsync`, `QueryOverlayStateAsync`, chunked `CaptureScreenshotAsync`, `QueryRecentLogsAsync`, and `InvokeControlActionAsync`.
    - **`IClientGameStateSession` (`session.GameState`):** `QueryInventoryItemsAsync`, `QueryStashTabsAsync`, `SelectStashTabAsync`, `QueryItemDetailsAsync`, `QueryEntityBuffsAsync`, `QueryPlayerIdentityAsync`, `QueryActorSkillsAsync`, chunked `QueryTerrainGridAsync`, `QueryAllocatedPassivesAsync`, `QueryHoveredWorldEntityAsync`, `CloseAllPanelsAsync`, and ref-counted lifecycle events (`PlayerDied`, `PlayerRespawned`, `EntitySpawned`, `EntityRemoved`).
    - **`IClientPhase5Session` (`session.Phase5`):** Full Tier 1 gap closure across Clipboard, Chat send + filters, virtual file overlays / stock file reads / asset invalidation, GEAL invocation & builtin enumeration (`ClientGealValue`), dynamic UI control CRUD / ComboBox / TabContainer ops, local stat writes, audio channel volume & playing state, toast IDs / dismiss / clear, item filter list & selection, and camera rotation / `ScreenToWorldAsync`.
- **AssetPipeline, `.datpatch.json`, Waypoint & `nativemods` CLI (`1.6.0`):**
  - **`.datpatch.json` & `DatPatchMerger` / `Dat64TablePatcher` / `DatPatchValidator`:** Added `$lookup:TableName:RowId` stock FK resolution, incremental array operations (`DatArrayOperation`: `appendItems`, `removeItems`, `setIndex` preserving `IsInterval` 2-element pairs and zero `foreignrow[]` aliasing), full `i8`/`u8`/`i64`/`u64`/`f64` + `bool[]`/`i8[]`..`f64[]` + `IsInterval` `[min, max]` read/write/deep-clone fixes, cross-mod `modify` conflict detection (`CNF010` / `DPF006`), upfront field type & range validation (`DAT027`–`DAT031`), multi-stat `StatDescriptions` templates (`\t2 <stat1> <stat2>` via `statDescriptions` / `allocateDeadStat.additionalStats`), and safely expanded `AppendableRegistryTables` from **22 → 31** live-verified 3.29.3d pure-data tables (`+Tags`, `FlavourText`, `SoundEffects`, `UniqueStashLayout`, `ItemVisualEffect`, `DivinationCardStashTabLayout`, `HarvestCraftOptions`, `UniqueStashTypes`, `DropEffects`; `Stats` and `ItemClasses` remain strictly closed).
  - **Multi-Mod Sprite Sheet Merger & Structural Text Patcher:** Added `SpriteSheetMerger` + `nativeClient.spritePatches` (merging mod sprites into `.merged-cache/art/uiimages1.txt` with strict No-BOM UTF-16LE CRLF and `CNF011` collision detection, never wiping stock sprites when stock dir is absent) and `TextAssetPatcher` + `nativeClient.textPatches` (`InsertBefore`/`InsertAfter`/`Replace`/`ReplaceBlock`/`MergeBlock`/`Delete` for `.ui`/`.ot`/`.ao` with `TXT003` traversal guards, comment-aware `{}`/`begin..end` balance checks, and exact PoE text encodings).
  - **Unified Archives (`IGameArchiveReader`):** Added standalone `GgpkReader` (`Content.ggpk` `GGPK`/`PDIR`/`FILE`/`FREE` + transparent embedded `Bundles2/_.index.bin` mounting with unified I/O locking and bounds checks) alongside `Bundles2Reader` bounded LRU bundle/chunk caching and `ListPaths(prefix)` enumeration (`GameArchiveReader.Open`).
  - **Pure-C# Textures, PBR Meshes, VFX & FMOD `.bank` Inspection:** Added pure-C# `PureImageCodec` (PNG incl. Adam7, BMP, TGA, DDS incl. full 8-mode BC7 — zero external `magick` dependency), `DdsTextureConverter` BC4/BC5/BC7 Mode 6 + sRGB formats (`Rgba8Srgb`, `Bc1Srgb`, `Bc3Srgb`, `Bc7Srgb`), PBR normal/metallic-roughness/occlusion/emissive/`alphaCutoff` extraction in `GlbParser` & `PoeMeshHelpers.BuildMatJson`, `.pet`/`.epk`/`.trl` `VfxAssetParser`, and read-only `FmodBankInspector`.
  - **Waypoint & `nativemods` CLI Upgrades:** Fixed `WaypointModInstaller` upgrade settings overwrite via non-destructive `MergeUserSettingsOnUpgrade` (preserving user `settings.json` / `settings.user.json`, writing `settings.defaults.json`) and consolidated `StatDescriptions` preservation; upgraded `UiLayoutLinter` (`UI018` fatal error on quoted `id`, `$const` `UI020`–`UI022`, color `UI023`, `LintBytes` `ENC002`/`ENC003`); added configurable `PackageValidationOptions` and `BundleCompressionMode` (`Stored`/`Deflate`/`Brotli`) to `ModBundlePacker`; expanded `nativemods` CLI with `new overlay <ModId>` (collectible-ALC-safe `JsonObject`), `build`, `pack`, `deploy`, `watch`, and `inspect <bundles2|ggpk|datc64|mesh|bank|ctl>`.

## [1.5.0] - 2026-12-07

### Added
- **C ABI `0.8.0` (`NM_ABI_VERSION = 0x00000800`, `162` slots `0..161`, `1304 B` `NmAbiTable`, `12` `nm_overlay_*` PE exports):**
  - Vendored **Dear ImGui `1.92.9b`** (with embedded scalable `ProggyForever` vector font), **ImPlot `1.1 WIP`**, and Khronos **Vulkan-Headers `v1.4.304`**.
  - Added `LOV1` binary command-stream overlay runtime (`OverlayRuntime`) with strict bounds-checked reader, LIFO scope unwinding, fixed-capacity UTF-8-safe `InputText`, dynamic RGBA texture queue, and chain-aware Win32 `WndProc` input routing (hotkey rebind, passthrough keys, raw input mouse-up pass-through, cursor shape, and capture pairing).
  - Added **DX12** (with Agility SDK private `D3D12Core.dll` queue discovery, strong COM queue refs, HDR screenshot decode, and confirmed fence waits) and **Vulkan** (PE export-table hooks with restore/DLL pin, per-device dispatch, per-swapchain-image present semaphores, screenshot semaphore chaining, and deferred buffer teardown on timeout) rendering backends.
  - Added managed SDK `IOverlayService`, `IOverlayDraw`, and shared `RegisterTab` Mod-Tab Hub with per-renderer fault/stack rollback, ghost-frame clearing, `CanvasInput` coalescing, and `###` UTF-8 ID hashing.
  - Added opt-in loopback HTTP/JSON playtest control plane (`LECE_CTL_PORT`, default `0` = disabled) with CSPRNG bearer token, `Origin`/`Sec-Fetch-Site`/`Host` checks, header-first auth validation, game-thread marshaling, and sandboxed `<tokenDir>/screenshots/*.png` output.

## [1.4.1] - 2026-12-07

### Fixed
- **Item sockets disappearing under clang-cl builds ([#10](https://github.com/LocalExile/LocalExile-ClientExtender/pull/10), fixes [#8](https://github.com/LocalExile/LocalExile-ClientExtender/issues/8), [#9](https://github.com/LocalExile/LocalExile-ClientExtender/issues/9)):**
  - Enabled the Win64 `nm_hook_invoke_original` XMM-preserving thunk for `__clang__` (including `clang-cl`, which defines `_MSC_VER`) with `.att_syntax`, restoring `xmm0`–`xmm3` floating-point arguments and float return values in hooked functions such as `SocketOverlay::SetCellSide`.

## [1.4.0] - 2026-12-06

### Added
- **Options > Input Mod Keybind Rows ([#7](https://github.com/LocalExile/LocalExile-ClientExtender/pull/7)):**
  - Automatically renders every mod keybind registered through `IKeybindRegistry` as a native rebindable row in the game's **Options → Input** panel, allowing players to inspect and rebind mod hotkeys in-game with persisted overrides.
  - Added 8 verified `3.29.3d` / `3.29.3c` symbols to the Address Library (`455` symbols total, verified via `generate-address-table.py --check`).

### Performance
- **Cut per-frame and per-hook overhead ([#6](https://github.com/LocalExile/LocalExile-ClientExtender/pull/6)):**
  - Eliminated unnecessary per-frame managed/native crossings, lock contention, and hot-path allocations across the native shim and managed `ClientRuntime` frame tick and hook dispatch pipeline.

## [1.3.0] - 2026-11-29

### Added
- **C ABI `0.7.0` (`NM_ABI_VERSION = 0x00000700`, `150` slots `0..149`, `1208 B` `NmAbiTable`, `167` PE exports)** with zero breakage to existing `0.4.0..0.6.0` structs and `100%` source/manifest backward compatibility for `>=0.2.0..1.2.x <2.0.0` mods.
- **Ground Loot & Player Allocation (`Player+0x188`, `WorldItem+0x40..0x52`):**
  - Added `WorldItemAllocationInfo` (with `IsFreeForAll` helper), `IWorldService.GetPlayerAllocationKey(entityId = 0)`, and `IWorldService.GetWorldItemAllocation(entityId)` backed by native ABI slots `145`–`146` (`nm_world_get_player_allocation_key`, `nm_world_get_world_item_allocation`) matching retail `WorldItem::SetAlloc` / ownership expiry semantics.
- **Full `Life` / `Mana` / `EnergyShield` Pool Reservations & ES Recharge Delay (`Life+0x178..0x26b`):**
  - Added `LifePoolSnapshot`, `EntityLifePoolsSnapshot`, and `IWorldService.GetEntityLifePools(entityId = 0)` backed by native ABI slot `147` (`nm_world_get_entity_life_pools`), exposing flat reservation, signed permyriad reservation, retail-exact `TotalReserved` (`LifePool::GetTotalReserved` `0x1401f2340`), `UnreservedMax`, `RechargeDelaySeconds`, `CorpseUsable`, and `PreventCorpseSinking`.
- **Area Entry `TransitionType` (`ConnectInstance 0x27 + 0x89` → `InstanceDetails+0x84`):**
  - Added `AreaTransitionType` enum (`Exit = 0`, `TownPortal = 1`, `Waypoint = 2`, `HideoutReturn = 4`, `MapPortal = 5`, `Special = 7`), split `NmAreaInfo+0x16` (`TransitionType` + `Reserved`, unchanged `352 B`), and extended `AreaInfo`, `AreaEventArgs`, and `ClientAreaChangedEvent` with optional trailing `TransitionType` populated automatically from `GetAreaInfo()` on `AreaEntered`.
- **Player `QuestFlags` (`Player+0x1b8`) & `LeagueQuestFlags` (`Player+0x1d0`):**
  - Added `IWorldService.HasPlayerQuestFlag(flagId, isLeagueFlag = false, entityId = 0)` and `IWorldService.GetPlayerQuestFlags(isLeagueFlag = false, entityId = 0)` backed by native ABI slots `148`–`149` (`nm_world_has_player_quest_flag`, `nm_world_list_player_quest_flags`), safely decoding retail's 9-byte unaligned packed `{u8 block_index, u64 bitmask}` vector format.
- **ServerBridge Tier 1 `1.3.0` Query Parity:**
  - Added `QueryPlayerAllocationKeyAsync`, `QueryWorldItemAllocationAsync`, `QueryEntityLifePoolsAsync`, `QueryPlayerQuestFlagAsync`, and `QueryPlayerQuestFlagsAsync` to `IClientPhase2Session`, `ClientBridgeHost`, `Tier1MessageTypes`, and `ServerBridgeTier1Handler` (with default interface implementations for backward compatibility).
- **Address Library (`data/addresses/3.29.3{d,c}.json`):**
  - Added `21` binary-verified offsets (`447` symbols / `394` offsets / `18` constants; `447/447` self-parity verified via `port-address-library.py --verify-self`).
- **Simulation & Tests:**
  - Added realistic simulation helpers on `SimulatedNativeBridge` (`SetSimulatedPlayerAllocationKey`, `SetSimulatedWorldItemAllocation`, `SetSimulatedEntityLifePools`, `CreateSimulatedLifePool`, `SetSimulatedPlayerQuestFlag(s)`), `Phase6ProtocolEndpoints130Tests`, and C++20 ABI `0.7.0` shim tests (`445/445` managed tests across `13` suites + `37/37` C++20 shim tests).

## [1.2.4] - 2026-11-28

### Fixed
- **League screen layout ([#3](https://github.com/LocalExile/LocalExile-ClientExtender/pull/3)):** Kept stock league-card checkboxes (Hardcore, Solo Self-Found, Ruthless) visible when a mod adds a mode via `RegisterLeagueCardMode`, laying out league cards in their own coordinate space.

## [1.2.3] - 2026-11-28

### Fixed
- **Windows client mod stability & native shim guards ([#1](https://github.com/LocalExile/LocalExile-ClientExtender/pull/1), [#2](https://github.com/LocalExile/LocalExile-ClientExtender/pull/2)):** Fixed `version.dll` proxy exports, preserved button/checkbox event handlers across UI root changes, guarded only game-module C++ exceptions inside `nm_call_guarded`, fixed generated `.ui` formatting for slot buttons/toasts/tooltips, and restored game-thread client mod loading + handshake retries.

## [1.2.2] - 2026-11-28

### Changed
- **LECE branding & self-contained `Client/Mods/` layout:** Rebranded to **LECE (LocalExile Client Extender)** with `LECE_*` environment variable aliases (retaining `NATIVEMODS_*` compatibility) and self-contained `Client/Mods/` loading directly beside the game client.

## [1.2.1] - 2026-11-28

### Fixed
- Exported `GetFileVersionInfoW` in `version.dll` proxy and prevented dual-side manifests from falling back to the server assembly for data-only client mods.

## [1.2.0] - 2026-11-27

### Added
- **Phase 5 (`1.2.0` / C ABI `0.6.0`):** Opt-in `u32` stack deserialization & millions formatting (`IStackExtensionService`), compact 6-socket icon scaling (`SetCompactSocketsEnabled`), live world VFX & transformed client-only object spawning (`PlayEffect`, `CreateClientObjectEx`), 3D spatial FMOD audio (`PlaySoundAtPosition`, `SetChannelPosition`), `ICameraService.TryWorldToUiPosition`, Tier 1 `IClientPhase4Session`, `.fmt`/multi-bone `.ast`/rigged `.smd` 3D mesh pipeline, **22** appendable `.datc64` tables, and native opt-in Waypoint integration.
