# Universal PE32+ Patcher & Native Script Extender Shim

This guide covers the two native-boundary layers of NativeMods:

1. **`src/LocalExile.Client.Patcher/`** — Cross-platform `.NET 10` PE32+ import-table patcher library and CLI.
2. **`src/native-shim/`** — C++20 Win64 script extender (`LocalExile.ClientHost.dll`, optional `version.dll` proxy) and its public C ABI (`include/nativemods_abi.h`).

---

## 1. Universal PE32+ Patcher (`LocalExile.Client.Patcher`)

### CLI Usage

```bash
dotnet run --project src/LocalExile.Client.Patcher -- <command> [options]
```

Exact commands and flags implemented in `Program.cs`:

```text
check <exe> [--addresses <dir>] [--allow-synthetic] [--dll <name>] [--json]
patch <exe> [--output <out>] [--dll <name>] [--anchor <sym>] [--addresses <dir>] [--allow-synthetic] [--backup]
patch --proxy-dll --client-dir <dir> --proxy-source <dll> [--host-source <dll>] [--proxy-name version.dll]
verify <exe> [--dll <name>] [--addresses <dir>]
verify --proxy-dll --client-dir <dir>
unpatch <exe> [--output <out>]
unpatch --proxy-dll --client-dir <dir>
dump-addresses [--build <version|build-number>] [--category <cat>] [--addresses <dir>] [--json]
```

| Command | Behavior |
|---|---|
| `check` | Parses PE32+ headers (`Pe32PlusImage`), identifies build via `BuildMatchKind` (`ExactStockSha256`, `LocalExileKeyPatched329` via code signatures, the PE timestamp and the application global address, or `SyntheticAllowed`), inspects section count, header slack, existing imports, and Authenticode signature (`SecurityDir`). |
| `patch` | Appends a new `.nmimp` section relocating and extending the import descriptor array with `LocalExile.ClientHost.dll` (`LocalExileClientHost_ImportAnchor`), recomputes PE checksum, and embeds an `NMUNPAT1` reversible metadata record. Idempotent if the DLL is already imported. With `--proxy-dll`, deploys `version.dll` + `.nativemods-proxy.json` manifest instead. |
| `verify` | Confirms PE32+ validity, presence of the `LocalExile.ClientHost.dll` import descriptor, and `NMUNPAT1` unpatch metadata (or verifies `.nativemods-proxy.json` SHA-256 hashes in `--proxy-dll` mode). |
| `unpatch` | Reads the embedded `NMUNPAT1` record inside `.nmimp` and restores the executable **byte-for-byte** to its exact original SHA-256 (including any trailing EOF Authenticode signature bytes), requiring no external `.bak` file. |
| `dump-addresses` | Loads `data/addresses/` via `AddressLibraryCatalog` and dumps symbols for a game version or a numeric build, with an optional `--category` filter and `--json` output. Use `--build 328126` for the hotfix. Both `--build 3.29.3c` and `--build 327984` select the initial release. |

### Library API (`LocalExile.Client.Patcher`)

| Type | Key Members |
|---|---|
| `ClientPatcher` | `CheckBytes`, `PatchBytes`, `PatchFile`, `VerifyBytes`, `UnpatchFile`, `DeployProxyDll`, `VerifyProxyDll`, `RemoveProxyDll`; constants `DefaultHostDllName = "LocalExile.ClientHost.dll"`, `DefaultImportAnchorSymbol = "LocalExileClientHost_ImportAnchor"`, `DefaultProxyDllName = "version.dll"`, `PatchSectionName = ".nmimp"`, `ProxyManifestFileName = ".nativemods-proxy.json"`. |
| `AddressLibraryCatalog` | `LoadFromDirectory`, `LocateDefaultDirectory`, `GetByGameVersion`, `GetByBuildNumber`, `MatchExecutableSha256`, `MatchByVerifiedCodeSignatures`. |
| `Pe32PlusImage` | `Parse`, `ReadImportDescriptors`, `TryRvaToFileOffset`, `HeaderSlackBytes`, `SecurityDirectory`, `Sha256Hex`. |
| Result Records | `CheckResult`, `PatchOptions`, `PatchResult`, `VerifyResult`, `UnpatchResult`, `ProxyDeploymentManifest`. |

