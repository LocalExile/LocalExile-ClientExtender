#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace nativemods {

class GameAllocator;
class HookEngine;

// Phase 6 (ABI 0.9.0, LECE 1.6.0) native services:
//   Stage 1:
//     - UI Control Completeness (ScrollBar range, ScrollableFrame bounds, TabContainer clear,
//       ComboBox selected text, Control auto-width / text getter / vtable classifier / AddChild,
//       Label color setter, InGameUI close all panels, SplitWindow show, Inventory cosmetics toggle)
//     - Inventory & Stash enumeration (inv_get_info, inv_list_items, stash_list_tabs, stash_select_tab,
//       stash_get_affinities) and enriched item extra (quality, req_level, sockets, influences, flags)
//     - Enriched WorldEntity / WorldLabel / Entity Lifecycle hooks (entity_mgr_insert / entity_mgr_remove)
//     - Expanded Screens panel handles (including EscapeMenu + ChatBox) & Local Chat Append (#14)
//     - Extended Camera state & rotation/offset/shake override hook (world.camera_ctrl_update)
//     - Stock-view area fog while the camera stands further back (world.apply_environment)
//     - Extended Item Filter (list installed, select, parse & evaluate, custom_sounds)
//     - Live Stats change callback hook (stats.notify_listeners)
//     - GEAL stock builtins enumeration (geal.builtin_name_list / geal.builtin_factory_table)
//     - Address Library offset & constant lookup (nm_lookup_offset, nm_lookup_constant)
class Phase6Services {
public:
    Phase6Services() = default;
    ~Phase6Services();

    Phase6Services(const Phase6Services&) = delete;
    Phase6Services& operator=(const Phase6Services&) = delete;

    void configure(nm_build_id_t build_id, uint64_t image_base) noexcept;
    void install_live_hooks(
        nm_build_id_t  build_id,
        uint64_t       image_base,
        HookEngine&    hooks,
        GameAllocator& allocator);
    bool reset(HookEngine* hooks);
    void add_handle_for_tests(nm_hook_handle_t handle) { installed_handles_.push_back(handle); }
    size_t pending_handle_count_for_tests() const noexcept { return installed_handles_.size(); }

    // --- UI Control Completeness (ABI 0.9.0) ---
    nm_status_t ui_scrollable_set_range(void* ctrl, float min_offset, float max_offset) const;
    nm_status_t ui_scrollable_update_bounds(void* ctrl) const;
    nm_status_t ui_tab_container_clear_tabs(void* ctrl) const;
    nm_status_t ui_combobox_get_selected_text(void* ctrl, char* out_utf8, size_t capacity, size_t* out_len) const;
    nm_status_t ui_set_auto_width(void* ctrl, int32_t enabled) const;
    nm_status_t ui_label_set_color(void* label_ctrl, uint32_t rgba) const;
    nm_status_t ui_get_text(void* ctrl, char* out_utf8, size_t capacity, size_t* out_len) const;
    nm_status_t ui_classify_control(void* ctrl, int32_t* out_kind) const;
    nm_status_t ui_add_child(void* parent_ctrl, void* child_ctrl, int32_t index) const;
    nm_status_t ui_ingame_close_all_panels() const;
    nm_status_t ui_split_window_show(uint32_t inv_id, uint32_t item_id, uint32_t max_stack, uint16_t flags, uint16_t extra) const;
    nm_status_t ui_inventory_set_cosmetics(int32_t cosmetics_tab) const;

