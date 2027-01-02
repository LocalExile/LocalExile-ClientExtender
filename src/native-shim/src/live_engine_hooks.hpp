#pragma once

#include "nativemods_abi.h"

#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace nativemods {

class HookEngine;
class GameAllocator;
class OverlayAndChannels;

// Validates arguments, then calls an OodleLZ_Decompress-compatible decoder at decoder_address
// under the exception wall. Exposed for unit tests (fake decoders); live callers go through
// LiveEngineHooks::files_oodle_decompress, which resolves and verifies files.oodle_decompress.
nm_status_t oodle_decompress_guarded(
    uint64_t       decoder_address,
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len);

// oodle_decompress_guarded behind a process-wide latch: after the decoder faults once
// (NM_ERR_GAME_EXCEPTION), later calls return NM_ERR_NOT_SUPPORTED_ON_PLATFORM.
nm_status_t oodle_decompress_latched(
    uint64_t       decoder_address,
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len);
void oodle_reset_fault_latch_for_tests() noexcept;

struct LiveConnectionOffsets {
    size_t pending_instance_off = 0x340u;
    size_t active_instance_off  = 0x348u;
    size_t sock_off             = 0xC288u;
    size_t state_off            = 0xC3A0u;
    size_t connect_stamp_off    = 0xC400u;
    size_t cipher_off           = 0x1B8u;
    size_t write_open_off       = 0x250u;
};

// Selects an open, Salsa20-encrypted live InstanceClient / SocketStream pair from App.
// When `allow_pending` is true, prefers App+0x340 (pending/connecting InstanceClient) once
// S->C 0x0011 StartEncryption has installed its cipher at SocketStream+0x1B8 so ClientHandshake
// (C->S 0x02CA) can complete before S->C 0x001d promotes App+0x340 -> App+0x348.
bool select_live_connection_ptrs(
    const void*                  app,
    const LiveConnectionOffsets& offsets,
    bool                         allow_pending,
    bool (*readable)(const void*, size_t),
    void**                       out_instance,
    void**                       out_sock,
    uint64_t*                    out_connect_stamp = nullptr) noexcept;

// Computes the stable 64-bit connection token for an InstanceClient / SocketStream pair.
// Identical before and after S->C 0x001d promotes App+0x340 -> App+0x348.
uint64_t compute_live_connection_token(
    const void* instance,
    const void* sock,
    uint64_t    connect_stamp) noexcept;

// Installs and coordinates all live 3.29.3d Win64 engine hooks and 0.2.0 native bridges.
class LiveEngineHooks {
public:
    LiveEngineHooks() = default;
    ~LiveEngineHooks();

    LiveEngineHooks(const LiveEngineHooks&) = delete;
    LiveEngineHooks& operator=(const LiveEngineHooks&) = delete;

    void begin_startup_overlay_registration();
    void finish_startup_overlay_registration();
    static void wait_for_startup_overlays();
    static bool are_startup_overlays_ready() noexcept;

    void register_startup_disk_overlays(
        const std::string&  dll_dir_utf8,
        OverlayAndChannels& overlay);

    void install_filesystem_hooks(
        nm_build_id_t       build_id,
        uint64_t            image_base,
        HookEngine&         hooks,
        GameAllocator&      allocator,
        OverlayAndChannels& overlay);

    void install_live_hooks(
        nm_build_id_t       build_id,
        uint64_t            image_base,
        HookEngine&         hooks,
        GameAllocator&      allocator,
        OverlayAndChannels& overlay);

    bool reset(HookEngine* hooks);
    void add_handle_for_tests(nm_hook_handle_t handle) { installed_handles_.push_back(handle); }
    size_t pending_handle_count_for_tests() const noexcept { return installed_handles_.size(); }

    // True only when every live FileSystem read route serves overlays.
    bool filesystem_hooks_armed() const { return filesystem_hooks_armed_; }

