#include "nativemods_abi.h"

#include "action_services.hpp"
#include "address_table.hpp"
#include "atlas_cluster_jewels.hpp"
#include "atlas_widgets_patch.hpp"
#include "coreclr_bootstrap.hpp"
#include "custom_stash_tab.hpp"
#include "exception_wall.hpp"
#include "extreme_trace.hpp"
#include "frame_queue.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "live_audio.hpp"
#include "live_engine_hooks.hpp"
#include "overlay_and_channels.hpp"
#include "overlay_runtime.hpp"
#include "passive_tree_patch.hpp"
#include "passive_tree_class_patch.hpp"
#include "phase1_services.hpp"
#include "phase2_services.hpp"
#include "phase4_services.hpp"
#include "phase5_services.hpp"
#include "phase6_services.hpp"
#include "shim_logger.hpp"
#include "xinput_throttle.hpp"

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#endif

namespace nativemods {

namespace {

struct ShimState {
    // Cleanup can call foreign code that joins another shutdown/reinit thread.
    // Reject overlapping transitions before quiescing actions or taking init_mutex.
    std::mutex          transition_mutex;
    std::mutex          init_mutex;
    HookStartup         startup;
    std::atomic<bool>   initialized{false};
    nm_build_id_t       build_id = NM_BUILD_UNKNOWN;
    uint32_t            flags = NM_HOST_FLAG_NONE;
    uint64_t            image_base = 0;
    uint32_t            image_size = 0;
    char                exe_sha256[65] = {};

    HookEngine          hooks;
    GameAllocator       allocator;
    FrameQueue          frame_queue;
    OverlayAndChannels  channels;
    LiveAudioManager    audio;
    LiveEngineHooks     live_hooks;
    Phase1Services      phase1;
    Phase2Services      phase2;
    Phase4Services      phase4;
    Phase5Services      phase5;
    Phase6Services      phase6;
    CoreClrBootstrapper clr;

    nm_hook_handle_t    frame_hook_handle = NM_HOOK_INVALID;
    void*               frame_stub_page = nullptr;
};

// Heap-held so that process exit runs no destructor: a thread terminated by then may still hold one of these
// locks. A dynamic unload deletes it after the orderly shutdown (DllMain).
ShimState& state() {
#if defined(_WIN32)
    static ShimState* const instance = new ShimState;
    return *instance;
#else
    static ShimState instance;
    return instance;
#endif
}

// Increment before testing initialized. Teardown closes admission before it
// checks the count and fails fast instead of waiting under init_mutex.
std::atomic<uint32_t> g_active_work{0};
thread_local uint32_t t_work_depth = 0;
#if defined(_WIN32)
std::atomic<bool> g_in_dll_detach{false};
#endif

} // namespace

ActiveWork::ActiveWork() noexcept {
    ++g_active_work;
    ++t_work_depth;
    admitted_ = state().initialized;
}
ActiveWork::~ActiveWork() { --t_work_depth; --g_active_work; }

LiveAudioManager& shim_audio_for_tests() { return state().audio; }

namespace {

const nm_abi_table_t kAbiTable = {
    sizeof(nm_abi_table_t),
    NM_ABI_VERSION,
    &nm_get_host_info,
    &nm_lookup_symbol,
    &nm_get_symbol_at,
    &nm_verify_bytes,
    &nm_install_inline_hook,
    &nm_install_inline_hook_at,
    &nm_install_vtable_hook,
    &nm_remove_hook,
    &nm_register_frame_callback,
    &nm_unregister_frame_callback,
    &nm_enqueue_main_thread,
    &nm_drain_main_thread_queue,
    &nm_call_guarded,
    &nm_game_alloc,
    &nm_game_free,
    &nm_register_file_overlay,
    &nm_unregister_file_overlay,
    &nm_resolve_file_overlay,
    &nm_register_ruleset_handler,
    &nm_unregister_ruleset_handler,
    &nm_send_ruleset_packet,
    &nm_register_chat_channel_handler,
    &nm_unregister_chat_channel_handler,
    &nm_send_chat_line,
    &nm_register_file_overlay_dir,
    &nm_unregister_file_overlay_dir,
    &nm_has_file_overlay,
    &nm_free_file_overlay_buffer,
    &nm_audio_play_ogg,
    &nm_audio_play_event,
    &nm_audio_stop,
    &nm_audio_set_volume,
    &nm_audio_is_playing,
    &nm_ui_get_root,
    &nm_ui_create_window,
    &nm_ui_find_child,
    &nm_ui_set_visible,
    &nm_ui_set_text,
    &nm_ui_subscribe_click,
    &nm_set_file_overlay_known_paths,
    &nm_get_active_connection_token,
    &nm_install_inline_chain_hook,
    &nm_install_inline_chain_hook_sym,
    &nm_install_vtable_chain_hook,
    &nm_call_native_guarded,
    &nm_files_read_stock,
    &nm_files_invalidate,
    &nm_send_raw_packet,
    &nm_register_opcode_handler_group,
    &nm_unregister_opcode_handler_group,
    &nm_stream_read,
    &nm_ui_create_window_into,
    &nm_ui_get_rect,
    &nm_ui_set_position,
    &nm_ui_set_size,
    &nm_ui_set_enabled,
    &nm_ui_remove_child,
    &nm_ui_destroy_control,
    &nm_ui_textbox_get_text,
    &nm_ui_textbox_set_text,
    &nm_ui_textbox_subscribe_changed,
    &nm_ui_textbox_subscribe_submitted,
    &nm_ui_checkbox_get_checked,
    &nm_ui_checkbox_set_checked,
    &nm_ui_checkbox_subscribe_changed,
    &nm_ui_unsubscribe,
    &nm_clipboard_get_text,
    &nm_clipboard_set_text,
    &nm_ui_get_enabled,
    &nm_ui_get_active_root,
    &nm_ui_get_child_count,
    &nm_ui_get_child_at,
    &nm_ui_get_vtable,
    &nm_ui_get_control_tag,
    &nm_ui_get_control_id,
    &nm_ui_get_control_parent,
    &nm_ui_is_visible,
    &nm_ui_set_width,
    &nm_ui_set_height,
    &nm_ui_create_checkbox_child,
    &nm_ui_create_stack_layout,
    &nm_ui_layout_update,
    &nm_ui_set_anchor,
    &nm_screens_get_state,
    &nm_screens_set_callback,
    &nm_input_set_callback,
    &nm_input_is_text_focused,
    &nm_hover_get_state,
    &nm_pregame_set_callbacks,
    &nm_world_get_local_player,
    &nm_world_list_entities,
    &nm_world_get_entity,
    &nm_world_create_client_object,
    &nm_world_remove_client_object,
    &nm_stats_read_entity,
    &nm_stats_set_local_entity,
    &nm_stats_list_entity,
    &nm_lifecycle_get_area_info,
    &nm_lifecycle_set_area_callback,
    &nm_filter_get_state,
    &nm_filter_reload,
    &nm_filter_get_world_item_result,
    &nm_filter_evaluate_entity,
    &nm_filter_set_reload_callback,
    &nm_camera_get_state,
    &nm_camera_world_to_screen,
    &nm_camera_set_zoom_override,
    &nm_ui_create_control,
    &nm_ui_picture_set_texture,
    &nm_ui_scrollable_get_scroll,
    &nm_ui_scrollable_set_scroll,
    &nm_ui_scrollable_get_content,
    &nm_ui_tab_container_get_count,
    &nm_ui_tab_container_get_active,
    &nm_ui_tab_container_select,
    &nm_ui_tab_container_add_tab,
    &nm_ui_tab_container_subscribe_changed,
    &nm_ui_combobox_get_count,
    &nm_ui_combobox_get_selected,
    &nm_ui_combobox_set_selected,
    &nm_ui_combobox_add_item,
    &nm_ui_combobox_clear,
    &nm_ui_combobox_subscribe_changed,
    &nm_ui_listbox_get_count,
    &nm_ui_listbox_get_selected,
    &nm_ui_listbox_set_selected,
    &nm_ui_listbox_insert_item,
    &nm_ui_listbox_clear,
    &nm_ui_listbox_subscribe_changed,
    &nm_tooltip_set_item_augment_callback,
    &nm_tooltip_add_item_section,
    &nm_affinity_set_router_callback,
    &nm_geal_register_builtin,
    &nm_geal_unregister_builtin,
    &nm_geal_invoke_function,
    &nm_ruleset_register_native,
    &nm_ruleset_unregister_native,
    &nm_ui_register_custom_control_kind,
    &nm_ui_unregister_custom_control_kind,
    &nm_stack_set_u32_wire_enabled,
    &nm_stack_set_format_millions_enabled,
    &nm_stack_set_entity_override,
    &nm_ui_set_compact_sockets_enabled,
    &nm_world_play_effect,
    &nm_world_create_client_object_ex,
    &nm_world_get_player_allocation_key,
    &nm_world_get_world_item_allocation,
    &nm_world_get_entity_life_pools,
    &nm_world_has_player_quest_flag,
    &nm_world_list_player_quest_flags,
    &nm_overlay_get_state,
    &nm_overlay_set_visible,
    &nm_overlay_set_config,
    &nm_overlay_submit_frame,
    &nm_overlay_poll_events,
    &nm_overlay_upload_texture,
    &nm_overlay_destroy_texture,
    &nm_overlay_request_screenshot,
    &nm_overlay_read_screenshot,
    &nm_overlay_read_logs,
    &nm_overlay_set_window_mode,
    &nm_overlay_send_input,
    /* ABI 0.9.0 Stage 1: slots 162..200 */
    &nm_ui_picture_set_texture_ex,
    &nm_ui_scrollable_set_range,
    &nm_ui_scrollable_update_bounds,
    &nm_ui_tab_container_add_tab_ex,
    &nm_ui_tab_container_clear_tabs,
    &nm_ui_combobox_get_selected_text,
    &nm_ui_set_auto_width,
    &nm_ui_label_set_color,
    &nm_ui_get_text,
    &nm_ui_classify_control,
    &nm_ui_add_child,
    &nm_ui_ingame_close_all_panels,
    &nm_ui_split_window_show,
    &nm_ui_inventory_set_cosmetics,
    &nm_audio_play_ogg_3d,
    &nm_audio_set_channel_3d,
    &nm_audio_set_listener_3d,
    &nm_inv_get_info,
    &nm_inv_list_items,
    &nm_item_get_extra,
    &nm_stash_list_tabs,
    &nm_stash_select_tab,
    &nm_stash_get_affinities,
    &nm_world_get_entity_extra,
    &nm_world_get_label_state,
    &nm_world_set_entity_lifecycle_callback,
    &nm_screens_get_panel_handles,
    &nm_chat_add_local,
    &nm_camera_get_state_ex,
    &nm_camera_set_overrides,
    &nm_filter_list_installed,
    &nm_filter_select,
    &nm_filter_parse_and_evaluate,
    &nm_filter_get_world_item_custom_sound,
    &nm_stats_set_changed_callback,
    &nm_geal_get_stock_builtin_count,
    &nm_geal_get_stock_builtin_at,
    &nm_lookup_offset,
    &nm_lookup_constant,
    /* ABI 0.9.0 Stage 2: slots 201..222 */
    &nm_item_get_details,
    &nm_item_list_mods,
    &nm_item_get_sockets,
    &nm_world_list_entity_buffs,
    &nm_world_set_buff_callback,
    &nm_world_get_player_identity,
    &nm_world_set_player_lifecycle_callback,
    &nm_world_get_actor_state,
    &nm_world_list_actor_skills,
    &nm_world_list_deployed_objects,
    &nm_world_get_terrain_info,
    &nm_world_read_terrain_walkability,
    &nm_world_get_terrain_height,
    &nm_world_list_minimap_icons,
    &nm_passive_get_tree_state,
    &nm_passive_list_allocated,
    &nm_passive_set_search_text,
    &nm_world_list_monster_mods,
    &nm_world_get_ground_effect,
    &nm_screens_get_p2_panels,
    &nm_net_register_packet_observer,
    &nm_net_unregister_packet_observer,
    /* ABI 0.9.0: slot 223 */
    &nm_files_oodle_decompress,
    /* ABI 0.10.0: slots 224..232 */
    &nm_action_register_alias,
    &nm_action_unregister,
    &nm_action_query_hash,
    &nm_action_list_registered,
    &nm_action_subscribe_adapter,
    &nm_action_set_projectile_policy,
    &nm_action_set_animation_override,
    &nm_action_clear_override,
    &nm_action_get_diagnostics,
    /* ABI 0.11.0: slots 233..239 */
    &nm_world_play_effect_ex,
    &nm_world_effect_set_transform,
    &nm_world_effect_set_param,
    &nm_world_effect_stop,
    &nm_world_preload_effect,
    &nm_set_shader_diag_callback,
    &nm_world_get_bone_world_position,
    /* ABI 0.12.0: slot 240 */
    &nm_files_hot_reload_all,
};

#if defined(_WIN32)
wchar_t               g_dll_dir_w[4096] = {};
HookOriginal<void*>   g_frame_trampoline;
std::atomic<uint64_t> g_frame_startup_epoch{0};
std::atomic<uint64_t> g_live_frame_count{0};
std::atomic<bool>     g_auto_clr_triggered{false};
LARGE_INTEGER         g_qpc_freq{};
LARGE_INTEGER         g_last_frame_qpc{};

std::string wide_to_utf8(const wchar_t* wide) {
    if (!wide || wide[0] == L'\0') return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, wide, -1, nullptr, 0, nullptr, nullptr);
    if (needed <= 1) return {};
    std::string out(static_cast<size_t>(needed - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide, -1, out.data(), needed, nullptr, nullptr);
    return out;
}

bool file_exists_utf8(const std::string& path_utf8) {
    if (path_utf8.empty()) return false;
    const int needed = MultiByteToWideChar(CP_UTF8, 0, path_utf8.c_str(), -1, nullptr, 0);
    if (needed <= 1) return false;
    std::wstring w(static_cast<size_t>(needed - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, path_utf8.c_str(), -1, w.data(), needed);
    const DWORD attrs = GetFileAttributesW(w.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

std::string get_env_utf8(const wchar_t* name) {
    DWORD cap = 1024;
    while (cap <= 32768) {
        std::wstring buf(cap, L'\0');
        const DWORD n = GetEnvironmentVariableW(name, buf.data(), cap);
        if (n == 0) return {};
        if (n < cap) {
            buf.resize(n);
            return wide_to_utf8(buf.c_str());
        }
        if (n > 32768 || cap == 32768) return {};
        cap = std::min<DWORD>(32768, std::max<DWORD>(cap * 2, n));
    }
    return {};
}

bool is_memory_readable(uint64_t address, size_t len) {
    if (address == 0 || len == 0) return false;
    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(reinterpret_cast<LPCVOID>(static_cast<uintptr_t>(address)), &mbi, sizeof(mbi)) == 0) {
        return false;
    }
    if (mbi.State != MEM_COMMIT) return false;
    const DWORD prot = mbi.Protect & 0xFFu;
    if (prot == PAGE_NOACCESS || (mbi.Protect & PAGE_GUARD) != 0) return false;
    const uint64_t region_end = reinterpret_cast<uint64_t>(mbi.BaseAddress) + static_cast<uint64_t>(mbi.RegionSize);
    return (address + len) <= region_end;
}

void trigger_auto_coreclr_bootstrap(const char* trigger_reason) {
    if (g_auto_clr_triggered.exchange(true, std::memory_order_acq_rel)) {
        return;
    }

    const std::string dll_dir = wide_to_utf8(g_dll_dir_w);
    std::string env_host_dir = get_env_utf8(L"LECE_HOST_DIR");
    if (env_host_dir.empty()) {
        env_host_dir = get_env_utf8(L"NATIVEMODS_HOST_DIR");
    }

    std::string candidates[4];
    size_t cand_count = 0;
    if (!env_host_dir.empty()) {
        candidates[cand_count++] = env_host_dir;
    }
    if (!dll_dir.empty()) {
        candidates[cand_count++] = dll_dir;
        candidates[cand_count++] = dll_dir + "\\nativemods-host";
        candidates[cand_count++] = dll_dir + "\\host";
    }

    for (size_t i = 0; i < cand_count; ++i) {
        const std::string& dir = candidates[i];
        const std::string fxr = dir + "\\hostfxr.dll";
        const std::string cfg = dir + "\\LocalExile.Client.Host.runtimeconfig.json";
        const std::string asm_dll = dir + "\\LocalExile.Client.Host.dll";
        if (file_exists_utf8(fxr) && file_exists_utf8(cfg) && file_exists_utf8(asm_dll)) {
            logger_logf("INFO", "Triggering deferred off-game-thread CoreCLR bootstrap (%s) from '%s'",
                        trigger_reason, dir.c_str());
            const nm_status_t st = nm_bootstrap_managed_host(fxr.c_str(), cfg.c_str(), asm_dll.c_str());
            if (st != NM_OK) {
                logger_logf("ERROR", "nm_bootstrap_managed_host failed with status %d", static_cast<int>(st));
            }
            return;
        }
    }

    logger_logf("WARN", "CoreCLR auto-bootstrap skipped (%s): hostfxr.dll + LocalExile.Client.Host.runtimeconfig.json + LocalExile.Client.Host.dll not found beside DLL",
                trigger_reason);
}

std::atomic<uint64_t> g_frame_work_overlaps{0};

// Invoked once per frame, on whichever thread runs the pass, by our register-preserving frame.state_stack_pass_a stub.
// Returns the trampoline address in RAX so the stub can tail-jump directly to the original function.
extern "C" void* NM_CALL on_live_game_frame_tick() {
    ActiveWork work;
    if (!work.admitted() || state().startup.epoch != g_frame_startup_epoch.load()) {
        return g_frame_trampoline.load();
    }
    const uint64_t frame_num = g_live_frame_count.fetch_add(1, std::memory_order_relaxed) + 1;

    if (frame_num == 1) {
        const uint32_t game_tid = static_cast<uint32_t>(GetCurrentThreadId());
        nativemods::custom_stash_tab_set_game_thread_id(game_tid);
        logger_logf("INFO", "First frame hook hit on game thread (tid=%lu)",
                    static_cast<unsigned long>(game_tid));
        trigger_auto_coreclr_bootstrap("first-frame");
    } else if (frame_num == 10 || frame_num == 60 || frame_num == 120) {
        auto& s = state();
        logger_logf("INFO", "Frame heartbeat: frames=%llu tid=%lu coreclr_booted=%d coreclr_booting=%d msvc_cxx_passthrough=%llu foreign_cxx_passthrough=%llu frame_overlaps=%llu",
                    static_cast<unsigned long long>(frame_num),
                    static_cast<unsigned long>(GetCurrentThreadId()),
                    s.clr.is_booted() ? 1 : 0,
                    s.clr.is_booting() ? 1 : 0,
                    static_cast<unsigned long long>(get_msvc_cxx_passthrough_count()),
                    static_cast<unsigned long long>(get_foreign_cxx_passthrough_count()),
                    static_cast<unsigned long long>(g_frame_work_overlaps.load(std::memory_order_relaxed)));
    }

    // The game runs this pass once per frame as a job, so it moves between its threads. Its frame graph keeps the calls
    // from overlapping; the flag makes sure of it for the managed frame work, which assumes one frame at a time
    // (frame_overlaps in the heartbeat counts the calls that had to skip it, and should stay 0).
    static std::atomic<bool> s_frame_work_busy{false};
    bool expected_idle = false;
    if (s_frame_work_busy.compare_exchange_strong(expected_idle, true, std::memory_order_acq_rel)) {
        float dt = 1.0f / 60.0f;
        double trace_dt_ms = static_cast<double>(dt) * 1000.0;
        LARGE_INTEGER now{};
        QueryPerformanceCounter(&now);
        if (g_qpc_freq.QuadPart > 0 && g_last_frame_qpc.QuadPart > 0) {
            const double sec = static_cast<double>(now.QuadPart - g_last_frame_qpc.QuadPart) /
                               static_cast<double>(g_qpc_freq.QuadPart);
            trace_dt_ms = sec * 1000.0;
            if (sec >= 0.0001 && sec <= 0.25) {
                dt = static_cast<float>(sec);
            }
        }
        g_last_frame_qpc = now;
        ::nativemods::trace::record_sim_frame(frame_num, trace_dt_ms);

        struct PassAFrameGuard {
            PassAFrameGuard() noexcept { LiveEngineHooks::set_in_pass_a_frame_tick(true); }
            ~PassAFrameGuard() noexcept { LiveEngineHooks::set_in_pass_a_frame_tick(false); }
        } pass_a_guard;

        (void)nm_drain_main_thread_queue(dt, 64);
        state().audio.tick_update();
        s_frame_work_busy.store(false, std::memory_order_release);
    } else {
        g_frame_work_overlaps.fetch_add(1, std::memory_order_relaxed);
    }

    return g_frame_trampoline.load();
}

// Builds a register-preserving x86-64 entry stub for frame.state_stack_pass_a.
// Preserves rcx, rdx, r8, r9, xmm0..xmm3 and Win64 16-byte stack alignment across on_live_game_frame_tick(),
// then jumps to the returned trampoline address in RAX.
void* build_pass_a_frame_stub() {
    void* page = HookEngine::alloc_exec_page(4096);
    if (!page) return nullptr;
    auto* p = static_cast<uint8_t*>(page);
    size_t i = 0;

    // push rcx ; push rdx ; push r8 ; push r9
    p[i++] = 0x51;
    p[i++] = 0x52;
    p[i++] = 0x41; p[i++] = 0x50;
    p[i++] = 0x41; p[i++] = 0x51;

    // sub rsp, 0x68  (rsp % 16 == 0, 0x20 shadow + 0x40 xmm0..xmm3 + 0x08 align)
    p[i++] = 0x48; p[i++] = 0x83; p[i++] = 0xEC; p[i++] = 0x68;

    // movaps [rsp+0x20..0x50], xmm0..xmm3
    p[i++] = 0x0F; p[i++] = 0x29; p[i++] = 0x44; p[i++] = 0x24; p[i++] = 0x20;
    p[i++] = 0x0F; p[i++] = 0x29; p[i++] = 0x4C; p[i++] = 0x24; p[i++] = 0x30;
    p[i++] = 0x0F; p[i++] = 0x29; p[i++] = 0x54; p[i++] = 0x24; p[i++] = 0x40;
    p[i++] = 0x0F; p[i++] = 0x29; p[i++] = 0x5C; p[i++] = 0x24; p[i++] = 0x50;

    // movabs rax, &on_live_game_frame_tick ; call rax
    const uint64_t cb_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&on_live_game_frame_tick));
    p[i++] = 0x48; p[i++] = 0xB8;
    std::memcpy(p + i, &cb_addr, sizeof(cb_addr));
    i += sizeof(cb_addr);
    p[i++] = 0xFF; p[i++] = 0xD0;

    // movaps xmm0..xmm3, [rsp+0x20..0x50]  (does not touch RAX)
    p[i++] = 0x0F; p[i++] = 0x28; p[i++] = 0x44; p[i++] = 0x24; p[i++] = 0x20;
    p[i++] = 0x0F; p[i++] = 0x28; p[i++] = 0x4C; p[i++] = 0x24; p[i++] = 0x30;
    p[i++] = 0x0F; p[i++] = 0x28; p[i++] = 0x54; p[i++] = 0x24; p[i++] = 0x40;
    p[i++] = 0x0F; p[i++] = 0x28; p[i++] = 0x5C; p[i++] = 0x24; p[i++] = 0x50;

    // add rsp, 0x68 ; pop r9 ; pop r8 ; pop rdx ; pop rcx
    p[i++] = 0x48; p[i++] = 0x83; p[i++] = 0xC4; p[i++] = 0x68;
    p[i++] = 0x41; p[i++] = 0x59;
    p[i++] = 0x41; p[i++] = 0x58;
    p[i++] = 0x5A;
    p[i++] = 0x59;

    // jmp rax (tail-jump to trampoline returned by on_live_game_frame_tick)
    p[i++] = 0xFF; p[i++] = 0xE0;

    FlushInstructionCache(GetCurrentProcess(), page, i);
    return page;
}
#endif

} // namespace

#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
void bind_frame_for_tests() { g_frame_startup_epoch.store(state().startup.epoch.load()); }
void deliver_frame_for_tests() { (void)on_live_game_frame_tick(); }
#endif

} // namespace nativemods