    // --- Inventory, Stash & Item Extra ---
    // Resolve an inventory-local item ID using snapshot.inventory_id and grid_x/y inside the hover guard.
    static void* resolve_use_source_unguarded(nm_build_id_t bid, uint64_t base, void* instance_client, nm_item_snapshot_t& snapshot);
    static void* find_source_cell(const void* inventory, size_t map_offset, nm_item_snapshot_t& snapshot) noexcept;
    nm_status_t inv_get_info(uint32_t inv_id, nm_inventory_info_t* out_info) const;
    nm_status_t inv_list_items(
        uint32_t            inv_id,
        nm_item_snapshot_t* out_buf,
        uint32_t            capacity,
        uint32_t*           out_count,
        uint32_t*           out_total) const;
    nm_status_t item_get_extra(void* item_entity, nm_item_extra_t* out_extra) const;
    nm_status_t stash_list_tabs(
        uint32_t             stash_mode,
        nm_stash_tab_info_t* out_buf,
        uint32_t             capacity,
        uint32_t*            out_count,
        uint32_t*            out_total) const;
    nm_status_t stash_select_tab(uint32_t stash_mode, uint32_t tab_index) const;
    nm_status_t stash_get_affinities(
        uint32_t              stash_mode,
        nm_affinity_target_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total) const;

    // --- WorldEntity Extra, WorldLabel & Entity Lifecycle ---
    nm_status_t world_get_entity_extra(uint32_t entity_id, nm_world_entity_extra_t* out_extra) const;
    nm_status_t world_get_label_state(nm_world_label_state_t* out_state) const;
    nm_status_t world_set_entity_lifecycle_callback(nm_entity_lifecycle_callback_t cb, void* user_data);

    // --- Extended Screens Panels & Local Chat (#14) ---
    nm_status_t screens_get_panel_handles(nm_screens_panels_ex_t* out_panels) const;
    nm_status_t chat_add_local(const char* sender_utf8, const char* text_utf8, uint32_t argb_color) const;

    // --- Extended Camera & Overrides ---
    nm_status_t camera_get_state_ex(nm_camera_state_ex_t* out_state) const;
    nm_status_t camera_set_overrides(const nm_camera_override_t* overrides);

    // --- Extended Item Filter ---
    nm_status_t filter_list_installed(
        nm_item_filter_entry_t* out_buf,
        uint32_t                capacity,
        uint32_t*               out_count,
        uint32_t*               out_total) const;
    nm_status_t filter_select(const char* name_or_path_utf8, uint32_t filter_kind) const;
    nm_status_t filter_parse_and_evaluate(
        const char*              filter_text_utf8,
        uint32_t                 entity_id,
        nm_item_filter_result_t* out_result,
        char*                    out_custom_sound_utf8,
        size_t                   sound_capacity,
        size_t*                  out_sound_len) const;
    nm_status_t filter_get_world_item_custom_sound(
        uint32_t entity_id,
        char*    out_utf8,
        size_t   capacity,
        size_t*  out_len) const;

    // --- Live Stats Callback, GEAL Builtins & Address Library Lookup ---
    nm_status_t stats_set_changed_callback(nm_stat_changed_callback_t cb, void* user_data);
    nm_status_t geal_get_stock_builtin_count(uint32_t* out_count) const;
    nm_status_t geal_get_stock_builtin_at(uint32_t index, char* out_name_utf8, size_t capacity, size_t* out_len) const;
    nm_status_t lookup_offset(const char* name, uint32_t* out_offset) const;
    nm_status_t lookup_constant(
        const char* name,
        int64_t*    out_int,
        char*       out_str_utf8,
        size_t      capacity,
        size_t*     out_len,
        int32_t*    out_is_string) const;

    // --- Stage 2 Batch 1: Deep Item Inspection ---
    nm_status_t item_get_details(void* item_entity, nm_item_details_t* out_details) const;
    nm_status_t item_list_mods(
        void*          item_entity,
        uint32_t       mod_kind_mask,
        nm_item_mod_t* out_buf,
        uint32_t       capacity,
        uint32_t*      out_count,
        uint32_t*      out_total) const;
    nm_status_t item_get_sockets(void* item_entity, nm_item_sockets_t* out_sockets) const;

    // --- Stage 2 Batch 2: Active Buffs / Debuffs / Flasks ---
    nm_status_t world_list_entity_buffs(
        uint32_t        entity_id,
        nm_buff_info_t* out_buf,
        uint32_t        capacity,
        uint32_t*       out_count,
        uint32_t*       out_total) const;
    nm_status_t world_set_buff_callback(nm_buff_event_callback_t cb, void* user_data);

