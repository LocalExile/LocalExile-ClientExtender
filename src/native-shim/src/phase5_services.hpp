#pragma once

#include "nativemods_abi.h"

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

namespace nativemods {

class GameAllocator;
class HookEngine;
class Phase4Services;

// Phase 5 (ABI 0.6.0) native services:
//   - Opt-in U32 stack wire sentinel (0xFFFF + LE u32 inside Stack::Deserialise 0x23fb5f0, auto-reset on reset()/disconnect)
//   - Opt-in "1M" / "1.2M" stack count formatter hook (ui.format_stack_count 0x16e2200)
//   - Sideband entity Stack+0x18 uint32_t override helper (stack_set_entity_override)
//   - 6-socket compact icon polish on SocketOverlay (SetCellSide 0x16dee60 + Rebuild 0x16df7a0)
//   - Live world VFX playback (world_play_effect) & extended client object spawning with rotation/scale (world_create_client_object_ex)
class Phase5Services {
public:
    Phase5Services() = default;
    ~Phase5Services();

    Phase5Services(const Phase5Services&) = delete;
    Phase5Services& operator=(const Phase5Services&) = delete;

    void install_live_hooks(
        nm_build_id_t   build_id,
        uint64_t        image_base,
        HookEngine&     hooks,
        GameAllocator&  allocator,
        Phase4Services& phase4);
    bool reset(HookEngine* hooks);
    void add_handle_for_tests(nm_hook_handle_t handle) { installed_handles_.push_back(handle); }
    size_t pending_handle_count_for_tests() const noexcept { return installed_handles_.size(); }

    // ABI 0.6.0 service entry points (slots 139..144)
    nm_status_t stack_set_u32_wire_enabled(int32_t enabled);
    nm_status_t stack_set_format_millions_enabled(int32_t enabled);
    nm_status_t stack_set_entity_override(uint32_t entity_id, uint32_t stack_size) const;
    nm_status_t ui_set_compact_sockets_enabled(int32_t enabled);
    nm_status_t world_play_effect(uint32_t target_entity_id, const char* effect_path_utf8);
    nm_status_t world_create_client_object_ex(
        const char* metadata_utf8,
        float       x,
        float       y,
        float       z,
        float       rotation_rad,
        float       scale,
        uint64_t*   out_handle);

    // ABI 0.11.0: Runtime effect handles, transform, parameter, stop, preload, bone world position
    nm_status_t world_play_effect_ex(
        const char*                  effect_path_utf8,
        const nm_effect_placement_t* placement,
        nm_effect_handle_t*          out_handle);
    nm_status_t world_effect_set_transform(
        nm_effect_handle_t handle,
        float              x,
        float              y,
        float              z,
        float              rotation_rad,
        float              scale);
    nm_status_t world_effect_set_param(
        nm_effect_handle_t handle,
        const char*        name_utf8,
        float              x,
        float              y,
        float              z,
        float              w);
    nm_status_t world_effect_stop(
        nm_effect_handle_t handle,
        uint8_t            let_particles_finish);
    nm_status_t world_preload_effect(const char* effect_path_utf8);
    nm_status_t world_get_bone_world_position(
        uint32_t    entity_id,
        const char* bone_name_utf8,
        float*      out_x,
        float*      out_y,
        float*      out_z) const;

    // Pure helpers exposed for deterministic cross-platform C++20 unit tests
    static uint32_t hash_bone_name_murmur2(const char* bone_name_utf8, size_t len) noexcept;
    static bool     add_world_offset_finite(
        float  base_coord,
        float  offset,
        float* out_coord) noexcept;
    static int32_t  world_coord_to_grid_clamped(float world_coord) noexcept;
    static bool     scale_bounds_finite(
        const float base_bounds[3],
        float       scale,
        float       out_bounds[3]) noexcept;
    static bool     safe_decrement_res_refcount_for_tests(int32_t* refcount) noexcept;
    nm_effect_handle_t register_effect_handle_for_tests(
        uint64_t     entity_ptr,
        uint32_t     entity_id,
        const float* base_bounds = nullptr);
    bool lookup_effect_handle_for_tests(
        nm_effect_handle_t handle,
        uint64_t*          out_entity_ptr = nullptr,
        uint32_t*          out_entity_id = nullptr,
        bool*              out_has_base_bounds = nullptr) const;
    void               store_effect_base_bounds_for_tests(nm_effect_handle_t handle, const float bounds[3]);
    size_t             active_effect_handle_count_for_tests() const;
    bool               has_active_effect_handles() const noexcept;
    bool               track_preloaded_effect_handle_for_tests(uint64_t handle_ptr);
    size_t             preloaded_effect_handle_count_for_tests() const;
    void               clear_effect_handles() noexcept;
    void               invalidate_effect_handles_for_entity(uint64_t entity_ptr);
    void               invalidate_all_effect_handles_no_destroy();