using namespace nativemods;

extern "C" {

NM_API nm_status_t NM_CALL nm_get_abi_table(const nm_abi_table_t** out_table) {
    if (!out_table) return NM_ERR_INVALID_ARG;
    *out_table = &kAbiTable;
    return NM_OK;
}

// Called with init_mutex held by both shutdown and reinitialization.
static bool teardown_locked(ShimState& s, bool actions_drained, bool in_loader_lock = false) {
    s.initialized = false;
    ++s.startup.epoch;
    s.audio.set_accepting(false);
    if (in_loader_lock) {
        // Under LdrpLoaderLock (DllMain DLL_PROCESS_DETACH): never wait on worker threads or
        // suspend threads via HookEngine::remove/remove_all, and never construct OverlayRuntime.
        if (auto* rt = overlay::OverlayRuntime::try_instance()) {
            (void)rt->shutdown(true);
        }
        return false;
    }
    if (!actions_drained || g_active_work.load() != 0 || s.clr.is_booting()) return false;
    ActiveWork cleanup; // Also reject synchronous reentry from any release callback.
    if (s.frame_hook_handle != NM_HOOK_INVALID) {
        const nm_status_t st = s.hooks.remove(s.frame_hook_handle);
        if (st != NM_OK && st != NM_ERR_HOOK_NOT_FOUND) return false;
        s.frame_hook_handle = NM_HOOK_INVALID;
    }
    bool teardown_ok = true;
    if (!nativemods::uninstall_atlas_widgets_patch(&s.hooks)) teardown_ok = false;
    LiveAudioManager::stop_game_studio_capture();
    if (!s.phase6.reset(&s.hooks)) teardown_ok = false;
    if (!s.phase5.reset(&s.hooks)) teardown_ok = false;
    if (auto* rt = overlay::OverlayRuntime::try_instance()) {
        if (!rt->shutdown(false)) teardown_ok = false;
    }
    if (!s.phase4.reset(&s.hooks)) teardown_ok = false;
    // Reset phase2 BEFORE uninstall_atlas_cluster_hooks so frame.area_loading_enter stops calling
    // atlas_cluster_on_area_loading_enter() before Atlas cluster hooks tear down.
    const bool phase2_ok = s.phase2.reset(&s.hooks);
    if (!phase2_ok) teardown_ok = false;
    const bool passive_class_ok = nativemods::passive_tree_class_patch::uninstall(&s.hooks);
    if (!passive_class_ok) teardown_ok = false;
    // Uninstall passive_tree_patch before atlas_cluster_jewels so IsAllocated redirects drain first.
    const bool passive_ok = nativemods::passive_tree_patch::uninstall(&s.hooks);
    if (!passive_ok) teardown_ok = false;
    if (phase2_ok && passive_ok) {
        if (!nativemods::uninstall_atlas_cluster_hooks(&s.hooks)) teardown_ok = false;
    } else {
        teardown_ok = false;
    }
    if (!s.phase1.reset(&s.hooks)) teardown_ok = false;
    // Revert custom stash layouts BEFORE live_hooks.reset() clears build_id_/image_base_
    // (needed on both shutdown and re-init so ui_destroy_control still runs).
    nativemods::custom_stash_tab_reset(in_loader_lock ? nullptr : &s.live_hooks, in_loader_lock);
    if (!s.live_hooks.reset(&s.hooks)) teardown_ok = false;
    // Never remove_all(), clear non-hook subsystems, or free live trampoline/stub pages while a
    // partial uninstall could still have in-flight or armed callbacks.
    if (!teardown_ok) return false;
    if (!s.hooks.remove_all()) return false;
    if (!s.audio.reset()) return false;
    nativemods::atlas_widget_set_click_callback(nullptr, nullptr);
    nativemods::atlas_widget_clear_all();
    s.frame_queue.clear();
    s.channels.clear();
    s.allocator.reset();
    s.clr.reset();
    // A frame can be suspended before entering ActiveWork or after leaving it.
    // Keep the entry page and its continuation alive across host resets.
    return true;
}

struct HostInitialization {
    nm_build_id_t build_id;
    uint64_t      image_base;
    uint32_t      image_size;
    const char*   exe_sha256_or_null;
    uint64_t*     startup_epoch;
};

// Both entry points must reject reentry before acquiring any teardown locks.
static nm_status_t transition_host(const HostInitialization* next) {
    if (t_work_depth || actions::in_detour()) {
        return NM_ERR_INVALID_ARG;
    }
    if (next && next->build_id == NM_BUILD_UNKNOWN) {
        return NM_ERR_UNSUPPORTED_BUILD;
    }
    if (next && next->image_base == 0) {
        return NM_ERR_INVALID_ARG;
    }
    auto& s = state();
    std::unique_lock transition(s.transition_mutex, std::try_to_lock);
    if (!transition) return NM_ERR_ALLOC_FAILED;
    actions::begin_teardown();
    // An adapter can enter host work (or be called from it) and join this
    // thread while holding dispatch_gate. Never wait on it under init_mutex.
    const bool actions_drained = g_active_work.load() == 0 && actions::try_drain();

#if defined(_WIN32)
    const bool in_loader_lock = g_in_dll_detach.load(std::memory_order_acquire);
    if (!in_loader_lock && actions_drained && next && next->build_id != NM_BUILD_SYNTHETIC) {
        LiveAudioManager::prepare_game_studio_capture(GetModuleHandleW(nullptr));
    }
#else
    const bool in_loader_lock = false;
#endif
    std::lock_guard<std::mutex> lock(s.init_mutex);

    if (!teardown_locked(s, actions_drained, in_loader_lock)) {
        if (in_loader_lock && !next) {
            ::nativemods::trace::shutdown(true);
            uninstall_unhandled_filter(true);
            (void)uninstall_veh_if_safe(true);
        }
        return NM_ERR_ALLOC_FAILED;
    }
    if (!next) {
        ::nativemods::trace::shutdown(in_loader_lock);
        uninstall_unhandled_filter(in_loader_lock);
        (void)uninstall_veh_if_safe(in_loader_lock);
        s.build_id = NM_BUILD_UNKNOWN;
        s.flags = NM_HOST_FLAG_NONE;
        s.image_base = 0;
        s.image_size = 0;
        std::memset(s.exe_sha256, 0, sizeof(s.exe_sha256));
        if (!in_loader_lock) {
            actions::finish_teardown();
        }
        return NM_OK;
    }
    const auto& [build_id, image_base, image_size, exe_sha256_or_null, startup_epoch] = *next;
#if defined(_WIN32)
    g_live_frame_count.store(0, std::memory_order_relaxed);
    g_auto_clr_triggered.store(false, std::memory_order_release);
#endif

    s.build_id = build_id;
    s.image_base = image_base;
    s.image_size = image_size;
    s.flags = NM_HOST_FLAG_INITIALIZED;
    if (build_id == NM_BUILD_SYNTHETIC) {
        s.flags |= NM_HOST_FLAG_SIMULATED;
    }

    std::memset(s.exe_sha256, 0, sizeof(s.exe_sha256));
    if (exe_sha256_or_null) {
        std::snprintf(s.exe_sha256, sizeof(s.exe_sha256), "%s", exe_sha256_or_null);
    }

    // Wire game allocator function pointers ONLY on real Win64 game builds (not synthetic tests).
#if defined(_WIN32)
    ensure_exception_wall_installed();
    const std::string dll_dir = wide_to_utf8(g_dll_dir_w);
    s.audio.configure(dll_dir, image_base, build_id, &s.channels, s.startup.epoch.load());
    if (build_id != NM_BUILD_SYNTHETIC) {
        // The process exe, not image_base: callers (and tests) may pass a base that is not mapped.
        if (!LiveAudioManager::capture_game_studio_system(GetModuleHandleW(nullptr))) {
            logger_logf("WARN", "[AUDIO] Mod sounds cannot follow the game's volume: "
                                "System::update import not found or not patchable");
        } else if (!LiveAudioManager::start_game_studio_capture_monitor()) {
            logger_logf("WARN", "[AUDIO] Cannot monitor game volume capture for delayed binding or displacement");
        }
        const EmbeddedSymbol* alloc_sym = find_symbol(build_id, "allocator.alloc");
        const EmbeddedSymbol* free_sym  = find_symbol(build_id, "allocator.free");
        const EmbeddedSymbol* ctr_sym   = find_symbol(build_id, "allocator.global_byte_counter");
        if (alloc_sym && free_sym && alloc_sym->rva != 0 && free_sym->rva != 0) {
            const uint64_t alloc_addr = image_base + alloc_sym->rva;
            const uint64_t free_addr  = image_base + free_sym->rva;
            if (is_memory_readable(alloc_addr, 16) && is_memory_readable(free_addr, 16)) {
                const bool alloc_ok = !alloc_sym->expected_bytes_hex ||
                                      verify_memory_bytes(alloc_addr, alloc_sym->expected_bytes_hex) == NM_OK;
                const bool free_ok  = !free_sym->expected_bytes_hex ||
                                      verify_memory_bytes(free_addr, free_sym->expected_bytes_hex) == NM_OK;
                if (alloc_ok && free_ok) {
                    volatile int64_t* byte_ctr = nullptr;
                    if (ctr_sym && ctr_sym->rva != 0 && is_memory_readable(image_base + ctr_sym->rva, 8)) {
                        byte_ctr = reinterpret_cast<volatile int64_t*>(static_cast<uintptr_t>(image_base + ctr_sym->rva));
                    }
                    s.allocator.configure(
                        reinterpret_cast<GameAllocator::RawAllocFn>(static_cast<uintptr_t>(alloc_addr)),
                        reinterpret_cast<GameAllocator::RawFreeFn>(static_cast<uintptr_t>(free_addr)),
                        byte_ctr);
                }
            }
        }
    }
#else
    s.audio.configure(std::string{}, image_base, build_id, &s.channels, s.startup.epoch.load());
#endif
    s.phase6.configure(build_id, image_base);
    custom_stash_tab_configure(build_id, image_base);

    if (startup_epoch) *startup_epoch = s.startup.epoch;
    s.initialized = true;
    actions::finish_teardown();
    logger_logf("INFO", "nm_initialize_for_build: build=%s (%d) image_base=0x%llX image_size=0x%X sha256=%s",
                build_version_string(build_id),
                static_cast<int>(build_id),
                static_cast<unsigned long long>(image_base),
                image_size,
                s.exe_sha256[0] ? s.exe_sha256 : "<none>");
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_initialize_for_build(
    nm_build_id_t build_id,
    uint64_t      image_base,
    uint32_t      image_size,
    const char*   exe_sha256_or_null) {
    const HostInitialization next{build_id, image_base, image_size, exe_sha256_or_null, nullptr};
    return transition_host(&next);
}

NM_API nm_status_t NM_CALL nm_shutdown(void) {
    return transition_host(nullptr);
}

NM_API nm_status_t NM_CALL nm_get_host_info(nm_host_info_t* out_info) {
    if (!out_info) return NM_ERR_INVALID_ARG;
    auto& s = state();
    // An outstanding overlay buffer can be released by teardown under this mutex.
    if (!s.initialized) return NM_ERR_NOT_INITIALIZED;
    std::lock_guard<std::mutex> lock(s.init_mutex);
    if (!s.initialized) return NM_ERR_NOT_INITIALIZED;

    uint32_t sym_count = 0;
    (void)get_symbol_table(s.build_id, sym_count);

    std::memset(out_info, 0, sizeof(*out_info));
    out_info->struct_size = sizeof(nm_host_info_t);
    out_info->abi_version = NM_ABI_VERSION;
    out_info->build_id = s.build_id;
    out_info->flags = s.flags;
    if (s.clr.is_booting()) out_info->flags |= NM_HOST_FLAG_CORECLR_BOOTING;
    if (s.clr.is_booted())  out_info->flags |= NM_HOST_FLAG_CORECLR_BOOTED;
    out_info->image_base = s.image_base;
    out_info->image_size = s.image_size;
    out_info->symbol_count = sym_count;
    std::snprintf(out_info->build_version, sizeof(out_info->build_version), "%s", build_version_string(s.build_id));
    std::snprintf(out_info->exe_sha256, sizeof(out_info->exe_sha256), "%s", s.exe_sha256);
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_lookup_symbol(const char* name, nm_symbol_info_t* out_symbol) {
    if (!name || !out_symbol) return NM_ERR_INVALID_ARG;
    auto& s = state();
    if (!s.initialized) return NM_ERR_NOT_INITIALIZED;

    const EmbeddedSymbol* sym = find_symbol(s.build_id, name);
    if (!sym) return NM_ERR_SYMBOL_NOT_FOUND;

    out_symbol->name = sym->name;
    out_symbol->category = sym->category;
    out_symbol->kind = sym->kind;
    out_symbol->status = sym->status;
    out_symbol->rva = sym->rva;
    out_symbol->runtime_address = (sym->status == NM_SYM_STATUS_UNVERIFIED || sym->rva == 0)
                                      ? 0ull
                                      : (s.image_base + sym->rva);
    out_symbol->expected_bytes_hex = sym->expected_bytes_hex;

    if (sym->status == NM_SYM_STATUS_UNVERIFIED || sym->rva == 0) {
        return NM_ERR_SYMBOL_UNVERIFIED;
    }
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_get_symbol_at(uint32_t index, nm_symbol_info_t* out_symbol) {
    if (!out_symbol) return NM_ERR_INVALID_ARG;
    auto& s = state();
    if (!s.initialized) return NM_ERR_NOT_INITIALIZED;

    uint32_t count = 0;
    const EmbeddedSymbol* table = get_symbol_table(s.build_id, count);
    if (!table || index >= count) return NM_ERR_SYMBOL_NOT_FOUND;

    const EmbeddedSymbol& sym = table[index];
    out_symbol->name = sym.name;
    out_symbol->category = sym.category;
    out_symbol->kind = sym.kind;
    out_symbol->status = sym.status;
    out_symbol->rva = sym.rva;
    out_symbol->runtime_address = (sym.status == NM_SYM_STATUS_UNVERIFIED || sym.rva == 0)
                                      ? 0ull
                                      : (s.image_base + sym.rva);
    out_symbol->expected_bytes_hex = sym.expected_bytes_hex;
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_verify_bytes(uint64_t address, const char* expected_bytes_hex) {
    return verify_memory_bytes(address, expected_bytes_hex);
}

NM_API nm_status_t NM_CALL nm_read_original_code(uint64_t address, void* buffer, size_t length) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    if (address == 0 || buffer == nullptr || length > UINT64_MAX - address) return NM_ERR_INVALID_ARG;
    if (length == 0) return NM_OK;
    state().hooks.read_original_bytes(address, static_cast<uint8_t*>(buffer), length);
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_patch_code(const nm_code_patch_t* patches, uint32_t count) {
    return nativemods::HookEngine::patch_code(patches, count);
}

NM_API nm_status_t NM_CALL nm_install_inline_hook(
    const char*       symbol_name,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle) {
    ActiveWork work;
    if (!symbol_name || !detour_fn || !out_handle) return NM_ERR_INVALID_ARG;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    nm_symbol_info_t info{};
    const nm_status_t lookup_st = nm_lookup_symbol(symbol_name, &info);
    if (lookup_st != NM_OK) {
        return lookup_st;
    }
    return state().hooks.install_inline(
        info.runtime_address, info.expected_bytes_hex, detour_fn, out_trampoline, out_handle);
}

NM_API nm_status_t NM_CALL nm_install_inline_hook_at(
    uint64_t          address,
    const char*       expected_bytes_hex,
    void*             detour_fn,
    void**            out_trampoline,
    nm_hook_handle_t* out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().hooks.install_inline(address, expected_bytes_hex, detour_fn, out_trampoline, out_handle);
}

NM_API nm_status_t NM_CALL nm_install_vtable_hook(
    void*             vtable_address,
    uint32_t          slot_index,
    void*             detour_fn,
    void**            out_original_fn,
    nm_hook_handle_t* out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().hooks.install_vtable(vtable_address, slot_index, detour_fn, out_original_fn, out_handle);
}

NM_API nm_status_t NM_CALL nm_install_inline_chain_hook(
    uint64_t                 address,
    const char*              expected_bytes_hex,
    int32_t                  phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().hooks.install_inline_chain(
        address, expected_bytes_hex, static_cast<nm_hook_phase_t>(phase), priority, cb, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_install_inline_chain_hook_sym(
    const char*              symbol_name,
    int32_t                  phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) {
    ActiveWork work;
    if (!symbol_name || !cb || !out_handle) return NM_ERR_INVALID_ARG;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    nm_symbol_info_t info{};
    const nm_status_t lookup_st = nm_lookup_symbol(symbol_name, &info);
    if (lookup_st != NM_OK) {
        return lookup_st;
    }
    return state().hooks.install_inline_chain(
        info.runtime_address, info.expected_bytes_hex, static_cast<nm_hook_phase_t>(phase), priority, cb, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_install_vtable_chain_hook(
    void*                    vtable_address,
    uint32_t                 slot_index,
    int32_t                  phase,
    int32_t                  priority,
    nm_hook_chain_callback_t cb,
    void*                    user_data,
    nm_hook_handle_t*        out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().hooks.install_vtable_chain(
        vtable_address, slot_index, static_cast<nm_hook_phase_t>(phase), priority, cb, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_remove_hook(nm_hook_handle_t handle) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().hooks.remove(handle);
}

NM_API nm_status_t NM_CALL nm_register_frame_callback(
    nm_frame_callback_t cb,
    void*               user_data,
    uint64_t*           out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().frame_queue.register_frame_callback(cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_unregister_frame_callback(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().frame_queue.unregister_frame_callback(token);
}

NM_API nm_status_t NM_CALL nm_enqueue_main_thread(nm_work_callback_t cb, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().frame_queue.enqueue(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_drain_main_thread_queue(float delta_seconds, uint32_t max_items) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().frame_queue.drain(delta_seconds, max_items);
}

NM_API nm_status_t NM_CALL nm_call_guarded(
    nm_guarded_fn_t      fn,
    void*                context,
    int64_t*             out_result,
    nm_exception_info_t* out_exception) {
    return invoke_guarded(fn, context, out_result, out_exception);
}

NM_API nm_status_t NM_CALL nm_call_native_guarded(
    nm_native_call_desc_t* desc,
    nm_exception_info_t*   out_exception) {
    return invoke_native_guarded(desc, out_exception);
}

NM_API nm_status_t NM_CALL nm_game_alloc(size_t size, size_t alignment, uint16_t tag, void** out_ptr) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().allocator.alloc(size, alignment, tag, out_ptr);
}

NM_API nm_status_t NM_CALL nm_game_free(void* ptr, size_t alignment) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().allocator.free(ptr, alignment);
}

NM_API nm_status_t NM_CALL nm_register_file_overlay(
    nm_file_overlay_callback_t cb,
    nm_file_overlay_free_t     free_cb,
    void*                      user_data,
    uint64_t*                  out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.register_file_overlay(cb, free_cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_unregister_file_overlay(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.unregister_file_overlay(token);
}

NM_API nm_status_t NM_CALL nm_resolve_file_overlay(
    const char* virtual_path_utf8,
    uint8_t**   out_data,
    size_t*     out_size) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.resolve_file_overlay(virtual_path_utf8, out_data, out_size);
}

NM_API nm_status_t NM_CALL nm_register_file_overlay_dir(const char* root_dir_utf8, uint64_t* out_token) {
    auto& s = state();
    return s.channels.register_file_overlay_dir(root_dir_utf8, out_token, nullptr, &s.initialized);
}

NM_API nm_status_t NM_CALL nm_unregister_file_overlay_dir(uint64_t token) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().channels.unregister_file_overlay_dir(token);
}

NM_API nm_status_t NM_CALL nm_has_file_overlay(const char* virtual_path_utf8, size_t* out_size) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.has_file_overlay(virtual_path_utf8, out_size);
}

NM_API nm_status_t NM_CALL nm_free_file_overlay_buffer(uint8_t* data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.free_file_overlay_buffer(data);
}

NM_API nm_status_t NM_CALL nm_set_file_overlay_known_paths(
    uint64_t           token,
    const char* const* paths_utf8,
    size_t             path_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().channels.set_file_overlay_known_paths(token, paths_utf8, path_count);
}

NM_API nm_status_t NM_CALL nm_get_active_connection_token(uint64_t* out_token) {
    if (!out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.get_active_connection_token(out_token);
}

NM_API nm_status_t NM_CALL nm_files_read_stock(const char* virtual_path_utf8, uint8_t** out_data, size_t* out_size) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    return s.live_hooks.files_read_stock(virtual_path_utf8, s.channels, s.allocator, out_data, out_size);
}

NM_API nm_status_t NM_CALL nm_files_oodle_decompress(
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.files_oodle_decompress(compressed, compressed_len, out_raw, raw_len);
}

NM_API nm_status_t NM_CALL nm_files_invalidate(const char* virtual_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    s.channels.invalidate_disk_path(virtual_path_utf8);
    return s.live_hooks.files_invalidate(virtual_path_utf8);
}

NM_API nm_status_t NM_CALL nm_files_hot_reload_all(void) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.files_hot_reload_all();
}

NM_API nm_status_t NM_CALL nm_audio_play_ogg(
    const char* virtual_or_disk_path_utf8,
    float       volume,
    int32_t     loop,
    int32_t*    out_handle) {
    ActiveWork work;
    auto& s = state();
    const uint64_t host_epoch = s.startup.epoch.load(std::memory_order_acquire);
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return s.audio.play_ogg(virtual_or_disk_path_utf8, volume, loop, out_handle, host_epoch);
}

NM_API nm_status_t NM_CALL nm_audio_play_event(
    const char* fmod_event_utf8,
    float       volume,
    int32_t*    out_handle) {
    ActiveWork work;
    auto& s = state();
    const uint64_t host_epoch = s.startup.epoch.load(std::memory_order_acquire);
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return s.audio.play_event(fmod_event_utf8, volume, out_handle, host_epoch);
}

NM_API nm_status_t NM_CALL nm_audio_stop(int32_t channel_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().audio.stop(channel_handle);
}

NM_API nm_status_t NM_CALL nm_audio_set_volume(int32_t channel_handle, float volume) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().audio.set_volume(channel_handle, volume);
}

NM_API nm_status_t NM_CALL nm_audio_is_playing(int32_t channel_handle, int32_t* out_playing) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().audio.is_playing(channel_handle, out_playing);
}

NM_API nm_status_t NM_CALL nm_ui_get_root(void** out_root) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    if (s.phase1.ui_get_active_root(nullptr, out_root) == NM_OK && out_root && *out_root != nullptr) {
        return NM_OK;
    }
    return s.live_hooks.ui_get_root(out_root);
}

NM_API nm_status_t NM_CALL nm_ui_create_window(const char* virtual_path_utf8, void** out_control) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    void* active_root = nullptr;
    if (s.phase1.ui_get_active_root(nullptr, &active_root) == NM_OK && active_root != nullptr) {
        return s.live_hooks.ui_create_window_into(active_root, virtual_path_utf8, out_control);
    }
    return s.live_hooks.ui_create_window(virtual_path_utf8, out_control);
}

NM_API nm_status_t NM_CALL nm_ui_find_child(void* parent_control, const char* dot_path_utf8, void** out_child) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_find_child(parent_control, dot_path_utf8, out_child);
}

NM_API nm_status_t NM_CALL nm_ui_set_visible(void* control, int32_t visible) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_set_visible(control, visible);
}

NM_API nm_status_t NM_CALL nm_ui_set_text(void* control, const char* text_utf8, int32_t is_button) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_set_text(control, text_utf8, is_button);
}

NM_API nm_status_t NM_CALL nm_ui_subscribe_click(
    void*                  button_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_subscribe_click(button_control, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_ui_create_window_into(void* parent_control, const char* virtual_path_utf8, void** out_control) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_create_window_into(parent_control, virtual_path_utf8, out_control);
}

NM_API nm_status_t NM_CALL nm_ui_create_window_with_ids(void* parent_control, const char* virtual_path_utf8, const char* root_ids_utf8,
                                                        void** out_control) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    if (!parent_control) {
        void* active_root = nullptr;
        if (s.phase1.ui_get_active_root(nullptr, &active_root) == NM_OK && active_root != nullptr) {
            parent_control = active_root;
        }
    }
    return s.live_hooks.ui_create_window_with_ids(parent_control, virtual_path_utf8, root_ids_utf8, out_control);
}

NM_API nm_status_t NM_CALL nm_ui_get_rect(void* control, float* out_x, float* out_y, float* out_w, float* out_h) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_get_rect(control, out_x, out_y, out_w, out_h);
}

NM_API nm_status_t NM_CALL nm_ui_set_position(void* control, float x, float y) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_set_position(control, x, y);
}