    // --- Stage 2 Batch 3: Player Identity, Lifecycle & Actor/Skills ---
    nm_status_t world_get_player_identity(uint32_t entity_id, nm_player_identity_t* out_identity) const;
    nm_status_t world_set_player_lifecycle_callback(nm_player_lifecycle_callback_t cb, void* user_data);
    nm_status_t world_get_actor_state(uint32_t entity_id, nm_actor_state_t* out_state) const;
    // Actor component of the local player, or 0 outside an area.
    uintptr_t local_player_actor() const;
    nm_status_t world_list_actor_skills(
        uint32_t          entity_id,
        nm_actor_skill_t* out_buf,
        uint32_t          capacity,
        uint32_t*         out_count,
        uint32_t*         out_total) const;
    nm_status_t world_list_deployed_objects(
        uint32_t              entity_id,
        nm_deployed_object_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total) const;

    // --- Stage 2 Batch 4: Terrain/Minimap, Passive/Atlas Tree, Monster Mods & GroundEffect ---
    nm_status_t world_get_terrain_info(nm_terrain_info_t* out_info) const;
    nm_status_t world_read_terrain_walkability(uint32_t layer, uint8_t* out_buf, uint32_t capacity, uint32_t* out_len) const;
    nm_status_t world_get_terrain_height(float coord_x, float coord_y, int32_t is_grid_coords, float* out_height) const;
    nm_status_t world_list_minimap_icons(
        nm_minimap_icon_t* out_buf,
        uint32_t           capacity,
        uint32_t*          out_count,
        uint32_t*          out_total) const;
    nm_status_t passive_get_tree_state(int32_t is_atlas, nm_passive_tree_state_t* out_state) const;
    nm_status_t passive_list_allocated(
        int32_t   is_atlas,
        int32_t   include_clusters,
        uint16_t* out_node_ids,
        uint32_t  capacity,
        uint32_t* out_count,
        uint32_t* out_total) const;
    nm_status_t passive_set_search_text(int32_t is_atlas, const char* query_utf8) const;
    nm_status_t world_list_monster_mods(
        uint32_t       entity_id,
        uint32_t       mod_kind_mask,
        nm_item_mod_t* out_buf,
        uint32_t       capacity,
        uint32_t*      out_count,
        uint32_t*      out_total) const;
    nm_status_t world_get_ground_effect(uint32_t entity_id, nm_ground_effect_t* out_effect) const;

    // --- Stage 2 Batch 5: Missing InGameUI P2 Panels & Read-Only Stock Packet Observer ---
    nm_status_t screens_get_p2_panels(nm_screens_panels_p2_t* out_panels) const;
    nm_status_t net_register_packet_observer(
        uint32_t                      flags_mask,
        nm_packet_observer_callback_t cb,
        void*                         user_data,
        uint64_t*                     out_token);
    nm_status_t net_unregister_packet_observer(uint64_t token);

    // --- Deterministic dispatch helpers (live hooks & unit tests) ---
    void dispatch_entity_lifecycle(int32_t event_kind, uint32_t entity_id, const nm_world_entity_snapshot_t* snapshot);
    void dispatch_stat_changed(uint32_t entity_id, int32_t stat_id, int32_t new_value);
    void dispatch_buff_event(int32_t event_kind, uint32_t entity_id, uint16_t instance_id, const nm_buff_info_t* buff_or_null);
    void dispatch_player_lifecycle(int32_t event_kind, uint32_t entity_id, uint32_t param0, uint32_t param1);
    void dispatch_packet_observed(int32_t direction, uint16_t opcode, uint32_t ruleset_id, const uint8_t* payload, uint32_t payload_len);

    // --- Live engine hook forwarding bridge (called by live_engine_hooks.cpp outside locks) ---
    static bool has_packet_observers(uint32_t flag_bit) noexcept;
    static void notify_s2c_ruleset_observed(uint32_t ruleset_id, const uint8_t* payload, uint32_t len) noexcept;
    static void notify_s2c_raw_ring_observed(
        const uint8_t* ring_begin,
        size_t         ring_cap,
        size_t         start_off,
        size_t         wire_len,
        uint16_t       hint_opcode) noexcept;

