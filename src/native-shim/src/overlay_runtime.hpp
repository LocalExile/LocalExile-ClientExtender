#pragma once

#include "nativemods_abi.h"
#include "overlay_protocol.hpp"

#include <atomic>
#include <chrono>
#include <cstdint>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

struct ImGuiContext;
struct ImPlotContext;
struct ImDrawData;
struct ImFont;

namespace nativemods {

class HookEngine;

namespace overlay {

// Stateful UTF-16 surrogate pair decoder for Win32 WM_CHAR messages.
// Decodes high+low surrogate pairs into U+10000..U+10FFFF Unicode scalar values
// and rejects orphaned low surrogates without forwarding raw surrogate code units.
struct Utf16SurrogateDecoder {
    uint16_t pending_high = 0;

    uint32_t feed(uint16_t unit) noexcept {
        if (unit >= 0xD800u && unit <= 0xDBFFu) {
            pending_high = unit;
            return 0u;
        }
        if (unit >= 0xDC00u && unit <= 0xDFFFu) {
            if (pending_high != 0u) {
                const uint32_t hi = static_cast<uint32_t>(pending_high - 0xD800u);
                const uint32_t lo = static_cast<uint32_t>(unit - 0xDC00u);
                pending_high = 0u;
                return 0x10000u + ((hi << 10) | lo);
            }
            return 0u;
        }
        pending_high = 0u;
        return static_cast<uint32_t>(unit);
    }

    void reset() noexcept { pending_high = 0u; }
};

// Cross-platform Win32 VK -> ImGuiKey mapping (includes F13-F24, VK_APPS, browser/OEM102, numpad Enter).
int32_t map_win32_vk_to_imgui_key(uint32_t vk, bool is_extended = false) noexcept;

// Control-plane modifier keys (Shift/Ctrl/Alt, generic or left/right VKs) as a bit per sided key:
// bit 0/1 left/right Shift, 2/3 Ctrl, 4/5 Alt. A generic VK counts as the left key. 0 for other VKs.
uint32_t synthetic_modifier_bit(uint32_t vk) noexcept;
// MK_SHIFT/MK_CONTROL for the held modifier bits, for posted mouse messages.
uint32_t synthetic_modifier_mk(uint32_t held) noexcept;
// Sets the sided keys named by `changed` to their `held` bit in a 256-byte key state (GetKeyboardState layout),
// then each generic key to "left or right down". Other keys are left alone.
void apply_synthetic_modifiers(uint8_t* key_state, uint32_t changed, uint32_t held) noexcept;

// Runs comprehensive C++20 LOV1 1.6.0 protocol, replay, bounds, LIFO unwind, HUD input, and UTF-16 tests.
// Returns 0 on success, non-zero on failure.
int run_overlay_160_selftests();

struct PendingTextureOp {
    uint32_t texture_id = 0;
    uint32_t width = 0;
    uint32_t height = 0;
    bool     destroy = false;
    std::vector<uint8_t> rgba;
};

struct ScreenshotRequest {
    uint64_t request_id = 0;
    bool     include_overlay = true;
};

struct InputEvent {
    enum class Kind : uint8_t {
        MousePos,
        MouseButton,
        MouseWheel,
        Key,
        Char,
        FocusLost,
        FocusGained,
    };
    Kind     kind = Kind::MousePos;
    int32_t  code = 0;
    bool     down = false;
    float    x = 0.0f;
    float    y = 0.0f;
    uint32_t ch = 0;
};

using TextureLookupFn = std::function<uint64_t(uint32_t texture_id)>;

// Shared thread-safe overlay core owning ImGui + ImPlot contexts, double-buffered command stream,
// inbound widget/hotkey event ring, dynamic RGBA texture queue, screenshot request/buffer, and
// Win32 WndProc input subclassing.
class OverlayRuntime {
public:
    static OverlayRuntime& instance();
    static OverlayRuntime* try_instance() noexcept;

    // Public C ABI handlers
    nm_status_t get_state(nm_overlay_state_t* out_state) const;
    nm_status_t set_visible(int32_t visible);
    nm_status_t set_config(const nm_overlay_config_t* cfg);
    nm_status_t submit_frame(const uint8_t* cmd_bytes, uint32_t cmd_len, uint64_t frame_seq);
    nm_status_t poll_events(uint8_t* out_bytes, uint32_t capacity, uint32_t* out_len);
    nm_status_t upload_texture(uint32_t texture_id, uint32_t width, uint32_t height, const uint8_t* rgba_pixels);
    nm_status_t destroy_texture(uint32_t texture_id);
    nm_status_t request_screenshot(int32_t include_overlay, uint64_t* out_request_id);
    nm_status_t read_screenshot(
        uint64_t  request_id,
        uint32_t* out_width,
        uint32_t* out_height,
        uint8_t*  out_rgba,
        uint32_t  capacity,
        uint32_t* out_len);
    nm_status_t set_window_mode(int32_t mode, int32_t width, int32_t height);
    nm_status_t send_input(uint32_t kind, uint32_t code, int32_t x, int32_t y, int32_t delta);