NM_API nm_status_t NM_CALL nm_ui_set_size(void* control, float w, float h) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_set_size(control, w, h);
}

NM_API nm_status_t NM_CALL nm_ui_set_enabled(void* control, int32_t enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_set_enabled(control, enabled);
}

NM_API nm_status_t NM_CALL nm_ui_get_enabled(void* control, int32_t* out_enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_get_enabled(control, out_enabled);
}

NM_API nm_status_t NM_CALL nm_ui_remove_child(void* parent_control, void* child_control) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_remove_child(parent_control, child_control);
}

NM_API nm_status_t NM_CALL nm_ui_destroy_control(void* control) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_destroy_control(control);
}

NM_API nm_status_t NM_CALL nm_ui_textbox_get_text(void* textbox_control, char* out_utf8, size_t capacity, size_t* out_length) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_textbox_get_text(textbox_control, out_utf8, capacity, out_length);
}

NM_API nm_status_t NM_CALL nm_ui_textbox_set_text(void* textbox_control, const char* text_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_textbox_set_text(textbox_control, text_utf8);
}

NM_API nm_status_t NM_CALL nm_ui_textbox_subscribe_changed(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_textbox_subscribe_changed(textbox_control, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_ui_textbox_subscribe_submitted(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_textbox_subscribe_submitted(textbox_control, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_ui_checkbox_get_checked(void* checkbox_control, int32_t* out_checked) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_checkbox_get_checked(checkbox_control, out_checked);
}

NM_API nm_status_t NM_CALL nm_ui_checkbox_set_checked(void* checkbox_control, int32_t checked) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_checkbox_set_checked(checkbox_control, checked);
}

NM_API nm_status_t NM_CALL nm_ui_checkbox_subscribe_changed(
    void*                  checkbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.ui_checkbox_subscribe_changed(checkbox_control, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_ui_unsubscribe(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    if (state().phase4.try_ui_unsubscribe(token)) return NM_OK;
    return state().live_hooks.ui_unsubscribe(token);
}

NM_API nm_status_t NM_CALL nm_clipboard_get_text(char* out_utf8, size_t capacity, size_t* out_length) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.clipboard_get_text(out_utf8, capacity, out_length);
}

NM_API nm_status_t NM_CALL nm_clipboard_set_text(const char* text_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.clipboard_set_text(text_utf8);
}

NM_API nm_status_t NM_CALL nm_register_ruleset_handler(
    uint32_t                 ruleset_id,
    nm_ruleset_rx_callback_t cb,
    void*                    user_data,
    uint64_t*                out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.register_ruleset_handler(ruleset_id, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_unregister_ruleset_handler(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.unregister_ruleset_handler(token);
}

NM_API nm_status_t NM_CALL nm_send_ruleset_packet(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    const nm_status_t st = state().channels.send_ruleset_packet(ruleset_id, payload, length);
    if (st == NM_ERR_NOT_SUPPORTED_ON_PLATFORM) {
        return state().live_hooks.send_live_ruleset_packet(ruleset_id, payload, length);
    }
    return st;
}

NM_API nm_status_t NM_CALL nm_register_chat_channel_handler(
    nm_chat_rx_callback_t cb,
    void*                 user_data,
    uint64_t*             out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.register_chat_handler(cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_unregister_chat_channel_handler(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.unregister_chat_handler(token);
}

NM_API nm_status_t NM_CALL nm_send_chat_line(const char* text_utf8) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    const nm_status_t st = state().channels.send_chat_line(text_utf8);
    if (st == NM_ERR_NOT_SUPPORTED_ON_PLATFORM) {
        return state().live_hooks.send_live_chat_line(text_utf8);
    }
    return st;
}

NM_API nm_status_t NM_CALL nm_send_raw_packet(uint16_t opcode, const uint8_t* payload, uint32_t length) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    if (length == 0 || payload == nullptr) return NM_ERR_INVALID_ARG;
    if (length > 65536u) return NM_ERR_PAYLOAD_TOO_LARGE;
    const nm_status_t st = state().channels.try_send_raw_packet_override(opcode, payload, length);
    if (st == NM_ERR_NOT_SUPPORTED_ON_PLATFORM) {
        return state().live_hooks.send_live_raw_packet(opcode, payload, length);
    }
    return st;
}

NM_API nm_status_t NM_CALL nm_register_opcode_handler_group(
    uint16_t            min_opcode,
    uint16_t            max_opcode,
    nm_opcode_handler_t cb,
    void*               user_data,
    uint64_t*           out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.register_opcode_handler_group(min_opcode, max_opcode, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_unregister_opcode_handler_group(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.unregister_opcode_handler_group(token);
}

NM_API nm_status_t NM_CALL nm_stream_read(void* stream_handle, void* dst, uint64_t length) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.stream_read(stream_handle, dst, length);
}

NM_API nm_status_t NM_CALL nm_dispatch_ruleset_rx(
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       length) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.dispatch_ruleset_rx(ruleset_id, payload, length);
}

NM_API int32_t NM_CALL nm_dispatch_chat_rx(const char* sender_utf8, const char* text_utf8) {
    ActiveWork work;
    if (!work.admitted()) return 0;
    return state().channels.dispatch_chat_rx(sender_utf8, text_utf8);
}

NM_API nm_status_t NM_CALL nm_dispatch_opcode_rx(
    uint16_t       opcode,
    const uint8_t* payload,
    uint32_t       length,
    int32_t*       out_handled) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.dispatch_opcode_rx(opcode, nullptr, payload, length, out_handled);
}

NM_API nm_status_t NM_CALL nm_set_packet_tx_override(nm_packet_tx_override_t tx_fn, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().channels.set_tx_override(tx_fn, user_data);
}

/* --- ABI 0.3.0 exports --- */

NM_API nm_status_t NM_CALL nm_ui_get_active_root(void** out_root) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    auto& s = state();
    void* captured = nullptr;
    (void)s.live_hooks.ui_get_root(&captured);
    return s.phase1.ui_get_active_root(captured, out_root);
}

NM_API nm_status_t NM_CALL nm_ui_get_child_count(void* parent_control, uint32_t* out_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_child_count(parent_control, out_count);
}

NM_API nm_status_t NM_CALL nm_ui_get_child_at(void* parent_control, uint32_t index, void** out_child) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_child_at(parent_control, index, out_child);
}

NM_API nm_status_t NM_CALL nm_ui_get_vtable(void* control, uint64_t* out_vtable) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_vtable(control, out_vtable);
}

NM_API nm_status_t NM_CALL nm_ui_get_control_tag(void* control, uint16_t* out_tag) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_control_tag(control, out_tag);
}