### Import-Table Patching vs. `version.dll` Proxy Fallback

| Aspect | Import-Table Patching (Primary) | `version.dll` Proxy Fallback (`--proxy-dll`) |
|---|---|---|
| **How it loads** | Consumes 40 of the verified **136 bytes of PE header slack** (`SecTableEnd = 0x378`, `SizeOfHeaders = 0x400`) to add `.nmimp`, relocates all existing import descriptors, and appends `LocalExile.ClientHost.dll` importing `LocalExileClientHost_ImportAnchor`. | Deploys `version.dll` (built from `src/native-shim/src/version_proxy.cpp`) + `.nativemods-proxy.json` beside `Game.patched.exe` to forward standard Win32 `VERSION.dll` exports and load `LocalExile.ClientHost.dll`. |
| **LocalExile compatibility** | Recognizes both unpatched 3.29 stock builds (`ExactStockSha256`) and `GameServer.Auth`-patched copies (`LocalExileKeyPatched329`). | Zero edits to `Game.patched.exe`. |
| **Authenticode (`SecurityDir`) & `BoundImportDir`** | Captures any trailing EOF Authenticode bytes (`0x2958` B at `0x4bb4c00` on `Game.exe`) into `NMUNPAT1` inside `.nmimp`, clears `SecurityDir`/`BoundImportDir` safely while patched, and restores the exact original bytes & SHA-256 on `unpatch`. | Untouched. |
| **Linux / Proton** | Works out of the box under Wine/Proton with zero environment variables. | Requires `WINEDLLOVERRIDES="version=n,b"` (printed by `patch --proxy-dll`). |

---

## 2. Native Script Extender Shim (`src/native-shim/`)

### Public C ABI (`include/nativemods_abi.h`)