    // Backend lifecycle & rendering (called exclusively on the backend render thread)
    void start_live_hooks(HookEngine* hooks);
    bool shutdown(bool in_loader_lock = false);
    void reset_for_tests();
#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
    void set_hook_thread_for_tests(void* thread_handle, uint32_t shutdown_wait_ms);
    bool has_hook_thread_for_tests() const noexcept { return hook_thread_ != nullptr; }
#endif

    void ensure_imgui_context();
    void destroy_imgui_context();
    void set_backend_info(nm_overlay_backend_t backend, uint64_t hwnd, bool initialized, bool failed);
    void set_texture_count(uint32_t count);
    void notify_texture_failed(uint32_t texture_id, uint8_t reason, bool had_live_texture);
    void notify_textures_invalidated();
    uint32_t tracked_texture_count() const;

    std::vector<PendingTextureOp> take_pending_textures();
    void requeue_pending_textures(std::vector<PendingTextureOp>&& ops);
    bool try_take_screenshot_request(ScreenshotRequest& out_req);
    void complete_screenshot(uint64_t request_id, uint32_t width, uint32_t height, std::vector<uint8_t> rgba, bool ok);

    // Advances ImGui frame, drains input queue, updates scaling/theme, replays submitted binary
    // commands, and returns ImGui::GetDrawData() (or nullptr if disabled / nothing to draw).
    ImDrawData* build_frame(
        uint32_t display_width,
        uint32_t display_height,
        float    delta_seconds,
        const TextureLookupFn& resolve_texture);

    // Headless unit-test helper: applies theme + quarter-step scaling and replays one command stream.
    static float compute_auto_scale(uint32_t display_height) noexcept;
    bool execute_commands_headless(
        uint32_t display_width,
        uint32_t display_height,
        const uint8_t* cmd_bytes,
        uint32_t cmd_len,
        uint32_t* out_executed_ops = nullptr);

    // Event emission helpers
    void push_event(EvtKind kind, uint8_t flags, uint32_t widget_id, const void* payload = nullptr, uint16_t payload_len = 0);

    // Hotkey & input routing state
    bool is_enabled() const noexcept { return enabled_.load(std::memory_order_acquire); }
    bool should_stop_hook_thread() const noexcept { return stop_hook_thread_.load(std::memory_order_acquire); }
    int32_t mouse_cursor() const noexcept { return mouse_cursor_.load(std::memory_order_relaxed); }
    bool is_visible() const noexcept { return visible_.load(std::memory_order_acquire); }
    bool has_interactive_windows() const noexcept { return has_interactive_windows_.load(std::memory_order_acquire); }
    bool is_input_active() const noexcept {
        return enabled_.load(std::memory_order_acquire) &&
               (visible_.load(std::memory_order_acquire) ||
                has_modal_alerts_.load(std::memory_order_acquire) ||
                has_interactive_windows_.load(std::memory_order_acquire));
    }
    bool want_mouse() const noexcept { return want_mouse_.load(std::memory_order_acquire); }
    bool want_keyboard() const noexcept { return want_keyboard_.load(std::memory_order_acquire); }
    bool want_text_input() const noexcept { return want_text_input_.load(std::memory_order_acquire); }
    uint32_t toggle_vk() const noexcept { return toggle_vk_.load(std::memory_order_acquire); }
    uint32_t snapshot_vk() const noexcept { return snapshot_vk_.load(std::memory_order_acquire); }
    bool is_capturing_hotkey() const noexcept { return capturing_hotkey_.load(std::memory_order_acquire); }
    bool is_passthrough_vk(uint16_t vk) const;