NM_API nm_status_t NM_CALL nm_ui_get_control_id(void* control, char* out_utf8, size_t capacity, size_t* out_length) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_control_id(control, out_utf8, capacity, out_length);
}

NM_API nm_status_t NM_CALL nm_ui_get_control_parent(void* control, void** out_parent) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_get_control_parent(control, out_parent);
}

NM_API nm_status_t NM_CALL nm_ui_is_visible(void* control, int32_t* out_visible) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_is_visible(control, out_visible);
}

NM_API nm_status_t NM_CALL nm_ui_set_width(void* control, float width) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_set_width(control, width);
}

NM_API nm_status_t NM_CALL nm_ui_set_height(void* control, float height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_set_height(control, height);
}

NM_API nm_status_t NM_CALL nm_ui_create_checkbox_child(void* parent_control, const char* caption_utf8, void** out_checkbox) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_create_checkbox_child(parent_control, caption_utf8, out_checkbox);
}

NM_API nm_status_t NM_CALL nm_ui_create_stack_layout(void* parent_control, int32_t vertical, void** out_layout) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_create_stack_layout(parent_control, vertical, out_layout);
}

NM_API nm_status_t NM_CALL nm_ui_layout_update(void* control) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_layout_update(control);
}

NM_API nm_status_t NM_CALL nm_ui_set_anchor(void* control, uint32_t x_anchor, float x_offset, uint32_t y_anchor, float y_offset) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.ui_set_anchor(control, x_anchor, x_offset, y_anchor, y_offset);
}

NM_API nm_status_t NM_CALL nm_screens_get_state(nm_screens_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.screens_get_state(out_state);
}

NM_API nm_status_t NM_CALL nm_screens_get_state_ex(nm_screens_state_t* out_state, nm_screens_extra_t* extra) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    if (!extra) return NM_ERR_INVALID_ARG;
    return state().phase1.screens_get_state(out_state, extra);
}