- **ABI Version:** **`0.12.0`** (`NM_ABI_VERSION = 0x00000C00u`), Win64 / `__cdecl` (`NM_CALL`).
- **Import Anchor:** `NM_API void NM_CALL LocalExileClientHost_ImportAnchor(void)` — anchor export referenced by the `.nmimp` import descriptor so the Windows/Wine loader eagerly maps `LocalExile.ClientHost.dll`.
- **Managed Entry Point:** `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])] public static int LocalExile.Client.Host.NativeEntryPoint.Initialize(nint abiTablePtr)` receives a `const nm_abi_table_t*` (`struct_size = 1936`, `abi_version = 0x00000C00u`, and **`241` function-pointer slots `0..240`**; **`303` DLL exports** in `src/native-shim/src/LocalExile.ClientHost.def`, including `nm_files_hot_reload_all` and the `.def`-only `nm_read_original_code`, `nm_patch_code`, `nm_player_poll_action_events`, `nm_tooltip_invalidate_hovered`, `nm_ui_create_window_with_ids`, `nm_ui_create_control_by_name`, `nm_ui_set_font`, `nm_ui_set_control_color`, `nm_ui_measure_text`, `nm_ui_set_button_state_image`, `nm_ui_set_text_align`, `nm_ui_set_background_texture`, `nm_ui_set_border_sprites`, `nm_ui_set_auto_size`, `nm_ui_textbox_set_empty_text`, `nm_ui_combobox_is_open`, `nm_ui_combobox_close_dropdown`, `nm_ui_combobox_get_drop_height`, `nm_ui_combobox_set_drop_height`, `nm_ui_tab_container_set_colors`, `nm_atlas_cluster_register_also_grant`, `nm_atlas_cluster_clear_also_grants`, `nm_atlas_cluster_register_empty_node_rewrite`, `nm_atlas_cluster_clear_empty_node_rewrites`, `nm_atlas_cluster_set_marker_stat_id`, `nm_atlas_cluster_get_marker_stat_id`, `nm_atlas_set_renderer_skip_vtable`, `nm_screens_get_state_ex`, `nm_custom_stash_get_active_page`, `nm_custom_stash_apply_layout`, and `nm_custom_stash_clear_layout`).
- **Verified C ABI Struct Sizes (64-bit C++ `static_assert` & C# `LayoutKind.Sequential` parity):**
  - `nm_abi_table_t` / `NmAbiTable`: **1936 bytes** (`241` function pointers, strictly backward-appended across `0.2.0` `0..68`, `0.3.0` `69..88`, `0.4.0` `89..106`, `0.5.0` `107..138`, `0.6.0` `139..144`, `0.7.0` `145..149`, `0.8.0` `150..161` [`12` `nm_overlay_*` slots], and **`0.9.0` `162..223`**: Stage 1 `162..200` [UI/Rich Controls/Split/Cosmetics, FMOD 3D audio, Inventory/Stash/Extra Item, WorldEntityExtra/Labels/EntityLifecycle, PanelHandles/`chat_add_local`, CameraEx/Overrides, ItemFilter list/select/parse/sound, StatChanged callback, GEAL stock builtins, `lookup_offset`/`lookup_constant`], Stage 2 `201..222` [Deep Item details/mods/sockets, Entity Buffs + live callbacks, Player identity/lifecycle + Actor state/skills/deployed objects, Terrain walkability/height/MinimapIcons, Character & Atlas Passive Trees + search, Monster mods, GroundEffects, P2 InGameUI panels, Read-only S→C / C→S stock packet & `0x02C9`/`0x02CA` ruleset observers], and slot **`223`** [`files_oodle_decompress`, fuzz-safe Oodle decompression up to `16 MiB` without `rawAccess`]).
  - ABI `0.10.0` appends nine action services at slots `224..232` for aliases, factory queries, lifecycle callbacks, presentation overrides and diagnostics. The structs are `nm_projectile_policy_t` (16 bytes), `nm_animation_override_t` (80 bytes) and `nm_action_diagnostics_t` (56 bytes).
  - ABI `0.11.0` appends seven live-effect, bone-position, and shader-diagnostic services at slots `233..239` (`world_play_effect_ex`, `world_effect_set_transform`, `world_effect_set_param`, `world_effect_stop`, `world_preload_effect`, `set_shader_diag_callback`, `world_get_bone_world_position`).
  - ABI `0.12.0` appends slot `240` (`files_hot_reload_all` / `nm_files_hot_reload_all`) invoking the game's 0-arg `files.hot_reload_all` (`0x1011270`) under the SEH exception wall with prologue byte verification and a thread-local `pass_a` re-entrancy guard (since `0x1011270` spin-waits on `JobSystem::in_flight_jobs == 0`, calling it inside the `pass_a` job would self-deadlock).
  - `nm_host_info_t` / `NmHostInfo`: **120 bytes** · `nm_symbol_info_t`: **48 bytes** · `nm_game_alloc_header_t`: **16 bytes** · `nm_exception_info_t`: **528 bytes**
  - Phase 1 (`0.3.0`) structs: `nm_screens_state_t` (**280 B**, `NM_PANEL_ESCAPE_MENU = 1u << 17` in `0.9.0`), `nm_input_event_t` (**40 B**), `nm_item_snapshot_t` (**448 B**), `nm_hover_state_t` (**952 B**)
  - The optional `nm_screens_get_state_ex` export fills the same screen snapshot and a separate `nm_screens_extra_t` (**16 B**) in one pass. The extra fields carry the active stash tab flags and encounter mercenary panel handle. Visibility uses `NM_PANEL_MERCENARY_ENCOUNTER = 1u << 18`. With an older shim the host uses the original table entry, the flags default to zero and the encounter panel is unavailable.
  - Phase 2 (`0.4.0`) structs: `nm_world_entity_query_t` (**160 B**), `nm_world_entity_snapshot_t` (**760 B**), `nm_stat_entry_t` (**8 B**), `nm_area_info_t` (**352 B**, `+0x16 transition_type` / `+0x17 reserved` in `0.7.0`), `nm_item_filter_state_t` (**784 B**), `nm_item_filter_result_t` (**72 B**), `nm_camera_state_t` (**120 B**)
  - Phase 4 (`0.5.0`) structs & constants: `nm_affinity_target_t` (**4 B**), `nm_affinity_route_result_t` (**32 B**), `nm_native_ruleset_callbacks_t` (**64 B**), `nm_custom_ui_control_callbacks_t` (**32 B**), `NM_RULESET_FIRST_FREE_NATIVE_ID = 0xAEu`, `NM_AFFINITY_MAX_TARGETS = 4u`
  - Phase 6 (`0.7.0`) structs: `nm_world_item_allocation_t` (**32 B**), `nm_life_pool_t` (**28 B**), `nm_life_pools_t` (**96 B**)
  - Overlay (`0.8.0`) structs: `nm_overlay_state_t`, `nm_overlay_config_t` (`LOV1` binary command stream)
  - Phase 6 (`0.9.0`) structs (zero hidden padding): Stage 1 `nm_inventory_info_t` (**24 B**), `nm_item_extra_t` (**32 B**), `nm_stash_tab_info_t` (**160 B**), `nm_world_entity_extra_t` (**168 B**), `nm_world_label_state_t` (**32 B**), `nm_screens_panels_ex_t` (**112 B**), `nm_camera_state_ex_t` (**240 B**), `nm_camera_override_t` (**32 B**), `nm_item_filter_entry_t` (**400 B**); Stage 2 `nm_item_details_t` (**320 B**), `nm_item_mod_t` (**192 B**), `nm_item_sockets_t` (**80 B**), `nm_buff_info_t` (**240 B**), `nm_player_identity_t` (**104 B**), `nm_actor_state_t` (**64 B**), `nm_actor_skill_t` (**112 B**), `nm_deployed_object_t` (**16 B**), `nm_terrain_info_t` (**40 B**), `nm_minimap_icon_t` (**112 B**), `nm_passive_tree_state_t` (**48 B**), `nm_ground_effect_t` (**40 B**), `nm_screens_panels_p2_t` (**88 B**)
- **`HookEngine` & Phase 4/5/6 Win64 ABI Safety Rules (`64/64` Linux / `66/66` Wine C++20 shim tests + `run_overlay_160_selftests`):**
  - **Publish-Before-Live `HookOriginal<FnT>`, Thread-Freeze `patch_prologue` & Call-in-Prologue Relocation (`1.6.0`, `PR #22` & `PR #24`):** `HookEngine` release-publishes `*out_trampoline` / `*out_original_fn` strictly *before* detours or vtable slots go live (applied across `live_engine_hooks`, `phase2_services`, `overlay_dx12`, `overlay_vulkan` 12-export + Streamline IAT hooks, and `client_host_shim` frame hook), serializes native-Windows prologue rewrites with thread freeze (`NtGetNextThread` + `SystemProcessInformation`, 2-pass RIP relocation & rollback — bypassed automatically under Wine/Proton via `ntdll!wine_get_version` to prevent `SuspendThread(SIGUSR1)` + `NtQuerySystemInformation` glibc arena AB-BA deadlocks) and strong OOM rollback, handles `E8 rel32` calls inside hooked prologues via `classify_prologue_calls`, CET `user_shadow_stack_enabled` detection, 5-byte `E9` hops, and flags-preserving emulated final `E8`, and exposes `.def`-only `nm_read_original_code` for pre-hook byte scanning (`PR #16`).
  - **MSVC / `clang-cl` `/EHa` Exception Wall (`1.6.0`, `PR #20`):** `exception_wall.cpp` shares `__declspec(noinline)` `run_guarded_cpp_inner` with `invoke_seh_wall` (no `catch(...)` under MSVC `/EHa` so SEH faults still reach `__except`), preserving C++ `std::exception::what()` messages on `clang-cl` and MSVC while catching AV, bad-address calls, and stack overflow.
  - Shared Pre/Post hook chains (`install_inline_chain`) register DWARF `.eh_frame` / Win64 `RUNTIME_FUNCTION`+`UNWIND_INFO` unwind tables, preserve `xmm0`–`xmm3` floating-point args/returns under both MSVC and `clang-cl` (`1.4.1`), and verify multi-chain `expectedBytes` tails beyond `stolen_len` directly against live unpatched memory.
  - **`> 8`-arg Win64 limit:** `install_inline_chain` forwards at most `8` arguments (`args[0..7]`). Any native target taking `> 8` Win64 arguments — such as 10-arg `world.client_world_init_area` (`0x141653ee0`) — MUST use a typed raw `hooks.install_inline` detour forwarding all parameters (`a0..a9`).
  - **Slab-pool control teardown & vtable guards:** `ui_destroy_control` calls `Control::ReleaseOrDestroy` (`0x18b6810`) for slab-pooled controls (`[control + 0x08] != 0`) instead of `vtbl[8]`. `ui_label_set_color` and `ui_get_text` guard virtual dispatch strictly by `classify_vtable_rva`.
  - **16-Byte Alignment for `movaps` (`GealBuiltinEntry` & Game-Bound Structs):** `geal.builtin_register_entry` (`0x141de9780`) loads entries via `movaps xmm0, XMMWORD PTR [rdi]`. `GealBuiltinEntry`, `GealRegisterCtx`, `ImageHandle16`, `GealCompiledArgSlot`, and stack `MsvcWString`/`MsvcStdString`/`MsvcStdFunc64` structs passed to game functions MUST carry `alignas(16)`.
  - **Exact 7-Slot MSVC `std::_Func_base` Vtable Layout:** All shim functors (`g_geal_void_impl_vtable[7]`, `g_geal_value_impl_vtable[7]`, `g_custom_ui_impl_vtable[7]`) match VS2019 `0x143031688` (`[0]=_Copy`, `[1]=_Move`, `[2]=_Do_call`, `[3]=_Type`, `[4]=_Delete_this`, `[5]=_Get`, `[6]=~_Func_base(flags)`).
  - **Flat 16B `ObjectType` Component Table Scan (`0.9.0`):** `components.map_lookup` (`0x157210`) hashes and compares `const char*` pointer identity against `Game.exe` `.rdata` literals rather than string contents. The shim scans `[obj_type+0x28..+0x30]` directly in 16-byte `{ const char* name; int32_t comp_idx; }` steps via `std::strcmp` (`Phase6Services::find_component_index_in_flat_table`) for `"Shield"`, `"Functions"`, `"Projectile"`, etc.
  - **FMOD 3D Orthogonalization, Terrain Walk Layers & Packet Observer Lock Hygiene (`0.9.0`):** `LiveAudioManager` initializes FMOD Core 2.03 with default left-handed mode (`FMOD_INIT_NORMAL = 0x0`, keeping that flag on `FMOD_OUTPUTTYPE_NOSOUND` fallback) and `LiveAudioManager::set_listener_3d_attributes` Gram-Schmidt orthogonalizes `up` against `fwd` (avoiding `FMOD_ERR_INVALID_VECTOR` (`36` / `0x24`) on PoE's ~45°-pitched camera, and returning an error status when `FMOD_System_Set3DListenerAttributes` fails; listener `up = (0, 0, -1)` matches PoE's Z-down left-handed camera basis across all three axes — `right = cross(up, fwd)`, `up_ortho = cross(fwd, right)`, `fwd = eye_to_look` — with zero elevation flip); `world.terrain_get_bilinear_height` (`0x1d88270`) takes `(void* grid, const float xy[2])` and walkability queries strictly bound `layer < 2` (`0` = ground, `1` = projectile); S→C packet observation guards against `SocketStream` ring-buffer reallocation (`ring_begin0`/`ring_end0`), while C→S observation brackets `network.socket_send_locked` (lock-free) with lock-free fixed-TLS accumulation in `network.socket_write` (SRW lock `stream+0x248` held).

#### Exported C API Surface

| Group | Functions | Notes |
|---|---|---|
| **Info & Symbols** | `nm_get_abi_table`, `nm_get_host_info`, `nm_lookup_symbol`, `nm_get_symbol_at`, `nm_verify_bytes` | Resolves RVAs against the loaded `image_base` (`DYNAMIC_BASE` safe) and verifies hex byte patterns with `??` wildcards. |
| **Hooks** | `nm_install_inline_hook`, `nm_install_inline_hook_at`, `nm_install_vtable_hook`, `nm_remove_hook`, `nm_read_original_code`, `nm_patch_code` (both `.def`-only) | Byte-verified x64 inline detours + trampolines (`NM_HOOK_INLINE_DETOUR`) with publish-before-live slots, thread-freeze RIP relocation, call-in-prologue handling, vtable slot swaps (`NM_HOOK_VTABLE_SLOT`), original pre-hook byte reads, and in-place replacement of whole instructions, all or none, only under that thread freeze (`nm_patch_code`; not supported under Wine/Proton). |
| **Frame & Queue** | `nm_register_frame_callback`, `nm_unregister_frame_callback`, `nm_enqueue_main_thread`, `nm_drain_main_thread_queue` | Drains queued work on the game thread at `StateStack::PassA` (`0x1528fbf`) with fallback draining when the state stack is empty. |
| **Exception Wall** | `nm_call_guarded` | Catches Win64 SEH and MSVC/`clang-cl` `/EHa` C++ exceptions (`NM_MSVC_CXX_EXCEPTION_CODE = 0xE06D7363`), preserving `what()` and populating `nm_exception_info_t`. |
| **Game Allocator** | `nm_game_alloc`, `nm_game_free` | Uses the client slab allocator (`0x2c8cf60` / `0x2c8ca30`) with packed 16-byte `nm_game_alloc_header_t` (`u64 size; u32 reserved0; u8 log2_align; u16 tag; u8 reserved1`; `NM_DEFAULT_ALLOC_TAG = 0x0500` → `0x00050004`), `size + alignment` overflow checks, and `header->log2_align` free guards. Never CRT-free game memory. |
| **File Overlay & Oodle** | `nm_register_file_overlay`, `nm_unregister_file_overlay`, `nm_resolve_file_overlay`, `nm_files_oodle_decompress` (ABI slot `223`), `nm_files_hot_reload_all` (ABI slot `240`) | Bridges native read-result swaps to `IFileOverlayService`, provides fuzz-safe Oodle decompression (`16 MiB` cap, 64 B Kraken slack, mutex-pooled 4 MiB scratch, fault latch) without `rawAccess`, and exposes guarded full-asset hot-reload (`files.hot_reload_all`, `0x1011270`). |
| **Channels** | `nm_register_ruleset_handler`, `nm_unregister_ruleset_handler`, `nm_send_ruleset_packet`, `nm_register_chat_channel_handler`, `nm_unregister_chat_channel_handler`, `nm_send_chat_line` | Primary HostRuleset (`0x02C9`/`0x02CA`, max `0xFFFF`) and ChatFallback (`0x0017` `"##NM "` / `0x0015`). |
| **Inbound Dispatch & Lifecycle** | `nm_dispatch_ruleset_rx`, `nm_dispatch_chat_rx`, `nm_set_packet_tx_override`, `nm_bootstrap_managed_host`, `nm_initialize_for_build`, `nm_shutdown` | Internal hook dispatchers, host-side test overrides, deferred CoreCLR bootstrapper, and lifecycle control. |

#### Core ABI Enums

- **`nm_build_id_t`**: `NM_BUILD_UNKNOWN = 0`, `NM_BUILD_3_29_3C_327984 = 1`, `NM_BUILD_3_29_3C_328126 = 2`, `NM_BUILD_3_29_3D_328228 = 3`, `NM_BUILD_SYNTHETIC = 0x7FFF`.
- **`nm_status_t`**: `NM_OK = 0`, `NM_ERR_INVALID_ARG = -1`, `NM_ERR_NOT_INITIALIZED = -2`, `NM_ERR_UNSUPPORTED_BUILD = -3`, `NM_ERR_SYMBOL_NOT_FOUND = -4`, `NM_ERR_SYMBOL_UNVERIFIED = -5`, `NM_ERR_BYTE_MISMATCH = -6`, `NM_ERR_HOOK_ALREADY_INSTALLED = -7`, `NM_ERR_HOOK_NOT_FOUND = -8`, `NM_ERR_ALLOC_FAILED = -9`, `NM_ERR_GAME_EXCEPTION = -10`, `NM_ERR_BUFFER_TOO_SMALL = -11`, `NM_ERR_QUEUE_FULL = -12`, `NM_ERR_RUNTIME_BOOT_FAILED = -13`, `NM_ERR_NOT_SUPPORTED_ON_PLATFORM = -14`, `NM_ERR_PAYLOAD_TOO_LARGE = -15`, `NM_ERR_ALREADY_EXISTS = -16`, `NM_ERR_NOT_FOUND = -17`, `NM_ERR_INVALID_DATA = -18`.
- **`nm_host_flags_t`**: `NM_HOST_FLAG_NONE`, `NM_HOST_FLAG_INITIALIZED`, `NM_HOST_FLAG_FRAME_HOOK_ARMED`, `NM_HOST_FLAG_CORECLR_BOOTING`, `NM_HOST_FLAG_CORECLR_BOOTED`, `NM_HOST_FLAG_PROXY_MODE`, `NM_HOST_FLAG_SIMULATED`, `NM_HOST_FLAG_FILE_HOOKS_ARMED` (set once all five live file hooks and the path-hash lookup are armed).
- **`nm_symbol_kind_t`**: `NM_SYM_CODE = 0`, `NM_SYM_DATA = 1`, `NM_SYM_VTABLE = 2`, `NM_SYM_IMPORT_SLOT = 3`, `NM_SYM_GLOBAL_REF = 4`.
- **`nm_symbol_status_t`**: `NM_SYM_STATUS_UNVERIFIED = 0`, `NM_SYM_STATUS_STATIC_VERIFIED = 1`, `NM_SYM_STATUS_LIVE_VERIFIED = 2`, `NM_SYM_STATUS_DOC_VERIFIED = 3`, `NM_SYM_STATUS_CODE_SHARED = 4`.

---

## 3. CoreCLR Boot Sequence & Runtime Mitigations

1. **Minimal `DllMain`:** Never invoke `hostfxr`, allocate managed objects, or perform heavy I/O inside `DllMain` (avoids Windows/Wine loader-lock deadlocks).
2. **Build recognition & expected-byte verification:** Matches the loaded client against 3.29.3c / 3.29.3d; unknown builds leave the client stock.
3. **Private Win64 .NET 10 runtime:** Neither Proton prefixes (`data/wine-prefix`) nor self-contained LocalExile Windows releases include a shared Windows .NET 10 runtime, so `Client/nativemods-host/` ships a private self-contained `win-x64` runtime (`hostfxr.dll`, `coreclr.dll`, `LocalExile.Client.Host.dll`).
4. **`DeadlockDetector` (`0xe3ed10`) mitigation:** `nm_bootstrap_managed_host` initializes `hostfxr`/CoreCLR asynchronously off the game thread, then hands `nm_abi_table_t*` to `LocalExile.Client.Host.NativeEntryPoint.Initialize` on the first frame tick (workstation concurrent GC keeps pauses minimal).
5. **SEH & Wine/Proton safety:**
   - Every native-to-game invocation passes through `nm_call_guarded` so MSVC C++ exceptions (`0xE06D7363`) are caught before the game's unhandled-exception filter.
   - Managed code on the game thread executes strictly inside bounded bridge calls.
   - Because `0x1528fbf` is skipped while the state stack is empty, queued tasks use a fallback drain mechanism during startup/transitions.

---

## 4. Building & Testing the Native Shim (`src/native-shim/CMakeLists.txt`)

### Linux Host-Side Unit Tests

```bash
cmake -S src/native-shim -B build/native-shim -DCMAKE_BUILD_TYPE=Release
cmake --build build/native-shim
ctest --test-dir build/native-shim --output-on-failure
```

### Windows x64 Native MSVC Build (`LocalExile.ClientHost.dll` + `version.dll`)

```bash
cmake -S src/native-shim -B build/native-shim-win64 -G "Visual Studio 17 2022" -A x64
cmake --build build/native-shim-win64 --config Release
```

### Linux → Windows x64 Cross-Compile (requires `mingw-w64-gcc` sysroot)

```bash
cmake -S src/native-shim -B build/native-shim-win64 \
  -DCMAKE_SYSTEM_NAME=Windows \
  -DCMAKE_C_COMPILER=x86_64-w64-mingw32-gcc \
  -DCMAKE_CXX_COMPILER=x86_64-w64-mingw32-g++ \
  -DCMAKE_BUILD_TYPE=Release
cmake --build build/native-shim-win64
```