    // State query helpers for deterministic unit tests
    bool is_u32_wire_enabled() const noexcept;
    bool is_format_millions_enabled() const noexcept;
    bool is_compact_sockets_enabled() const noexcept;

    // --- Pure layout/wire/math helpers exposed for deterministic cross-platform C++20 unit tests ---

    struct StackWireStream {
        const uint8_t* data;
        uint64_t       size;
        uint64_t       pos;
    };

    static bool try_deserialise_u32_stack_wire(
        bool             wire_enabled,
        void*            stack_comp,
        size_t           stack_size_offset,
        StackWireStream* stream) noexcept;

    static bool format_stack_count_millions(uint32_t count, std::string& out_utf8);

    static bool apply_stack_override_to_component(
        void*    stack_comp,
        size_t   stack_size_offset,
        uint32_t stack_size) noexcept;

    struct CompactSocketLayout {
        uint32_t cols = 1;
        uint32_t rows = 1;
        float    scale = 1.0f;
        bool     compacted = false;
    };

    static CompactSocketLayout compute_compact_socket_layout(
        uint8_t  item_w,
        uint8_t  item_h,
        uint32_t socket_count) noexcept;

    static float    unpack_xmm_f32(uint64_t raw_bits) noexcept;
    static uint64_t pack_xmm_f32(float value) noexcept;

    static bool apply_socket_overlay_rebuild_pre(
        bool      compact_enabled,
        uint8_t   item_w,
        uint8_t   item_h,
        uint32_t  socket_count,
        float     raw_cell_side,
        uint32_t& overlay_cols,
        float&    overlay_cell_side) noexcept;

    static bool apply_socket_overlay_set_cell_side_pre(
        bool      compact_enabled,
        uint8_t   item_w,
        uint8_t   item_h,
        uint32_t  socket_count,
        float     raw_cell_side,
        uint32_t& overlay_cols,
        uint64_t& xmm1_bits) noexcept;

    static bool apply_client_object_transform(
        void*  positioned_comp,
        size_t grid_x_off,
        size_t grid_y_off,
        size_t rot_off,
        size_t world_x_off,
        size_t world_y_off,
        size_t world_z_off,
        void*  render_comp,
        size_t render_pos_off,
        size_t render_bounds_off,
        float  x,
        float  y,
        float  z,
        float  rotation_rad,
        float  scale) noexcept;

    static std::string normalize_effect_path(const char* raw_path_utf8);
    static bool        looks_like_metadata_path(const std::string& normalized_path) noexcept;
    static bool        is_effect_asset_path(const std::string& normalized_path) noexcept;

private:
    struct EffectHandleSlot {
        uint32_t generation      = 1u;
        uint64_t entity_ptr      = 0u;
        uint32_t entity_id       = 0u;
        float    base_bounds[3]  = {0.0f, 0.0f, 0.0f};
        bool     has_base_bounds = false;
        bool     active          = false;
    };

    nm_effect_handle_t alloc_fx_handle(
        uint64_t     entity_ptr,
        uint32_t     entity_id,
        const float* base_bounds = nullptr);
    bool lookup_fx_handle(
        nm_effect_handle_t handle,
        uint64_t*          out_entity_ptr,
        uint32_t*          out_entity_id,
        float*             out_base_bounds = nullptr,
        bool*              out_has_base_bounds = nullptr) const;
    void store_fx_base_bounds(nm_effect_handle_t handle, const float bounds[3]);
    bool release_fx_handle(nm_effect_handle_t handle, uint64_t* out_entity_ptr, uint32_t* out_entity_id);

    nm_build_id_t                 build_id_ = NM_BUILD_UNKNOWN;
    uint64_t                      image_base_ = 0;
    GameAllocator*                allocator_ = nullptr;
    Phase4Services*               phase4_ = nullptr;
    std::vector<nm_hook_handle_t> installed_handles_;
    mutable std::mutex            live_fx_mutex_;
    std::vector<EffectHandleSlot> live_fx_slots_; // index 0 unused (handle 0 = invalid)
    std::atomic<size_t>           active_fx_handle_count_{0u};
    std::vector<uint64_t>         preloaded_effect_handles_;
};

} // namespace nativemods