NM_API nm_status_t NM_CALL nm_screens_set_callback(nm_screen_event_callback_t cb, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.screens_set_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_input_set_callback(nm_input_callback_t cb, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.input_set_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_input_is_text_focused(int32_t* out_focused) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.input_is_text_focused(out_focused);
}

NM_API nm_status_t NM_CALL nm_hover_get_state(nm_hover_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.hover_get_state(out_state);
}

NM_API nm_status_t NM_CALL nm_pregame_set_callbacks(
    nm_pregame_creating_callback_t on_creating,
    nm_pregame_created_callback_t  on_created,
    void*                          user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase1.pregame_set_callbacks(on_creating, on_created, user_data);
}

NM_API void NM_CALL nm_dispatch_screen_event(int32_t event_kind, void* primary_handle, uint64_t param0) {
    if (!state().initialized) return;
    state().phase1.dispatch_screen_event(event_kind, primary_handle, param0);
}

NM_API int32_t NM_CALL nm_dispatch_input_event(const nm_input_event_t* ev) {
    if (!state().initialized) return 0;
    return state().phase1.dispatch_input_event(ev);
}

NM_API int32_t NM_CALL nm_dispatch_pregame_creating(
    const char* name_utf8,
    const char* league_utf8,
    const char* start_state_utf8,
    char*       out_start_state_utf8,
    size_t      out_capacity) {
    if (!state().initialized) return 0;
    return state().phase1.dispatch_pregame_creating(
        name_utf8, league_utf8, start_state_utf8, out_start_state_utf8, out_capacity);
}

NM_API void NM_CALL nm_dispatch_pregame_created(const char* name_utf8, const char* league_utf8, uint16_t result_code) {
    if (!state().initialized) return;
    state().phase1.dispatch_pregame_created(name_utf8, league_utf8, result_code);
}

/* --- ABI 0.4.0 exports --- */

NM_API nm_status_t NM_CALL nm_world_get_local_player(nm_world_entity_snapshot_t* out_entity) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_get_local_player(out_entity);
}

NM_API nm_status_t NM_CALL nm_world_list_entities(
    const nm_world_entity_query_t* query,
    nm_world_entity_snapshot_t*    out_buf,
    uint32_t                       capacity,
    uint32_t*                      out_count,
    uint32_t*                      out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_list_entities(query, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_get_entity(uint32_t entity_id, nm_world_entity_snapshot_t* out_entity) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_get_entity(entity_id, out_entity);
}

NM_API nm_status_t NM_CALL nm_world_create_client_object(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    uint64_t*   out_handle) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_create_client_object(metadata_utf8, x, y, z, out_handle);
}

NM_API nm_status_t NM_CALL nm_world_remove_client_object(uint64_t handle) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_remove_client_object(handle);
}

NM_API nm_status_t NM_CALL nm_stats_read_entity(uint32_t entity_id, int32_t stat_id, int32_t* out_value) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.stats_read_entity(entity_id, stat_id, out_value);
}

NM_API nm_status_t NM_CALL nm_stats_set_local_entity(uint32_t entity_id, int32_t stat_id, int32_t value) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.stats_set_local_entity(entity_id, stat_id, value);
}

NM_API nm_status_t NM_CALL nm_stats_list_entity(
    uint32_t         entity_id,
    nm_stat_entry_t* out_buf,
    uint32_t         capacity,
    uint32_t*        out_count,
    uint32_t*        out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.stats_list_entity(entity_id, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_lifecycle_get_area_info(nm_area_info_t* out_info) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.lifecycle_get_area_info(out_info);
}

NM_API nm_status_t NM_CALL nm_lifecycle_set_area_callback(nm_area_event_callback_t cb, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.lifecycle_set_area_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_filter_get_state(nm_item_filter_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.filter_get_state(out_state);
}

NM_API nm_status_t NM_CALL nm_filter_reload(void) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.filter_reload();
}

NM_API nm_status_t NM_CALL nm_filter_get_world_item_result(uint32_t entity_id, nm_item_filter_result_t* out_result) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.filter_get_world_item_result(entity_id, out_result);
}

NM_API nm_status_t NM_CALL nm_filter_evaluate_entity(uint32_t entity_id, nm_item_filter_result_t* out_result) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.filter_evaluate_entity(entity_id, out_result);
}

NM_API nm_status_t NM_CALL nm_filter_set_reload_callback(nm_filter_reload_callback_t cb, void* user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.filter_set_reload_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_camera_get_state(nm_camera_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.camera_get_state(out_state);
}

NM_API nm_status_t NM_CALL nm_camera_world_to_screen(
    float    wx,
    float    wy,
    float    wz,
    float*   out_sx,
    float*   out_sy,
    int32_t* out_in_front) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.camera_world_to_screen(wx, wy, wz, out_sx, out_sy, out_in_front);
}

NM_API nm_status_t NM_CALL nm_camera_set_zoom_override(float zoom_override) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.camera_set_zoom_override(zoom_override);
}

NM_API void NM_CALL nm_dispatch_area_event(int32_t event_kind, const nm_area_info_t* area_info) {
    if (!state().initialized) return;
    state().phase2.dispatch_area_event(event_kind, area_info);
}

NM_API void NM_CALL nm_dispatch_filter_reloaded(int32_t succeeded, const nm_item_filter_state_t* filter_state) {
    if (!state().initialized) return;
    state().phase2.dispatch_filter_reloaded(succeeded, filter_state);
}

/* --- ABI 0.5.0 exports --- */

NM_API nm_status_t NM_CALL nm_ui_create_control(
    int32_t     kind,
    void*       parent_control,
    const char* id_utf8,
    void**      out_control) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_create_control(kind, parent_control, id_utf8, out_control);
}

NM_API nm_status_t NM_CALL nm_ui_create_control_by_name(
    void*       parent_control,
    const char* type_name_utf8,
    const char* id_utf8,
    void**      out_control) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_create_control_by_name(parent_control, type_name_utf8, id_utf8, out_control);
}

NM_API nm_status_t NM_CALL nm_ui_set_font(
    void*       control,
    const char* font_id_utf8,
    uint32_t    font_size) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_font(control, font_id_utf8, font_size);
}

NM_API nm_status_t NM_CALL nm_ui_set_control_color(
    void*    control,
    int32_t  color_slot,
    uint32_t rgba) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_control_color(control, color_slot, rgba);
}

NM_API nm_status_t NM_CALL nm_ui_measure_text(
    void*       control,
    const char* text_utf8,
    float*      out_width,
    float*      out_height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_measure_text(control, text_utf8, out_width, out_height);
}

NM_API nm_status_t NM_CALL nm_ui_set_text_align(
    void*   control,
    int32_t align) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_text_align(control, align);
}

NM_API nm_status_t NM_CALL nm_ui_set_button_state_image(
    void*       control,
    int32_t     image_state,
    const char* texture_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_button_state_image(control, image_state, texture_path_utf8);
}

NM_API nm_status_t NM_CALL nm_ui_set_background_texture(
    void*       control,
    const char* texture_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_background_texture(control, texture_path_utf8);
}

NM_API nm_status_t NM_CALL nm_ui_set_border_sprites(
    void*              control,
    const char* const* paths_utf8,
    uint32_t           count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_border_sprites(control, paths_utf8, count);
}

NM_API nm_status_t NM_CALL nm_ui_set_auto_size(
    void*   control,
    int32_t auto_width,
    int32_t auto_height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_set_auto_size(control, auto_width, auto_height);
}

NM_API nm_status_t NM_CALL nm_ui_textbox_set_empty_text(
    void*       textbox_control,
    const char* text_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_textbox_set_empty_text(textbox_control, text_utf8);
}

NM_API nm_status_t NM_CALL nm_ui_picture_set_texture(void* picture_control, const char* texture_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_picture_set_texture(picture_control, texture_path_utf8);
}

NM_API nm_status_t NM_CALL nm_ui_scrollable_get_scroll(void* ctrl, float* out_offset, float* out_max) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_scrollable_get_scroll(ctrl, out_offset, out_max);
}

NM_API nm_status_t NM_CALL nm_ui_scrollable_set_scroll(void* ctrl, float offset) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_scrollable_set_scroll(ctrl, offset);
}