    void set_display_extent(uint32_t w, uint32_t h) noexcept {
        display_width_.store(w, std::memory_order_relaxed);
        display_height_.store(h, std::memory_order_relaxed);
    }
    uint32_t display_width() const noexcept { return display_width_.load(std::memory_order_relaxed); }
    uint32_t display_height() const noexcept { return display_height_.load(std::memory_order_relaxed); }
    void push_input_event(const InputEvent& ev);
    size_t input_queue_size_for_tests() const {
        std::lock_guard<std::mutex> lock(input_mutex_);
        return input_queue_.size();
    }
    std::string& acquire_input_text_buffer_for_tests(uint32_t id) { return acquire_input_text_buffer(id); }
    void set_active_input_widget_for_tests(uint32_t id) noexcept { active_input_widget_id_ = id; }
    bool has_input_text_buffer_for_tests(uint32_t id) const {
        return input_text_buffers_.find(id) != input_text_buffers_.end();
    }
    size_t input_text_buffer_count_for_tests() const noexcept { return input_text_buffers_.size(); }

#if defined(_WIN32)
    void attach_window(void* hwnd);
    void detach_window();
    void handle_window_ctl_message(void* hwnd);
    void release_synthetic_mods_on_destroy(void* hwnd);  // window thread, WM_NCDESTROY of the subclassed window
    // Turns virtual focus on/off on the game window thread; returns the import slots redirected (on) or restored (off).
    std::size_t handle_virtual_focus_message(void* hwnd);
    void clear_virtual_focus_wanted() noexcept { virtual_focus_wanted_.store(false, std::memory_order_release); }
#endif

private:
    OverlayRuntime() = default;
    ~OverlayRuntime();

    struct RegisteredFont {
        std::vector<uint8_t> ttf_bytes;
        float                size_pixels = 16.0f;
        uint8_t              glyph_range = 0;
        bool                 merge_mode = false;
        uint16_t             custom_ranges[3] = {0, 0, 0};
        ImFont*              font_ptr = nullptr;
        bool                 committed = false;
    };

    void apply_theme_and_scale(float scale, bool opaque_bg);
    bool materialize_font_in_atlas(RegisteredFont& rf);
    void rebuild_registered_fonts();
    void sync_font_atlas_before_new_frame();
    void process_font_op_commit(uint32_t font_id, float size_px, uint8_t glyph_range, bool merge_mode, uint32_t custom_min, uint32_t custom_max);
    void process_font_op_file(uint32_t font_id, float size_px, uint8_t glyph_range, bool merge_mode, uint32_t custom_min, uint32_t custom_max, const std::string& utf8_path);
    void process_font_op_destroy(uint32_t font_id);
    uint32_t replay_command_buffer(
        const uint8_t* data,
        size_t         len,
        bool           fresh_frame,
        const TextureLookupFn& resolve_texture);

    // Atomics readable lock-free on WndProc / render / game threads
    std::atomic<int32_t>  backend_{NM_OVERLAY_BACKEND_NONE};
    std::atomic<bool>     initialized_{false};
    std::atomic<bool>     failed_{false};
    std::atomic<bool>     enabled_{true};
    std::atomic<bool>     visible_{false};
    std::atomic<bool>     opaque_bg_{true};
    std::atomic<bool>     has_modal_alerts_{false};
    std::atomic<bool>     has_interactive_windows_{false};
    std::atomic<bool>     want_mouse_{false};
    std::atomic<bool>     want_keyboard_{false};
    std::atomic<bool>     want_text_input_{false};
    std::atomic<bool>     capturing_hotkey_{false};
    std::atomic<uint32_t> toggle_vk_{0x2Du};   // VK_INSERT
    std::atomic<uint32_t> snapshot_vk_{0x24u}; // VK_HOME
    std::atomic<float>    scale_override_{0.0f};
    std::atomic<float>    effective_scale_{1.0f};
    std::atomic<float>    fps_{0.0f};
    std::atomic<float>    frame_ms_{0.0f};
    std::atomic<uint32_t> display_width_{0};
    std::atomic<uint32_t> display_height_{0};
    std::atomic<uint32_t> texture_count_{0};
    std::atomic<uint64_t> rendered_frames_{0};
    std::atomic<uint64_t> hwnd_{0};
    std::atomic<uint32_t> dropped_events_{0};
    std::atomic<int32_t>  mouse_cursor_{0};
    std::atomic<bool>     stop_hook_thread_{false};

    mutable std::mutex    cmd_mutex_;
    std::vector<uint8_t>  submitted_cmds_;
    std::vector<uint8_t>  render_cmds_;
    uint64_t              submitted_seq_ = 0;
    uint64_t              last_replayed_seq_ = UINT64_MAX;

    mutable std::mutex    evt_mutex_;
    std::vector<uint8_t>  event_buf_;

    mutable std::mutex    input_mutex_;
    std::vector<InputEvent> input_queue_;

    mutable std::mutex    hotkey_mutex_;
    std::vector<uint16_t> passthrough_vks_;

    mutable std::mutex    tex_mutex_;
    std::vector<PendingTextureOp> pending_textures_;
    std::unordered_set<uint32_t>  tracked_texture_ids_;

    mutable std::mutex    config_mutex_;
    std::string           ini_path_;
    bool                  ini_path_dirty_ = false;

