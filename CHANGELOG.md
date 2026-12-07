# Changelog

All notable changes to **LECE (LocalExile Client Extender)** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **`HookOriginal` raw-hook slot:** `IRawMemory.InstallHook(..., HookOriginal original, ...)` and `IRawMemory.InstallVtableHook(..., HookOriginal original)` hand a pointer-aligned native slot to the shim, which fills it with the trampoline / previous vtable entry before the detour goes live, so a game thread entering the detour during the install reads a valid original through `HookOriginal.Value`. A slot serves one live hook at a time (a second install throws `InvalidOperationException`). The slot's native memory is never freed or cleared: after the hook is removed or the slot disposed, `Value` keeps the last original (each instance costs one pointer-sized allocation for the life of the process). The original it points to stays callable for at least the shim's 50 ms retire grace period after removal, so a detour entered just before the removal can still call it. `Dispose` only stops further installs. Mod-scoped installs register each slot once (re-installs don't grow the unload list) and retire it on mod unload, after the hook is removed. The new members are default interface methods, so existing `IRawMemory` implementations keep compiling.

### Changed
- The `out nint` raw-hook overloads are unchanged but documented as racy unless the `out` argument is the field the detour reads (`out var t; s_orig = t;` can call a null or stale original). Prefer `HookOriginal`.
- `NativeShimBridge.InstallInlineHook` / `InstallVtableHook` no longer zero the `out` storage before the call; the shim writes it only on success, so a failed install leaves the caller's field (which a detour may still read) untouched.

### Fixed
- **Raw and internal hooks published their original after the detour went live.** A game thread entering the detour during the install could call a null or stale original (mod detours crashed; the shim's own file-system, `ClientWorld::InitArea` and textbox hooks silently skipped the game function; the 1.5.0 DX12 `Present` / `Present1` / `ExecuteCommandLists` detours could call null on the render thread). The hook engine now release-stores the trampoline / previous vtable entry into the caller's slot before the hook goes live, and only on success; the managed bridge passes the caller's `out` storage straight through. The DX12 originals are atomic.
- **Prologue rewrite with other threads frozen.** Writing (and restoring) the 14-byte jump at the start of a hooked function now suspends the other threads of the process, moves any thread whose instruction pointer is inside the rewritten bytes, and fails the install with `NM_ERR_ALLOC_FAILED` (bytes untouched, no thread moved) if a thread cannot be enumerated, suspended or inspected or the page cannot be made writable; a failed restore keeps the hook chain. Threads that the thread enumeration silently skips are caught by a cross-check against the kernel's thread list; a thread created during the freeze is suspended too (except one created after the final check, while the frozen threads are inspected and moved, which takes a few ms with hundreds of threads (more under load); such a thread starts in thread setup code, far from the target), and only a thread that cannot be opened fails the install. The reason for a failed rewrite is logged.
- **Inline hook on a function that calls another within its first 14 bytes.** A thread inside that call while the hook was installed returned into the middle of the new jump, and one inside it when the hook was removed returned into the freed trampoline. The hook now writes a 5-byte jump that ends at or before the call's return address; when the call itself is overwritten, the trampoline's copy of it returns to the original code, so every return address stays valid. Where that is not possible (an indirect call, one followed by other overwritten instructions or one into the overwritten bytes, CET user shadow stacks enforced, no trampoline within ±2 GiB) the hook is installed as before and a warning is logged.
- **Out of memory during a hook install or removal** returns `NM_ERR_ALLOC_FAILED` and rolls the hook back instead of letting a C++ exception cross the C ABI (process abort).
- **Vulkan overlay:** the real `vkGetInstanceProcAddr` / `vkGetDeviceProcAddr` are stored before the `vulkan-1` export is redirected, so an early call through the redirected export no longer finds them null.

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