NM_API nm_status_t NM_CALL nm_ui_scrollable_get_content(void* ctrl, void** out_content) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_scrollable_get_content(ctrl, out_content);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_get_count(void* ctrl, uint32_t* out_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_get_count(ctrl, out_count);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_get_active(void* ctrl, int32_t* out_index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_get_active(ctrl, out_index);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_select(void* ctrl, int32_t index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_select(ctrl, index);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_add_tab(
    void*       ctrl,
    const char* label_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_add_tab(ctrl, label_utf8, style, hidden, out_page);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_subscribe_changed(ctrl, cb, user_data, out_sub);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_get_count(void* ctrl, uint32_t* out_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_get_count(ctrl, out_count);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_get_selected(void* ctrl, int32_t* out_index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_get_selected(ctrl, out_index);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_is_open(void* ctrl, int32_t* out_open) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_is_open(ctrl, out_open);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_close_dropdown(void* ctrl, int32_t* out_closed) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_close_dropdown(ctrl, out_closed);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_get_drop_height(void* ctrl, int32_t* out_height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_get_drop_height(ctrl, out_height);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_set_drop_height(void* ctrl, int32_t height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_set_drop_height(ctrl, height);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_set_selected(void* ctrl, int32_t index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_set_selected(ctrl, index);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_add_item(
    void*       ctrl,
    const char* text_utf8,
    int32_t     enabled,
    uint32_t    tag,
    uint32_t*   out_index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_add_item(ctrl, text_utf8, enabled, tag, out_index);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_clear(void* ctrl) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_clear(ctrl);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_combobox_subscribe_changed(ctrl, cb, user_data, out_sub);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_get_count(void* ctrl, uint32_t* out_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_get_count(ctrl, out_count);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_get_selected(void* ctrl, int32_t* out_index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_get_selected(ctrl, out_index);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_set_selected(void* ctrl, int32_t index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_set_selected(ctrl, index);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_insert_item(
    void*    ctrl,
    uint32_t index,
    void*    child_control,
    uint64_t item_user_data) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_insert_item(ctrl, index, child_control, item_user_data);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_clear(void* ctrl) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_clear(ctrl);
}

NM_API nm_status_t NM_CALL nm_ui_listbox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_listbox_subscribe_changed(ctrl, cb, user_data, out_sub);
}

NM_API nm_status_t NM_CALL nm_tooltip_set_item_augment_callback(
    nm_tooltip_augment_callback_t cb,
    void*                         user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.tooltip_set_item_augment_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_tooltip_add_item_section(
    void*       popup_control,
    const char* text_utf8,
    uint32_t    rgba,
    int32_t     add_separator) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.tooltip_add_item_section(popup_control, text_utf8, rgba, add_separator);
}

NM_API nm_status_t NM_CALL nm_tooltip_invalidate_hovered(uint32_t* out_invalidated_count) {
    if (out_invalidated_count) *out_invalidated_count = 0u;
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.tooltip_invalidate_hovered(out_invalidated_count);
}

NM_API nm_status_t NM_CALL nm_affinity_set_router_callback(
    nm_affinity_route_callback_t cb,
    void*                        user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.affinity_set_router_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_geal_register_builtin(
    const char*                name_utf8,
    uint32_t                   min_args,
    uint32_t                   max_args,
    int32_t                    has_return,
    nm_geal_builtin_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.geal_register_builtin(name_utf8, min_args, max_args, has_return, cb, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_geal_unregister_builtin(uint64_t handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.geal_unregister_builtin(handle);
}

NM_API nm_status_t NM_CALL nm_geal_invoke_function(
    uint32_t    entity_id,
    const char* script_or_fn_utf8,
    const char* args_json_utf8,
    char*       out_result_utf8,
    size_t      capacity,
    size_t*     out_len) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.geal_invoke_function(entity_id, script_or_fn_utf8, args_json_utf8, out_result_utf8, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_ruleset_register_native(
    uint32_t                             ruleset_id,
    const nm_native_ruleset_callbacks_t* callbacks,
    void*                                user_data,
    uint64_t*                            out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ruleset_register_native(ruleset_id, callbacks, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_ruleset_unregister_native(uint64_t handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ruleset_unregister_native(handle);
}

NM_API nm_status_t NM_CALL nm_ui_register_custom_control_kind(
    const char*                             kind_name_utf8,
    const nm_custom_ui_control_callbacks_t* callbacks,
    void*                                   user_data,
    uint64_t*                               out_handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_register_custom_control_kind(kind_name_utf8, callbacks, user_data, out_handle);
}

NM_API nm_status_t NM_CALL nm_ui_unregister_custom_control_kind(uint64_t handle) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_unregister_custom_control_kind(handle);
}

NM_API void NM_CALL nm_dispatch_tooltip_augment(
    void*                     popup_control,
    const nm_item_snapshot_t* item,
    int32_t                   alt_held) {
    if (!state().initialized) return;
    state().phase4.dispatch_tooltip_augment(popup_control, item, alt_held);
}

NM_API int32_t NM_CALL nm_dispatch_affinity_route(
    const nm_item_snapshot_t*   item,
    int32_t                     stash_kind,
    nm_affinity_route_result_t* out_result) {
    if (!state().initialized) return 0;
    return state().phase4.dispatch_affinity_route(item, stash_kind, out_result);
}

/* --- ABI 0.6.0 exports --- */

NM_API nm_status_t NM_CALL nm_stack_set_u32_wire_enabled(int32_t enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.stack_set_u32_wire_enabled(enabled);
}

NM_API nm_status_t NM_CALL nm_stack_set_format_millions_enabled(int32_t enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.stack_set_format_millions_enabled(enabled);
}

NM_API nm_status_t NM_CALL nm_stack_set_entity_override(uint32_t entity_id, uint32_t stack_size) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.stack_set_entity_override(entity_id, stack_size);
}

NM_API nm_status_t NM_CALL nm_ui_set_compact_sockets_enabled(int32_t enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.ui_set_compact_sockets_enabled(enabled);
}

NM_API nm_status_t NM_CALL nm_world_play_effect(uint32_t target_entity_id, const char* effect_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_play_effect(target_entity_id, effect_path_utf8);
}

NM_API nm_status_t NM_CALL nm_world_play_effect_ex(
    const char*                  effect_path_utf8,
    const nm_effect_placement_t* placement,
    nm_effect_handle_t*          out_handle) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_play_effect_ex(effect_path_utf8, placement, out_handle);
}

NM_API nm_status_t NM_CALL nm_world_effect_set_transform(
    nm_effect_handle_t handle,
    float              x,
    float              y,
    float              z,
    float              rotation_rad,
    float              scale) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_effect_set_transform(handle, x, y, z, rotation_rad, scale);
}

NM_API nm_status_t NM_CALL nm_world_effect_set_param(
    nm_effect_handle_t handle,
    const char*        name_utf8,
    float              x,
    float              y,
    float              z,
    float              w) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_effect_set_param(handle, name_utf8, x, y, z, w);
}

NM_API nm_status_t NM_CALL nm_world_effect_stop(
    nm_effect_handle_t handle,
    uint8_t            let_particles_finish) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_effect_stop(handle, let_particles_finish);
}

NM_API nm_status_t NM_CALL nm_world_preload_effect(const char* effect_path_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_preload_effect(effect_path_utf8);
}

NM_API nm_status_t NM_CALL nm_set_shader_diag_callback(
    nm_shader_diag_callback_t cb,
    void*                     user_data) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().live_hooks.set_shader_diag_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_world_get_bone_world_position(
    uint32_t    entity_id,
    const char* bone_name_utf8,
    float*      out_x,
    float*      out_y,
    float*      out_z) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_get_bone_world_position(entity_id, bone_name_utf8, out_x, out_y, out_z);
}

NM_API nm_status_t NM_CALL nm_world_create_client_object_ex(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    float       rotation_rad,
    float       scale,
    uint64_t*   out_handle) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase5.world_create_client_object_ex(metadata_utf8, x, y, z, rotation_rad, scale, out_handle);
}

/* --- ABI 0.7.0 exports --- */

NM_API nm_status_t NM_CALL nm_world_get_player_allocation_key(
    uint32_t  entity_id,
    uint32_t* out_key) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_get_player_allocation_key(entity_id, out_key);
}

NM_API nm_status_t NM_CALL nm_world_get_world_item_allocation(
    uint32_t                    entity_id,
    nm_world_item_allocation_t* out_alloc) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_get_world_item_allocation(entity_id, out_alloc);
}

NM_API nm_status_t NM_CALL nm_world_get_entity_life_pools(
    uint32_t         entity_id,
    nm_life_pools_t* out_pools) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_get_entity_life_pools(entity_id, out_pools);
}

NM_API nm_status_t NM_CALL nm_world_has_player_quest_flag(
    uint32_t entity_id,
    uint32_t flag_id,
    int32_t  is_league_flag,
    int32_t* out_has_flag) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_has_player_quest_flag(entity_id, flag_id, is_league_flag, out_has_flag);
}

NM_API nm_status_t NM_CALL nm_world_list_player_quest_flags(
    uint32_t  entity_id,
    int32_t   is_league_flag,
    uint32_t* out_flag_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase2.world_list_player_quest_flags(
        entity_id, is_league_flag, out_flag_ids, capacity, out_count, out_total);
}

/* --- ABI 0.8.0 exports: Generic Dear ImGui + ImPlot Overlay --- */

static_assert(sizeof(nm_overlay_state_t) == 64u, "nm_overlay_state_t must be 64 bytes");
static_assert(sizeof(nm_overlay_config_t) == 32u, "nm_overlay_config_t must be 32 bytes");
static_assert(NM_ABI_VERSION == 0x00000C00u, "NM_ABI_VERSION must be 0.12.0");
static_assert(sizeof(nm_abi_table_t) == 1936u, "nm_abi_table_t must be 1936 bytes (8 + 241*8)");
static_assert(offsetof(nm_abi_table_t, files_hot_reload_all) == 8u + 240u * 8u, "ABI 0.12.0 slot 240");

NM_API nm_status_t NM_CALL nm_overlay_get_state(nm_overlay_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().get_state(out_state);
}

NM_API nm_status_t NM_CALL nm_overlay_set_visible(int32_t visible) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().set_visible(visible);
}

NM_API nm_status_t NM_CALL nm_overlay_set_config(const nm_overlay_config_t* config) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().set_config(config);
}

NM_API nm_status_t NM_CALL nm_overlay_submit_frame(
    const uint8_t* cmd_bytes,
    uint32_t       cmd_len,
    uint64_t       frame_seq) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().submit_frame(cmd_bytes, cmd_len, frame_seq);
}

NM_API nm_status_t NM_CALL nm_overlay_poll_events(
    uint8_t*  out_bytes,
    uint32_t  capacity,
    uint32_t* out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().poll_events(out_bytes, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_overlay_upload_texture(
    uint32_t       texture_id,
    uint32_t       width,
    uint32_t       height,
    const uint8_t* rgba_pixels) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().upload_texture(texture_id, width, height, rgba_pixels);
}

NM_API nm_status_t NM_CALL nm_overlay_destroy_texture(uint32_t texture_id) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().destroy_texture(texture_id);
}

NM_API nm_status_t NM_CALL nm_overlay_request_screenshot(
    int32_t   include_overlay,
    uint64_t* out_request_id) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().request_screenshot(include_overlay, out_request_id);
}

NM_API nm_status_t NM_CALL nm_overlay_read_screenshot(
    uint64_t  request_id,
    uint32_t* out_width,
    uint32_t* out_height,
    uint8_t*  out_rgba,
    uint32_t  capacity,
    uint32_t* out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().read_screenshot(
        request_id, out_width, out_height, out_rgba, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_overlay_read_logs(
    uint64_t  since_seq,
    char*     out_utf8,
    uint32_t  capacity,
    uint32_t* out_len,
    uint64_t* out_next_seq) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    if (!out_len) return NM_ERR_INVALID_ARG;
    bool too_small = false;
    const size_t n = logger_read_since(since_seq, out_utf8, capacity, out_next_seq, &too_small);
    *out_len = static_cast<uint32_t>(n);
    return too_small ? NM_ERR_BUFFER_TOO_SMALL : NM_OK;
}

NM_API nm_status_t NM_CALL nm_overlay_set_window_mode(
    int32_t mode,
    int32_t width,
    int32_t height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().set_window_mode(mode, width, height);
}

NM_API nm_status_t NM_CALL nm_overlay_send_input(
    uint32_t kind,
    uint32_t code,
    int32_t  x,
    int32_t  y,
    int32_t  delta) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return overlay::OverlayRuntime::instance().send_input(kind, code, x, y, delta);
}

/* --- ABI 0.9.0 exports: Stage 1 UI Completeness, 3D Audio, Inventory/Stash, World/Stats/GEAL & Local Chat --- */

NM_API nm_status_t NM_CALL nm_ui_picture_set_texture_ex(
    void*       picture_control,
    const char* texture_path_utf8,
    int32_t     resize_to_image) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_picture_set_texture_ex(picture_control, texture_path_utf8, resize_to_image);
}

NM_API nm_status_t NM_CALL nm_ui_scrollable_set_range(
    void* ctrl,
    float min_offset,
    float max_offset) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_scrollable_set_range(ctrl, min_offset, max_offset);
}

NM_API nm_status_t NM_CALL nm_ui_scrollable_update_bounds(void* ctrl) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_scrollable_update_bounds(ctrl);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_add_tab_ex(
    void*       ctrl,
    const char* label_utf8,
    const char* icon_path_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_add_tab_ex(ctrl, label_utf8, icon_path_utf8, style, hidden, out_page);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_clear_tabs(void* ctrl) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_tab_container_clear_tabs(ctrl);
}

NM_API nm_status_t NM_CALL nm_ui_tab_container_set_colors(
    void*    ctrl,
    uint32_t index,
    uint32_t background_argb,
    uint32_t foreground_argb,
    uint32_t color_mask) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase4.ui_tab_container_set_colors(ctrl, index, background_argb, foreground_argb, color_mask);
}

NM_API nm_status_t NM_CALL nm_ui_combobox_get_selected_text(
    void*   ctrl,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_combobox_get_selected_text(ctrl, out_utf8, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_ui_set_auto_width(void* ctrl, int32_t enabled) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_set_auto_width(ctrl, enabled);
}

NM_API nm_status_t NM_CALL nm_ui_label_set_color(void* label_ctrl, uint32_t rgba) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_label_set_color(label_ctrl, rgba);
}

NM_API nm_status_t NM_CALL nm_ui_get_text(
    void*   ctrl,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_get_text(ctrl, out_utf8, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_ui_classify_control(void* ctrl, int32_t* out_kind) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_classify_control(ctrl, out_kind);
}

NM_API nm_status_t NM_CALL nm_ui_add_child(void* parent_ctrl, void* child_ctrl, int32_t index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_add_child(parent_ctrl, child_ctrl, index);
}

NM_API nm_status_t NM_CALL nm_ui_ingame_close_all_panels(void) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_ingame_close_all_panels();
}

NM_API nm_status_t NM_CALL nm_ui_split_window_show(
    uint32_t inv_id,
    uint32_t item_id,
    uint32_t max_stack,
    uint16_t flags,
    uint16_t extra) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_split_window_show(inv_id, item_id, max_stack, flags, extra);
}

NM_API nm_status_t NM_CALL nm_ui_inventory_set_cosmetics(int32_t cosmetics_tab) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.ui_inventory_set_cosmetics(cosmetics_tab);
}

NM_API nm_status_t NM_CALL nm_audio_play_ogg_3d(
    const char* virtual_or_disk_path_utf8,
    float       x,
    float       y,
    float       z,
    float       volume,
    float       min_distance,
    float       max_distance,
    int32_t     loop,
    int32_t*    out_handle) {
    ActiveWork work;
    auto& s = state();
    const uint64_t host_epoch = s.startup.epoch.load(std::memory_order_acquire);
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return s.audio.play_ogg_3d(
        virtual_or_disk_path_utf8, x, y, z, volume, min_distance, max_distance, loop, out_handle, host_epoch);
}

NM_API nm_status_t NM_CALL nm_audio_set_channel_3d(
    int32_t channel_handle,
    float   x,
    float   y,
    float   z,
    float   min_distance,
    float   max_distance) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().audio.set_channel_3d_attributes(channel_handle, x, y, z, min_distance, max_distance);
}

NM_API nm_status_t NM_CALL nm_audio_set_listener_3d(
    float pos_x, float pos_y, float pos_z,
    float fwd_x, float fwd_y, float fwd_z,
    float up_x,  float up_y,  float up_z) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().audio.set_listener_3d_attributes(
        pos_x, pos_y, pos_z, fwd_x, fwd_y, fwd_z, up_x, up_y, up_z);
}

NM_API nm_status_t NM_CALL nm_inv_get_info(uint32_t inv_id, nm_inventory_info_t* out_info) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.inv_get_info(inv_id, out_info);
}