    // Live C->S packet transmit helpers (used when no unit-test tx_override is installed).
    nm_status_t send_live_chat_line(const char* text_utf8);
    nm_status_t send_live_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length);
    nm_status_t send_live_raw_packet(uint16_t opcode, const uint8_t* payload, uint32_t length);

    nm_status_t stream_read(void* stream_handle, void* dst, uint64_t length);

    nm_status_t files_read_stock(
        const char*         virtual_path_utf8,
        OverlayAndChannels& overlay,
        const GameAllocator& allocator,
        uint8_t**           out_data,
        size_t*             out_size);
    nm_status_t files_invalidate(const char* virtual_path_utf8);
    nm_status_t files_hot_reload_all();

    // Thread-local re-entrancy flag set while executing inside frame.state_stack_pass_a (a JobSystem job).
    // files.hot_reload_all (0x1011270) spins on JobSystem::in_flight_jobs == 0, which self-deadlocks inside pass_a.
    static void set_in_pass_a_frame_tick(bool active) noexcept;
    static bool in_pass_a_frame_tick() noexcept;
    // True for extensions (.ffx, .inc, shaders/include/*.hlsl) that files.hot_reload_invalidate_ext (0x1010560)
    // dispatches to files.hot_reload_all (0x1011270).
    static bool path_triggers_hot_reload_all(std::string_view normalized_path) noexcept;
    nm_status_t files_oodle_decompress(
        const uint8_t* compressed,
        size_t         compressed_len,
        uint8_t*       out_raw,
        size_t         raw_len);

    nm_status_t get_active_connection_token(uint64_t* out_token) const;

    // Live native UI helpers (0.1.0 + 0.2.0).
    nm_status_t ui_get_root(void** out_root);
    nm_status_t ui_create_window(const char* virtual_path_utf8, void** out_control);
    nm_status_t ui_create_window_into(void* parent_control, const char* virtual_path_utf8, void** out_control);
    nm_status_t ui_create_window_with_ids(void* parent_control, const char* virtual_path_utf8, const char* root_ids_utf8,
                                          void** out_control);
    nm_status_t ui_find_child(void* parent_control, const char* dot_path_utf8, void** out_child);
    nm_status_t ui_set_visible(void* control, int32_t visible);
    nm_status_t ui_set_text(void* control, const char* text_utf8, int32_t is_button);
    nm_status_t ui_subscribe_click(
        void*                  button_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t ui_get_rect(void* control, float* out_x, float* out_y, float* out_w, float* out_h);
    nm_status_t ui_set_position(void* control, float x, float y);
    nm_status_t ui_set_size(void* control, float w, float h);
    nm_status_t ui_set_enabled(void* control, int32_t enabled);
    nm_status_t ui_get_enabled(void* control, int32_t* out_enabled);
    nm_status_t ui_remove_child(void* parent_control, void* child_control);
    nm_status_t ui_destroy_control(void* control);
    nm_status_t ui_textbox_get_text(void* textbox_control, char* out_utf8, size_t capacity, size_t* out_length);
    nm_status_t ui_textbox_set_text(void* textbox_control, const char* text_utf8);
    nm_status_t ui_textbox_subscribe_changed(
        void*                  textbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t ui_textbox_subscribe_submitted(
        void*                  textbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t ui_checkbox_get_checked(void* checkbox_control, int32_t* out_checked);
    nm_status_t ui_checkbox_set_checked(void* checkbox_control, int32_t checked);
    nm_status_t ui_checkbox_subscribe_changed(
        void*                  checkbox_control,
        nm_ui_event_callback_t cb,
        void*                  user_data,
        uint64_t*              out_token);
    nm_status_t ui_unsubscribe(uint64_t token);

    // Clipboard helpers (Win32 CF_UNICODETEXT on Windows, in-memory mutex store on Linux).
    nm_status_t clipboard_get_text(char* out_utf8, size_t capacity, size_t* out_length);
    nm_status_t clipboard_set_text(const char* text_utf8);

    // Wire-format encoders exposed for deterministic cross-platform C++20 unit tests.
    static std::vector<uint8_t> encode_c2s_chat_packet(const char* text_utf8);
    static std::vector<uint8_t> encode_c2s_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length);
    static std::vector<uint8_t> encode_c2s_raw_packet(uint16_t opcode, const uint8_t* payload, uint32_t length);

    // ABI 0.11.0: Shader & effect-graph compile error capture (Log::WriteMessage 0xdefbc0)
    nm_status_t set_shader_diag_callback(nm_shader_diag_callback_t cb, void* user_data);
    static bool matches_shader_diag_message(const char* message_utf8) noexcept;
    static void dispatch_shader_diag_message(uint32_t category_hash, uint32_t level, const char* message_utf8);
    static bool has_shader_diag_callback_for_tests() noexcept;
    static bool extract_shader_diag_utf16_for_tests(
        const void* msvc_wstring,
        uint16_t*   out_buf,
        size_t      out_cap,
        size_t*     out_len) noexcept;
    static void enter_shader_diag_call_for_tests() noexcept;
    static void leave_shader_diag_call_for_tests() noexcept;
    static bool drain_shader_diag_calls(uint32_t timeout_ms = 500u) noexcept;

    // Custom loading screen resolver (AreaLoadingState::PickImage 0x152abb0)
    nm_status_t set_loading_screen_resolver(nm_loading_screen_resolver_t resolver, void* user_data);
    static bool has_loading_screen_resolver_for_tests() noexcept;
    static int32_t invoke_loading_screen_resolver(
        const nm_loading_screen_context_t* ctx,
        char*                              out_path_utf8,
        size_t                             out_cap) noexcept;
    static bool drain_loading_screen_calls(uint32_t timeout_ms = 500u) noexcept;

    struct LoadingScreenDispatchOps {
        void* (NM_CALL *orig_pick_image)(void* ctx, void* out_handle);
        void* (NM_CALL *from_cstr)(void* out_handle, const uint16_t* wide_path);
        void  (NM_CALL *sync_load)(void* image_resource);
        void  (NM_CALL *release_res)(void* image_resource);
    };
    static void* dispatch_loading_screen_pick_image_for_tests(
        const nm_loading_screen_context_t* ctx,
        void*                              raw_ctx,
        void*                              out_handle,
        const LoadingScreenDispatchOps&    ops);
#if defined(_WIN32)
    static void invoke_log_write_message_detour_for_tests(
        uint32_t    category_hash,
        uint64_t    timestamp,
        uint32_t    thread_id,
        uint32_t    level,
        uint8_t     flag0,
        uint64_t    arg5,
        const void* msvc_wstring);
#endif

private:
    nm_status_t ui_create_window_in_parent(void* parent_control, const char* virtual_path_utf8, const char* root_ids_utf8,
                                           void** out_control);

    nm_build_id_t                 build_id_ = NM_BUILD_UNKNOWN;
    uint64_t                      image_base_ = 0;
    HookEngine*                   hooks_ = nullptr;
    bool                          filesystem_hooks_installed_ = false;
    bool                          filesystem_hooks_armed_ = false;
    bool                          startup_overlay_registration_active_ = false;
    std::vector<nm_hook_handle_t> installed_handles_;
};

} // namespace nativemods