    // --- Pure deterministic cross-platform helpers for unit tests ---
    static nm_ui_control_kind_t classify_vtable_rva(nm_build_id_t build_id, uint64_t vtable_rva) noexcept;
    static std::string          strip_rgb_markup(const std::string& text_utf8);
    static bool                 get_active_camera_override(nm_camera_override_t& out) noexcept;
    // Where a fog layer starts once it is kept no higher than the game's own camera, which stands `extra` below this
    // one. Z grows downwards. `height` counts from the camera when `from_camera` > 0, otherwise it is a world Z.
    // Returns `height` when `extra` is not above 0 or the result would not be finite.
    static float                stock_view_fog_height(
        float height, float from_camera, float camera_z, float extra) noexcept;
    static nm_status_t          parse_stash_tab_info_buffer(
        const uint8_t*       vec_begin,
        const uint8_t*       vec_end,
        uint32_t             stash_mode,
        nm_stash_tab_info_t* out_buf,
        uint32_t             capacity,
        uint32_t*            out_count,
        uint32_t*            out_total) noexcept;
    static nm_status_t          parse_affinity_unordered_list(
        const void*           list_sentinel,
        uint64_t              declared_size,
        nm_affinity_target_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total) noexcept;
    static nm_status_t          enumerate_geal_name_tree(
        const void*               tree_head,
        uint64_t                  declared_size,
        std::vector<std::string>& out_names);
    static nm_status_t          parse_magic_properties_mods(
        const void*    magic_props,
        uint32_t       mod_kind_mask,
        uint8_t        fractured_count,
        nm_item_mod_t* out_buf,
        uint32_t       capacity,
        uint32_t*      out_count,
        uint32_t*      out_total) noexcept;
    static nm_status_t          parse_sockets_component(
        const void*        sockets_comp,
        nm_item_sockets_t* out_sockets) noexcept;
    static bool                 parse_buff_record(
        const void*     buff_ptr,
        float           remaining_override,
        int32_t         charges_override,
        nm_buff_info_t* out_buff) noexcept;
    static void                 decode_player_class_byte(
        uint8_t  class_byte,
        uint8_t& out_class_id,
        uint8_t& out_ascendancy_id) noexcept;
    static nm_status_t          parse_deployed_objects_buffer(
        const uint8_t*        vec_begin,
        const uint8_t*        vec_end,
        nm_deployed_object_t* out_buf,
        uint32_t              capacity,
        uint32_t*             out_count,
        uint32_t*             out_total) noexcept;
    static uint8_t              unpack_terrain_walkability_nibble(
        const uint8_t* data,
        size_t         data_len,
        int32_t        row_stride_bytes,
        int32_t        cell_x,
        int32_t        cell_y) noexcept;
    static bool                 extract_ring_buffer_packet(
        const uint8_t*        ring_begin,
        size_t                ring_cap,
        size_t                start_off,
        size_t                wire_len,
        uint16_t              hint_opcode,
        uint16_t*             out_opcode,
        std::vector<uint8_t>& out_payload);
    static int32_t              find_component_index_in_flat_table(
        const void* table_begin,
        const void* table_end,
        const char* comp_name) noexcept;

private:
    nm_build_id_t                 build_id_ = NM_BUILD_UNKNOWN;
    uint64_t                      image_base_ = 0;
    GameAllocator*                allocator_ = nullptr;
    std::vector<nm_hook_handle_t> installed_handles_;
};

// Keeps one of an environment's fog heights at its stock-view value while in scope. The environment is the area's own
// and stays from frame to frame, so the height goes back even when the call in between unwinds.
class StockViewFogHeight {
public:
    StockViewFogHeight(float* height, const float* from_camera, float camera_z, float extra) noexcept;
    ~StockViewFogHeight();

    StockViewFogHeight(const StockViewFogHeight&) = delete;
    StockViewFogHeight& operator=(const StockViewFogHeight&) = delete;

private:
    float* height_ = nullptr;
    float  own_ = 0.0f;
};

} // namespace nativemods