NM_API nm_status_t NM_CALL nm_inv_list_items(
    uint32_t            inv_id,
    nm_item_snapshot_t* out_buf,
    uint32_t            capacity,
    uint32_t*           out_count,
    uint32_t*           out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.inv_list_items(inv_id, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_item_get_extra(void* item_entity, nm_item_extra_t* out_extra) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.item_get_extra(item_entity, out_extra);
}

NM_API nm_status_t NM_CALL nm_stash_list_tabs(
    uint32_t             stash_mode,
    nm_stash_tab_info_t* out_buf,
    uint32_t             capacity,
    uint32_t*            out_count,
    uint32_t*            out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.stash_list_tabs(stash_mode, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_stash_select_tab(uint32_t stash_mode, uint32_t tab_index) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.stash_select_tab(stash_mode, tab_index);
}

NM_API nm_status_t NM_CALL nm_stash_get_affinities(
    uint32_t              stash_mode,
    nm_affinity_target_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.stash_get_affinities(stash_mode, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_get_entity_extra(
    uint32_t                 entity_id,
    nm_world_entity_extra_t* out_extra) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_entity_extra(entity_id, out_extra);
}

NM_API nm_status_t NM_CALL nm_world_get_label_state(nm_world_label_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_label_state(out_state);
}

NM_API nm_status_t NM_CALL nm_world_set_entity_lifecycle_callback(
    nm_entity_lifecycle_callback_t cb,
    void*                          user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_set_entity_lifecycle_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_screens_get_panel_handles(nm_screens_panels_ex_t* out_panels) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.screens_get_panel_handles(out_panels);
}

NM_API nm_status_t NM_CALL nm_chat_add_local(
    const char* sender_utf8,
    const char* text_utf8,
    uint32_t    argb_color) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.chat_add_local(sender_utf8, text_utf8, argb_color);
}

NM_API nm_status_t NM_CALL nm_camera_get_state_ex(nm_camera_state_ex_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.camera_get_state_ex(out_state);
}

NM_API nm_status_t NM_CALL nm_camera_set_overrides(const nm_camera_override_t* overrides) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.camera_set_overrides(overrides);
}

NM_API nm_status_t NM_CALL nm_filter_list_installed(
    nm_item_filter_entry_t* out_buf,
    uint32_t                capacity,
    uint32_t*               out_count,
    uint32_t*               out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.filter_list_installed(out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_filter_select(
    const char* name_or_path_utf8,
    uint32_t    filter_kind) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.filter_select(name_or_path_utf8, filter_kind);
}

NM_API nm_status_t NM_CALL nm_filter_parse_and_evaluate(
    const char*              filter_text_utf8,
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result,
    char*                    out_custom_sound_utf8,
    size_t                   sound_capacity,
    size_t*                  out_sound_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.filter_parse_and_evaluate(
        filter_text_utf8, entity_id, out_result, out_custom_sound_utf8, sound_capacity, out_sound_len);
}

NM_API nm_status_t NM_CALL nm_filter_get_world_item_custom_sound(
    uint32_t entity_id,
    char*    out_utf8,
    size_t   capacity,
    size_t*  out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.filter_get_world_item_custom_sound(entity_id, out_utf8, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_stats_set_changed_callback(
    nm_stat_changed_callback_t cb,
    void*                      user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.stats_set_changed_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_geal_get_stock_builtin_count(uint32_t* out_count) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.geal_get_stock_builtin_count(out_count);
}

NM_API nm_status_t NM_CALL nm_geal_get_stock_builtin_at(
    uint32_t index,
    char*    out_name_utf8,
    size_t   capacity,
    size_t*  out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.geal_get_stock_builtin_at(index, out_name_utf8, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_lookup_offset(const char* name, uint32_t* out_offset) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.lookup_offset(name, out_offset);
}

NM_API nm_status_t NM_CALL nm_lookup_constant(
    const char* name,
    int64_t*    out_int,
    char*       out_str_utf8,
    size_t      capacity,
    size_t*     out_len,
    int32_t*    out_is_string) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.lookup_constant(name, out_int, out_str_utf8, capacity, out_len, out_is_string);
}

NM_API void NM_CALL nm_dispatch_entity_lifecycle(
    int32_t                           event_kind,
    uint32_t                          entity_id,
    const nm_world_entity_snapshot_t* snapshot) {
    if (!state().initialized) return;
    state().phase6.dispatch_entity_lifecycle(event_kind, entity_id, snapshot);
}

NM_API void NM_CALL nm_dispatch_stat_changed(
    uint32_t entity_id,
    int32_t  stat_id,
    int32_t  new_value) {
    if (!state().initialized) return;
    state().phase6.dispatch_stat_changed(entity_id, stat_id, new_value);
}

/* --- ABI 0.9.0 Stage 2 exports: Batches 1..5 Deep Game-State Integration --- */

NM_API nm_status_t NM_CALL nm_item_get_details(void* item_entity, nm_item_details_t* out_details) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.item_get_details(item_entity, out_details);
}

NM_API nm_status_t NM_CALL nm_item_list_mods(
    void*          item_entity,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.item_list_mods(item_entity, mod_kind_mask, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_item_get_sockets(void* item_entity, nm_item_sockets_t* out_sockets) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.item_get_sockets(item_entity, out_sockets);
}

NM_API nm_status_t NM_CALL nm_world_list_entity_buffs(
    uint32_t        entity_id,
    nm_buff_info_t* out_buf,
    uint32_t        capacity,
    uint32_t*       out_count,
    uint32_t*       out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_list_entity_buffs(entity_id, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_set_buff_callback(
    nm_buff_event_callback_t cb,
    void*                    user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_set_buff_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_world_get_player_identity(
    uint32_t              entity_id,
    nm_player_identity_t* out_identity) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_player_identity(entity_id, out_identity);
}

NM_API nm_status_t NM_CALL nm_world_set_player_lifecycle_callback(
    nm_player_lifecycle_callback_t cb,
    void*                          user_data) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_set_player_lifecycle_callback(cb, user_data);
}

NM_API nm_status_t NM_CALL nm_world_get_actor_state(
    uint32_t          entity_id,
    nm_actor_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_actor_state(entity_id, out_state);
}

NM_API nm_status_t NM_CALL nm_player_poll_action_events(
    nm_action_event_t* out_events,
    uint32_t           capacity,
    uint32_t*          out_count,
    uint64_t*          out_dropped) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    const uintptr_t actor = capacity && actions::can_capture() ? state().phase6.local_player_actor() : 0;
    return actions::poll_events(actor, out_events, capacity, out_count, out_dropped);
}

NM_API nm_status_t NM_CALL nm_world_list_actor_skills(
    uint32_t          entity_id,
    nm_actor_skill_t* out_buf,
    uint32_t          capacity,
    uint32_t*         out_count,
    uint32_t*         out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_list_actor_skills(entity_id, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_list_deployed_objects(
    uint32_t              entity_id,
    nm_deployed_object_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_list_deployed_objects(entity_id, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_get_terrain_info(nm_terrain_info_t* out_info) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_terrain_info(out_info);
}

NM_API nm_status_t NM_CALL nm_world_read_terrain_walkability(
    uint32_t  layer,
    uint8_t*  out_buf,
    uint32_t  capacity,
    uint32_t* out_len) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_read_terrain_walkability(layer, out_buf, capacity, out_len);
}

NM_API nm_status_t NM_CALL nm_world_get_terrain_height(
    float   coord_x,
    float   coord_y,
    int32_t is_grid_coords,
    float*  out_height) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_terrain_height(coord_x, coord_y, is_grid_coords, out_height);
}

NM_API nm_status_t NM_CALL nm_world_list_minimap_icons(
    nm_minimap_icon_t* out_buf,
    uint32_t           capacity,
    uint32_t*          out_count,
    uint32_t*          out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_list_minimap_icons(out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_passive_get_tree_state(
    int32_t                  is_atlas,
    nm_passive_tree_state_t* out_state) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.passive_get_tree_state(is_atlas, out_state);
}

NM_API nm_status_t NM_CALL nm_passive_list_allocated(
    int32_t   is_atlas,
    int32_t   include_clusters,
    uint16_t* out_node_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.passive_list_allocated(is_atlas, include_clusters, out_node_ids, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_passive_set_search_text(
    int32_t     is_atlas,
    const char* query_utf8) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.passive_set_search_text(is_atlas, query_utf8);
}

NM_API nm_status_t NM_CALL nm_world_list_monster_mods(
    uint32_t       entity_id,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_list_monster_mods(entity_id, mod_kind_mask, out_buf, capacity, out_count, out_total);
}

NM_API nm_status_t NM_CALL nm_world_get_ground_effect(
    uint32_t            entity_id,
    nm_ground_effect_t* out_effect) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.world_get_ground_effect(entity_id, out_effect);
}

NM_API nm_status_t NM_CALL nm_screens_get_p2_panels(nm_screens_panels_p2_t* out_panels) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.screens_get_p2_panels(out_panels);
}

NM_API nm_status_t NM_CALL nm_net_register_packet_observer(
    uint32_t                      flags_mask,
    nm_packet_observer_callback_t cb,
    void*                         user_data,
    uint64_t*                     out_token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.net_register_packet_observer(flags_mask, cb, user_data, out_token);
}

NM_API nm_status_t NM_CALL nm_net_unregister_packet_observer(uint64_t token) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().phase6.net_unregister_packet_observer(token);
}

NM_API void NM_CALL nm_dispatch_buff_event(
    int32_t               event_kind,
    uint32_t              entity_id,
    uint16_t              instance_id,
    const nm_buff_info_t* buff_or_null) {
    if (!state().initialized) return;
    state().phase6.dispatch_buff_event(event_kind, entity_id, instance_id, buff_or_null);
}

NM_API void NM_CALL nm_dispatch_player_lifecycle(
    int32_t  event_kind,
    uint32_t entity_id,
    uint32_t param0,
    uint32_t param1) {
    if (!state().initialized) return;
    state().phase6.dispatch_player_lifecycle(event_kind, entity_id, param0, param1);
}

NM_API void NM_CALL nm_dispatch_packet_observed(
    int32_t        direction,
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       payload_len) {
    ActiveWork work;
    if (!work.admitted()) return;
    state().phase6.dispatch_packet_observed(direction, opcode, ruleset_id, payload, payload_len);
}

extern "C++" {
static std::unique_lock<std::mutex> enter_widget_mutation() {
    auto& s = state();
    const auto epoch = s.startup.epoch.load();
    if (!s.initialized) return {};
#if defined(NATIVEMODS_SHIM_STATIC)
    if (hook_test::before_widget_mutation) hook_test::before_widget_mutation();
#endif
    auto lock = s.startup.enter(s.init_mutex, epoch);
    if (!lock || !s.initialized) return {};
    return lock;
}
}

NM_API nm_status_t NM_CALL nm_atlas_widget_register(
    const nm_atlas_widget_desc_t* desc,
    uint32_t*                     out_widget_id) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_widget_register(desc, out_widget_id);
}

NM_API nm_status_t NM_CALL nm_atlas_widget_update(
    uint32_t                      widget_id,
    const nm_atlas_widget_desc_t* desc) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_widget_update(widget_id, desc);
}

NM_API nm_status_t NM_CALL nm_atlas_widget_unregister(uint32_t widget_id) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_widget_unregister(widget_id);
}

NM_API nm_status_t NM_CALL nm_atlas_widget_clear_all(void) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    atlas_widget_clear_all();
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_atlas_widget_set_click_callback(
    nm_atlas_widget_click_fn callback,
    void*                    user_data) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    atlas_widget_set_click_callback(callback, user_data);
    return NM_OK;
}

NM_API uint8_t NM_CALL nm_atlas_widgets_is_ready(void) {
    if (!state().initialized) return 0u;
    return atlas_widgets_is_ready() ? 1u : 0u;
}

NM_API nm_status_t NM_CALL nm_atlas_cluster_register_also_grant(
    uint32_t reused_stat_id,
    uint32_t target_stat_id) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_cluster_register_also_grant(reused_stat_id, target_stat_id);
}

NM_API nm_status_t NM_CALL nm_atlas_cluster_clear_also_grants(void) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    atlas_cluster_clear_also_grants();
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_atlas_cluster_register_empty_node_rewrite(
    const char* source_prefix_utf8,
    const char* target_node_id_utf8) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_cluster_register_empty_node_rewrite(source_prefix_utf8, target_node_id_utf8);
}

NM_API nm_status_t NM_CALL nm_atlas_cluster_clear_empty_node_rewrites(void) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    atlas_cluster_clear_empty_node_rewrites();
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_atlas_cluster_set_marker_stat_id(uint32_t stat_id) {
    auto lock = enter_widget_mutation();
    if (!lock) return NM_ERR_NOT_INITIALIZED;
    return atlas_cluster_set_marker_stat_id(stat_id) ? NM_OK : NM_ERR_ALLOC_FAILED;
}

NM_API uint32_t NM_CALL nm_atlas_cluster_get_marker_stat_id(void) {
    if (!state().initialized) return 0u;
    return atlas_cluster_get_marker_stat_id();
}

NM_API nm_status_t NM_CALL nm_atlas_set_renderer_skip_vtable(const void* vtable) {
    if (!state().initialized) return NM_ERR_NOT_INITIALIZED;
    atlas_set_renderer_skip_vtable(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(vtable)));
    return NM_OK;
}

NM_API nm_status_t NM_CALL nm_custom_stash_get_active_page(
    uint32_t                     stash_mode,
    nm_custom_stash_page_info_t* out_info) {
    ActiveWork work;
    if (!work.admitted() || !state().initialized) return NM_ERR_NOT_INITIALIZED;
    return custom_stash_get_active_page(stash_mode, out_info);
}

NM_API nm_status_t NM_CALL nm_custom_stash_apply_layout(
    void*                         page_handle,
    const char*                   backdrop_dds_utf8,
    const nm_custom_stash_slot_t* slots,
    uint32_t                      slot_count) {
    ActiveWork work;
    if (!work.admitted() || !state().initialized) return NM_ERR_NOT_INITIALIZED;
    return custom_stash_apply_layout(page_handle, backdrop_dds_utf8, slots, slot_count, &state().live_hooks);
}

NM_API nm_status_t NM_CALL nm_custom_stash_clear_layout(void* page_handle) {
    ActiveWork work;
    if (!work.admitted() || !state().initialized) return NM_ERR_NOT_INITIALIZED;
    return custom_stash_clear_layout(page_handle, &state().live_hooks);
}

NM_API nm_status_t NM_CALL nm_bootstrap_managed_host(
    const char* hostfxr_path_utf8,
    const char* runtimeconfig_path_utf8,
    const char* host_assembly_path_utf8) {
    ActiveWork work;
    if (!work.admitted()) return NM_ERR_NOT_INITIALIZED;
    return state().clr.bootstrap_async_or_sync(
        hostfxr_path_utf8, runtimeconfig_path_utf8, host_assembly_path_utf8, &kAbiTable);
}

NM_API void NM_CALL LocalExileClientHost_ImportAnchor(void) {
    // Intentionally empty anchor export referenced by PE32+ import-table patcher (.nmimp).
}

} // extern "C"