    mutable std::mutex    shot_mutex_;
    struct CompletedScreenshot {
        uint64_t                              id = 0;
        bool                                  ok = false;
        uint32_t                              width = 0;
        uint32_t                              height = 0;
        std::vector<uint8_t>                  rgba;
        std::chrono::steady_clock::time_point completed_at{};
    };
    static constexpr size_t kMaxPendingScreenshots = 8u;
    static constexpr size_t kMaxCompletedScreenshots = 8u;
    static constexpr size_t kMaxCompletedScreenshotBytes = 128u * 1024u * 1024u;
    static constexpr size_t kMaxSingleScreenshotBytes = 256u * 1024u * 1024u;
    void prune_expired_completed_shots_locked();
    uint64_t                        next_shot_id_ = 1;
    uint64_t                        in_flight_shot_id_ = 0;
    size_t                          completed_shot_bytes_ = 0;
    std::deque<ScreenshotRequest>   pending_shots_;
    std::deque<CompletedScreenshot> completed_shots_;

    // Window-mode request marshaled onto game window thread via WM_APP+0x43
    mutable std::mutex    win_ctl_mutex_;
    int32_t               pending_win_mode_ = 0;
    // Last virtual focus request; the window thread applies this, so the message posted after a timed-out send converges to it.
    std::atomic<bool>     virtual_focus_wanted_{false};
    int32_t               pending_win_w_ = 0;
    int32_t               pending_win_h_ = 0;
    bool                  has_saved_win_rect_ = false;
    int64_t               saved_win_style_ = 0;
    int64_t               saved_win_ex_style_ = 0;
    int32_t               saved_win_rect_[4] = {};

    // Modifier keys held through send_input (synthetic_modifier_bit). The mutex keeps the update and its posted
    // key-state message in the same order as the input messages.
    std::mutex            send_input_mutex_;
    // Written under send_input_mutex_; atomic so WM_NCDESTROY can read them without it.
    std::atomic<uint32_t> synthetic_mods_{0};
    std::atomic<uint64_t> synthetic_mods_hwnd_{0};  // window the held modifiers were sent to
#if defined(_WIN32)
    void release_synthetic_mods_locked();             // caller holds send_input_mutex_
#endif

    // Render-thread-only ImGui + ImPlot state
    ImGuiContext*         imgui_ctx_ = nullptr;
    ImPlotContext*        implot_ctx_ = nullptr;
    float                 applied_scale_ = 0.0f;
    bool                  applied_opaque_bg_ = true;
    static constexpr size_t kMaxInputTextBuffers = 512u;
    struct InputTextBufferEntry {
        std::string text;
        uint64_t    last_use = 0;
    };
    std::string& acquire_input_text_buffer(uint32_t id);

    std::string           render_ini_path_;
    std::unordered_map<uint32_t, InputTextBufferEntry> input_text_buffers_;
    uint64_t                                           input_text_use_seq_ = 0;
    std::unordered_map<uint32_t, uint64_t>    canvas_sizes_;
    std::unordered_map<uint32_t, uint64_t>    layout_cache_;
    std::unordered_map<uint32_t, float>       clipper_heights_;
    std::unordered_map<uint32_t, uint64_t>    clipper_ranges_;
    std::unordered_map<uint32_t, std::vector<uint8_t>> staging_font_chunks_;
    std::unordered_map<uint32_t, RegisteredFont>       registered_fonts_;
    std::vector<std::vector<uint8_t>>                  retired_font_bytes_;
    bool                                               font_atlas_dirty_ = false;
    uint32_t                                           active_input_widget_id_ = 0;

    // Reusable render-thread replay scratch buffers (avoid per-frame heap churn).
    std::string              replay_s1_;
    std::string              replay_s2_;
    std::string              replay_s3_;
    std::string              replay_s4_;
    std::vector<uint16_t>    replay_vks_;
    std::vector<uint16_t>    replay_frame_vks_;
    std::vector<std::string> replay_combo_items_;
    std::vector<const char*> replay_combo_ptrs_;
    std::vector<float>       replay_plot_xs_;
    std::vector<float>       replay_plot_ys_;
    std::vector<float>       replay_plot_ys2_;
    std::vector<uint8_t>     replay_dnd_payload_;
    std::vector<uint8_t>     replay_scopes_;

    // Background hook discovery thread handle (Win32)
    void*                 hook_thread_ = nullptr;
    HookEngine*           hooks_ref_ = nullptr;
#if defined(_WIN32)
    uint32_t              hook_shutdown_wait_ms_ = 5000;
#endif
};

} // namespace overlay
} // namespace nativemods