#if defined(_WIN32)
namespace {

DWORD WINAPI DeferredInitThread(LPVOID) {
    if (g_in_dll_detach.load(std::memory_order_acquire)) {
        return 0;
    }
    const std::string dll_dir = wide_to_utf8(g_dll_dir_w);
    logger_init(dll_dir);
    if (g_in_dll_detach.load(std::memory_order_acquire)) {
        return 0;
    }
    try {
        ::nativemods::trace::init(dll_dir);
    } catch (...) {
        logger_logf("WARN", "[TRACE] Unexpected exception during init; trace disabled");
    }
    if (g_in_dll_detach.load(std::memory_order_acquire)) {
        return 0;
    }
    ensure_exception_wall_installed();
    QueryPerformanceFrequency(&g_qpc_freq);

    logger_logf("INFO", "DLL_PROCESS_ATTACH deferred init (pid=%lu, tid=%lu, dll_dir='%s', abi=0x%08X)",
                static_cast<unsigned long>(GetCurrentProcessId()),
                static_cast<unsigned long>(GetCurrentThreadId()),
                dll_dir.c_str(),
                NM_ABI_VERSION);

    if (get_env_utf8(L"LECE_DISABLE_AUTO_INIT") == "1" || get_env_utf8(L"NATIVEMODS_DISABLE_AUTO_INIT") == "1") {
        logger_logf("INFO", "LECE_DISABLE_AUTO_INIT/NATIVEMODS_DISABLE_AUTO_INIT=1; skipping automatic build detection");
        return 0;
    }

    // Inspect main executable module (supports DYNAMIC_BASE / ASLR).
    HMODULE main_mod = GetModuleHandleW(nullptr);
    if (!main_mod) {
        logger_logf("ERROR", "GetModuleHandleW(nullptr) returned null");
        return 0;
    }

    std::wstring exe_path_w(MAX_PATH * 2, L'\0');
    DWORD exe_path_len = 0;
    for (;;) {
        exe_path_len = GetModuleFileNameW(main_mod, exe_path_w.data(), static_cast<DWORD>(exe_path_w.size()));
        if (exe_path_len == 0 || exe_path_len < exe_path_w.size() || exe_path_w.size() >= 32768) {
            break;
        }
        exe_path_w.resize(exe_path_w.size() * 2);
    }
    const std::string exe_path_utf8 = (exe_path_len > 0 && exe_path_len < exe_path_w.size())
        ? wide_to_utf8(exe_path_w.c_str())
        : std::string("<unknown>");

    const auto base = reinterpret_cast<uint64_t>(main_mod);
    auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(main_mod);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) {
        logger_logf("ERROR", "Main module at 0x%llX has invalid DOS signature", static_cast<unsigned long long>(base));
        return 0;
    }
    auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<uint64_t>(dos->e_lfanew));
    if (nt->Signature != IMAGE_NT_SIGNATURE) {
        logger_logf("ERROR", "Main module at 0x%llX has invalid NT signature", static_cast<unsigned long long>(base));
        return 0;
    }
    const uint32_t image_size = nt->OptionalHeader.SizeOfImage;
    const uint32_t pe_timestamp = nt->FileHeader.TimeDateStamp;

    logger_logf("INFO", "Main executable: '%s' (image_base=0x%llX, image_size=0x%X, timestamp=0x%08X)",
                exe_path_utf8.c_str(),
                static_cast<unsigned long long>(base),
                image_size,
                pe_timestamp);

    nm_build_id_t detected_build = NM_BUILD_UNKNOWN;
    const char* match_source = "none";
    std::string exe_sha256;

    // Check shared in-memory 3.29 code anchors first (<1 ms, zero disk I/O) and disambiguate
    // patched executables (login-key patch, loose-files patch, or .nmimp import table) by
    // PE TimeDateStamp plus the RIP-relative target RVA encoded in network.app_global_ref (0x0f3b30).
    // Defer the ~80 MB disk SHA-256 read until FileSystem hooks are armed so early .datc64 loads
    // never race ahead of the overlay!
    const nm_build_id_t probe_build = NM_BUILD_3_29_3D_328228;
    const EmbeddedSymbol* pass_a_sym      = find_symbol(probe_build, "frame.state_stack_pass_a");
    const EmbeddedSymbol* pass_a_hook_sym = find_symbol(probe_build, "frame.state_stack_pass_a_hook");
    const EmbeddedSymbol* app_global_sym  = find_symbol(probe_build, "network.app_global_ref");

    auto check_sym = [&](const EmbeddedSymbol* sym) -> bool {
        if (!sym || sym->rva == 0 || !sym->expected_bytes_hex) return false;
        const size_t sig_bytes = std::strlen(sym->expected_bytes_hex) / 2u;
        if (sig_bytes == 0 || sym->rva + sig_bytes > image_size) return false;
        const uint64_t addr = base + sym->rva;
        if (!is_memory_readable(addr, sig_bytes)) return false;
        return verify_memory_bytes(addr, sym->expected_bytes_hex) == NM_OK;
    };

    const bool pass_a_ok      = check_sym(pass_a_sym);
    const bool pass_a_hook_ok = check_sym(pass_a_hook_sym);
    const bool app_global_ok  = check_sym(app_global_sym);

    uint64_t app_global_target_rva = 0;
    if (app_global_ok && app_global_sym) {
        const auto* instr = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(base + app_global_sym->rva));
        (void)decode_rip_relative_target_rva(app_global_sym->rva, instr, 7u, app_global_target_rva);
    }

    if (pass_a_sym && pass_a_hook_sym && app_global_sym) {
        logger_logf("INFO", "3.29 signature check: pass_a(0x%llX)=%s pass_a_hook(0x%llX)=%s app_global_ref(0x%llX)=%s app_global_rva=0x%llX pe_timestamp=0x%08X",
                    static_cast<unsigned long long>(pass_a_sym->rva),
                    pass_a_ok ? "OK" : "MISMATCH",
                    static_cast<unsigned long long>(pass_a_hook_sym->rva),
                    pass_a_hook_ok ? "OK" : "MISMATCH",
                    static_cast<unsigned long long>(app_global_sym->rva),
                    app_global_ok ? "OK" : "MISMATCH",
                    static_cast<unsigned long long>(app_global_target_rva),
                    pe_timestamp);

        if (detected_build == NM_BUILD_UNKNOWN) {
            detected_build = identify_build_by_signature(
                pe_timestamp,
                app_global_target_rva,
                pass_a_ok && pass_a_hook_ok && app_global_ok,
                &match_source);
        }
    }

    if (detected_build == NM_BUILD_UNKNOWN &&
        exe_path_len > 0 && exe_path_len < exe_path_w.size() &&
        sha256_hex_file_wide(exe_path_w.c_str(), exe_sha256)) {
        detected_build = identify_build_by_sha256(exe_sha256);
        if (detected_build != NM_BUILD_UNKNOWN) {
            match_source = "exact-sha256";
        }
    }

    if (detected_build == NM_BUILD_UNKNOWN) {
        logger_logf("INFO", "Host executable is not a recognized 3.29.3c/3.29.3d game client (reason=%s, pe_timestamp=0x%08X, app_global_rva=0x%llX, sha256=%s); leaving process stock (manual nm_initialize_for_build available)",
                    match_source,
                    pe_timestamp,
                    static_cast<unsigned long long>(app_global_target_rva),
                    exe_sha256.empty() ? "<unavailable>" : exe_sha256.c_str());
        return 0;
    }

    logger_logf("INFO", "Recognized client build: %s (id=%d, match=%s)",
                build_version_string(detected_build), static_cast<int>(detected_build), match_source);

    {
        uint32_t sym_count = 0;
        const EmbeddedSymbol* syms = get_symbol_table(detected_build, sym_count);
        uint32_t unverified_count = 0;
        for (uint32_t i = 0; i < sym_count; ++i) {
            if (syms[i].status == NM_SYM_STATUS_UNVERIFIED || syms[i].rva == 0) {
                ++unverified_count;
            }
        }
        if (unverified_count > 0) {
            logger_logf("WARN", "Build %s (id=%d) has %u/%u unverified symbols disabled to prevent crashes; features requiring those symbols will report unavailable (full coverage is on 3.29.3d build 328228).",
                        build_version_string(detected_build),
                        static_cast<int>(detected_build),
                        unverified_count,
                        sym_count);
        }
    }

    uint64_t startup_epoch = 0;
    const HostInitialization next{detected_build, base, image_size,
                                  exe_sha256.empty() ? nullptr : exe_sha256.c_str(), &startup_epoch};
    const nm_status_t init_st = transition_host(&next);
    if (init_st != NM_OK) {
        logger_logf("ERROR", "nm_initialize_for_build failed (%d)", static_cast<int>(init_st));
        return 0;
    }

    // Arm FileSystem hooks FIRST under the startup overlay readiness barrier, scan startup disk
    // directories once each, outside the index lock (Client/Mods/*/{files,client} + .merged-cache
    // + NATIVEMODS_OVERLAY_DIR), release the barrier, then install UI/NET/Phase hooks BEFORE CoreCLR
    // boots so early .datc64/.ot/.ao/.ui reads are always intercepted from millisecond 0!
    {
        auto& s = state();
        auto stage = s.startup.enter(s.init_mutex, startup_epoch);
        if (!stage) return 0;
        struct StartupOverlayGuard {
            explicit StartupOverlayGuard(LiveEngineHooks* h) : hooks(h) {
                if (hooks) {
                    hooks->begin_startup_overlay_registration();
                }
            }
            ~StartupOverlayGuard() {
                if (hooks) {
                    hooks->finish_startup_overlay_registration();
                }
            }
            StartupOverlayGuard(const StartupOverlayGuard&) = delete;
            StartupOverlayGuard& operator=(const StartupOverlayGuard&) = delete;
            LiveEngineHooks* hooks;
        };
        {
            StartupOverlayGuard ready_guard(&s.live_hooks);
            s.live_hooks.install_filesystem_hooks(detected_build, base, s.hooks, s.allocator, s.channels);
            if (s.live_hooks.filesystem_hooks_armed()) {
                s.flags |= NM_HOST_FLAG_FILE_HOOKS_ARMED;
            }
            s.live_hooks.register_startup_disk_overlays(dll_dir, s.channels);
        }
        s.live_hooks.install_live_hooks(detected_build, base, s.hooks, s.allocator, s.channels);
        s.phase1.install_live_hooks(detected_build, base, s.hooks);
        s.phase2.install_live_hooks(detected_build, base, s.hooks, s.allocator);
        s.phase4.install_live_hooks(detected_build, base, s.hooks, s.allocator);
        s.phase5.install_live_hooks(detected_build, base, s.hooks, s.allocator, s.phase4);
        s.phase6.install_live_hooks(detected_build, base, s.hooks, s.allocator);
    }
    {
        auto& s = state();
        auto install = [&](auto arm) {
            auto stage = s.startup.enter(s.init_mutex, startup_epoch);
            if (!stage) return false;
            arm();
            return true;
        };
        if (detected_build == NM_BUILD_3_29_3D_328228 &&
            !install([&] { passive_tree_patch::install(base, s.hooks); })) return 0;
        if (!install([&] { passive_tree_class_patch::install(detected_build, base, s.hooks); })) return 0;
        if (!install([&] { install_atlas_cluster_hooks(detected_build, base, s.hooks); })) return 0;
        if (!install([&] { install_atlas_widgets_patch(detected_build, base, s.hooks); })) return 0;
        auto stage = s.startup.enter(s.init_mutex, startup_epoch);
        if (!stage) return 0;
        overlay::OverlayRuntime::instance().start_live_hooks(&s.hooks);
        if (xinput_throttle_enabled_by_env()) {
            xinput_throttle_install(s.hooks);
        } else {
            logger_logf("INFO", "[XINPUT] turned off by LECE_XINPUT_THROTTLE; XInputGetState left stock");
        }
    }

    // Install register-preserving prologue hook at frame.state_stack_pass_a
    // after confirming both pass_a and pass_a_hook match.
    const EmbeddedSymbol* active_pass_a_sym = find_symbol(detected_build, "frame.state_stack_pass_a");
    bool audio_tick_armed = false;
    if (pass_a_ok && pass_a_hook_ok && active_pass_a_sym && active_pass_a_sym->rva != 0) {
        auto& s = state();
        auto stage = s.startup.enter(s.init_mutex, startup_epoch);
        if (!stage) return 0;
        // Only the DLL's deferred startup installs this entry. Never rebind a
        // retained page: a suspended caller still belongs to its original host.
        if (s.frame_stub_page) return 0;
        void* stub = build_pass_a_frame_stub();
        if (!stub) {
            logger_logf("ERROR", "Failed to allocate executable frame hook stub page");
        } else {
            nm_hook_handle_t handle = NM_HOOK_INVALID;
            const uint64_t pass_a_addr = base + active_pass_a_sym->rva;
            // The stub reads g_frame_trampoline; the engine release-stores the trampoline there before linking.
            nm_symbol_info_t info{};
            nm_status_t hook_st = nm_lookup_symbol("frame.state_stack_pass_a", &info);
            if (hook_st == NM_OK) {
                g_frame_startup_epoch.store(startup_epoch);
                hook_st = s.hooks.install_inline(info.runtime_address, info.expected_bytes_hex, stub,
                    g_frame_trampoline.slot(), &handle, nullptr, HookEngine::ContinuationLifetime::UntilUnload);
            }
            void* trampoline = g_frame_trampoline.load();
            if (hook_st == NM_OK && trampoline != nullptr) {
                s.frame_hook_handle = handle;
                s.frame_stub_page = stub;
                s.flags |= NM_HOST_FLAG_FRAME_HOOK_ARMED;
                audio_tick_armed = true;
                logger_logf("INFO", "Frame hook armed at 0x%llX (RVA 0x%llX; stub=%p tramp=%p handle=%llu)",
                            static_cast<unsigned long long>(pass_a_addr),
                            static_cast<unsigned long long>(active_pass_a_sym->rva),
                            stub,
                            trampoline,
                            static_cast<unsigned long long>(handle));
            } else {
                HookEngine::free_exec_page(stub, 4096);
                logger_logf("ERROR", "Failed to install frame hook at 0x%llX (status=%d)",
                            static_cast<unsigned long long>(pass_a_addr),
                            static_cast<int>(hook_st));
            }
        }
    }

    if (!audio_tick_armed) {
        logger_logf("WARN", "[AUDIO] No frame hook; playing mod sounds won't track slider changes until the next playback request");
    }

    // Compute disk SHA-256 off the startup critical path after all hooks are armed.
    if (exe_sha256.empty() && exe_path_len > 0 && exe_path_len < exe_path_w.size()) {
        if (sha256_hex_file_wide(exe_path_w.c_str(), exe_sha256) && !exe_sha256.empty()) {
            {
                auto& s = state();
                std::lock_guard<std::mutex> lock(s.init_mutex);
                if (s.initialized && s.build_id == detected_build && s.image_base == base && s.exe_sha256[0] == '\0') {
                    std::snprintf(s.exe_sha256, sizeof(s.exe_sha256), "%s", exe_sha256.c_str());
                }
            }
            logger_logf("INFO", "Main executable SHA-256: %s", exe_sha256.c_str());
        } else {
            logger_logf("WARN", "Main executable SHA-256: <unavailable>");
        }
    }

    // Fallback: if StateStack::PassA hasn't fired within 2000ms (e.g. early splash), boot CoreCLR anyway off-thread.
    for (int i = 0; i < 40; ++i) {
        if (g_auto_clr_triggered.load(std::memory_order_acquire)) {
            break;
        }
        Sleep(50);
    }
    // A delayed timer belongs to the startup that scheduled it, even if another
    // host has since opened admission. Cover the trigger as well as the worker handoff.
    ActiveWork work;
    if (work.admitted() && state().startup.epoch == startup_epoch &&
        !g_auto_clr_triggered.load(std::memory_order_acquire)) {
        trigger_auto_coreclr_bootstrap("startup-timer-fallback");
    }

    return 0;
}

} // namespace

BOOL WINAPI DllMain(HINSTANCE hinst, DWORD reason, LPVOID reserved) {
    if (reason == DLL_PROCESS_ATTACH) {
        logger_mark_attach_time();
        DisableThreadLibraryCalls(hinst);
        const DWORD len = GetModuleFileNameW(hinst, g_dll_dir_w, static_cast<DWORD>(std::size(g_dll_dir_w)));
        if (len > 0 && len < std::size(g_dll_dir_w)) {
            for (DWORD i = len; i > 0; --i) {
                if (g_dll_dir_w[i - 1] == L'\\' || g_dll_dir_w[i - 1] == L'/') {
                    g_dll_dir_w[i - 1] = L'\0';
                    break;
                }
            }
        }
        // Never run CoreCLR, SHA-256 I/O, or hook installation under the Windows loader lock!
        HANDLE th = CreateThread(nullptr, 0, DeferredInitThread, nullptr, 0, nullptr);
        if (th) CloseHandle(th);
    } else if (reason == DLL_PROCESS_DETACH && reserved == nullptr) {
        // Under LdrpLoaderLock: never call logger_logf (mutex/heap/IO), WaitForSingleObject,
        // SuspendThread, or delete immortal static T* const singletons (AUD-N001, AUD-N011).
        g_in_dll_detach.store(true, std::memory_order_release);
        uninstall_unhandled_filter(true);
        (void)uninstall_veh_if_safe(true);
        if (auto* rt = overlay::OverlayRuntime::try_instance()) {
            (void)rt->shutdown(true);
        }
        ::nativemods::trace::detach_for_process_exit();
    } else if (reason == DLL_PROCESS_DETACH && reserved != nullptr) {
        g_in_dll_detach.store(true, std::memory_order_release);
        ::nativemods::trace::detach_for_process_exit();
    }
    return TRUE;
}
#endif
