#include "nativemods_abi.h"
#include "overlay_dx12.hpp"
#include "overlay_vulkan.hpp"
#include "overlay_runtime.hpp"
#include "address_table.hpp"
#include "action_services.hpp"
#include "atlas_cluster_jewels.hpp"
#include "atlas_widgets_patch.hpp"
#include "passive_tree_patch.hpp"
#include "passive_tree_class_patch.hpp"
#include <map>
#include "exception_wall.hpp"
#include "extreme_trace.hpp"
#include "fast_label_layout.hpp"
#include "readable_cache.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "live_audio.hpp"
#include "live_engine_hooks.hpp"
#include "overlay_and_channels.hpp"
#include "phase1_services.hpp"
#include "phase2_services.hpp"
#include "phase4_services.hpp"
#include "phase5_services.hpp"
#include "phase6_services.hpp"
#include "shim_logger.hpp"
#include "virtual_focus.hpp"
#include "xinput_throttle.hpp"
#include "ui_mount_guard.hpp"

#include <atomic>
#include <cassert>
#include <chrono>
#include <cmath>
#include <csetjmp>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <functional>
#include <fstream>
#include <limits>
#include <new>
#include <optional>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#if !defined(_WIN32)
#  include <sys/mman.h>
#  include <unistd.h>
#else
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  include <d3d12.h>
#  include <dxgi1_4.h>
#  include <wrl/client.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

// Fault injection for test_hook_install_alloc_failure_rolls_back: operator new throws on this thread's Nth call.
thread_local long t_fail_alloc_in = -1;

// Not inlined / noipa: GCC 16+ would otherwise inline malloc() from operator new or free() from operator delete
// and flag a false-positive -Wmismatched-new-delete across std::allocator calls.
#if defined(__GNUC__) && !defined(__clang__)
#  define NM_TEST_NOINLINE __attribute__((noinline, noipa))
#else
#  define NM_TEST_NOINLINE
#endif
NM_TEST_NOINLINE void* operator new(std::size_t n) {
    if (t_fail_alloc_in >= 0 && t_fail_alloc_in-- == 0) throw std::bad_alloc();
    if (void* p = std::malloc(n == 0 ? 1 : n)) return p;
    throw std::bad_alloc();
}
NM_TEST_NOINLINE void operator delete(void* p) noexcept { std::free(p); }
NM_TEST_NOINLINE void operator delete(void* p, std::size_t) noexcept { std::free(p); }

namespace {

int g_tests_passed = 0;

#define CHECK(cond)                                                                                   \
    do {                                                                                              \
        if (!(cond)) {                                                                                \
            std::fprintf(stderr, "FAIL at %s:%d: %s\n", __FILE__, __LINE__, #cond);                   \
            return 1;                                                                                 \
        }                                                                                             \
    } while (0)

int test_abi_table_and_build_recognition() {
    const nm_abi_table_t* table = nullptr;
    CHECK(nm_get_abi_table(&table) == NM_OK);
    CHECK(table != nullptr);
    CHECK(table->struct_size == sizeof(nm_abi_table_t));
    CHECK(sizeof(nm_abi_table_t) == 1936u);
    CHECK(sizeof(nm_screens_state_t) == 280u);
    CHECK(sizeof(nm_screens_extra_t) == 16u);
    CHECK(offsetof(nm_screens_extra_t, active_stash_tab_flags) == 4u);
    CHECK(offsetof(nm_screens_extra_t, mercenary_encounter) == 8u);
    CHECK(NM_PANEL_MERCENARY_ENCOUNTER == (1u << 18));
    CHECK(sizeof(nm_input_event_t) == 40u);
    CHECK(sizeof(nm_item_snapshot_t) == 448u);
    CHECK(sizeof(nm_hover_state_t) == 952u);
    CHECK(sizeof(nm_world_entity_query_t) == 160u);
    CHECK(sizeof(nm_world_entity_snapshot_t) == 760u);
    CHECK(sizeof(nm_stat_entry_t) == 8u);
    CHECK(sizeof(nm_area_info_t) == 352u);
    CHECK(offsetof(nm_area_info_t, transition_type) == 0x16u);
    CHECK(offsetof(nm_area_info_t, reserved) == 0x17u);
    CHECK(sizeof(nm_world_item_allocation_t) == 32u);
    CHECK(sizeof(nm_life_pool_t) == 28u);
    CHECK(sizeof(nm_life_pools_t) == 96u);
    CHECK(sizeof(nm_item_filter_state_t) == 784u);
    CHECK(sizeof(nm_item_filter_result_t) == 72u);
    CHECK(sizeof(nm_camera_state_t) == 120u);
    CHECK(sizeof(nm_affinity_target_t) == 4u);
    CHECK(sizeof(nm_affinity_route_result_t) == 32u);
    CHECK(sizeof(nm_native_ruleset_callbacks_t) == 64u);
    CHECK(sizeof(nm_custom_ui_control_callbacks_t) == 32u);
    CHECK(table->abi_version == NM_ABI_VERSION);
    CHECK(NM_ABI_VERSION == 0x00000C00u);
    CHECK(table->get_host_info != nullptr);
    CHECK(table->lookup_symbol != nullptr);
    CHECK(table->install_inline_hook != nullptr);
    CHECK(table->install_vtable_hook != nullptr);
    CHECK(table->install_inline_chain_hook != nullptr);
    CHECK(table->install_inline_chain_hook_sym != nullptr);
    CHECK(table->install_vtable_chain_hook != nullptr);
    CHECK(table->call_guarded != nullptr);
    CHECK(table->call_native_guarded != nullptr);
    CHECK(table->game_alloc != nullptr);
    CHECK(table->send_ruleset_packet != nullptr);
    CHECK(table->files_read_stock != nullptr);
    CHECK(table->files_invalidate != nullptr);
    CHECK(table->send_raw_packet != nullptr);
    CHECK(table->register_opcode_handler_group != nullptr);
    CHECK(table->unregister_opcode_handler_group != nullptr);
    CHECK(table->stream_read != nullptr);
    CHECK(table->ui_create_window_into != nullptr);
    CHECK(table->ui_get_rect != nullptr);
    CHECK(table->ui_set_position != nullptr);
    CHECK(table->ui_set_size != nullptr);
    CHECK(table->ui_set_enabled != nullptr);
    CHECK(table->ui_remove_child != nullptr);
    CHECK(table->ui_destroy_control != nullptr);
    CHECK(table->ui_textbox_get_text != nullptr);
    CHECK(table->ui_textbox_set_text != nullptr);
    CHECK(table->ui_textbox_subscribe_changed != nullptr);
    CHECK(table->ui_textbox_subscribe_submitted != nullptr);
    CHECK(table->ui_checkbox_get_checked != nullptr);
    CHECK(table->ui_checkbox_set_checked != nullptr);
    CHECK(table->ui_checkbox_subscribe_changed != nullptr);
    CHECK(table->ui_unsubscribe != nullptr);
    CHECK(table->clipboard_get_text != nullptr);
    CHECK(table->clipboard_set_text != nullptr);
    CHECK(table->ui_get_enabled != nullptr);
    CHECK(table->ui_get_active_root == &nm_ui_get_active_root);
    CHECK(table->ui_get_child_count == &nm_ui_get_child_count);
    CHECK(table->ui_get_child_at == &nm_ui_get_child_at);
    CHECK(table->ui_get_vtable == &nm_ui_get_vtable);
    CHECK(table->ui_get_control_tag == &nm_ui_get_control_tag);
    CHECK(table->ui_get_control_id == &nm_ui_get_control_id);
    CHECK(table->ui_get_control_parent == &nm_ui_get_control_parent);
    CHECK(table->ui_is_visible == &nm_ui_is_visible);
    CHECK(table->ui_set_width == &nm_ui_set_width);
    CHECK(table->ui_set_height == &nm_ui_set_height);
    CHECK(table->ui_create_checkbox_child == &nm_ui_create_checkbox_child);
    CHECK(table->ui_create_stack_layout == &nm_ui_create_stack_layout);
    CHECK(table->ui_layout_update == &nm_ui_layout_update);
    CHECK(table->ui_set_anchor == &nm_ui_set_anchor);
    CHECK(table->screens_get_state == &nm_screens_get_state);
    CHECK(table->screens_set_callback == &nm_screens_set_callback);
    CHECK(table->input_set_callback == &nm_input_set_callback);
    CHECK(table->input_is_text_focused == &nm_input_is_text_focused);
    CHECK(table->hover_get_state == &nm_hover_get_state);
    CHECK(table->pregame_set_callbacks == &nm_pregame_set_callbacks);
    CHECK(table->world_get_local_player == &nm_world_get_local_player);
    CHECK(table->world_list_entities == &nm_world_list_entities);
    CHECK(table->world_get_entity == &nm_world_get_entity);
    CHECK(table->world_create_client_object == &nm_world_create_client_object);
    CHECK(table->world_remove_client_object == &nm_world_remove_client_object);
    CHECK(table->stats_read_entity == &nm_stats_read_entity);
    CHECK(table->stats_set_local_entity == &nm_stats_set_local_entity);
    CHECK(table->stats_list_entity == &nm_stats_list_entity);
    CHECK(table->lifecycle_get_area_info == &nm_lifecycle_get_area_info);
    CHECK(table->lifecycle_set_area_callback == &nm_lifecycle_set_area_callback);
    CHECK(table->filter_get_state == &nm_filter_get_state);
    CHECK(table->filter_reload == &nm_filter_reload);
    CHECK(table->filter_get_world_item_result == &nm_filter_get_world_item_result);
    CHECK(table->filter_evaluate_entity == &nm_filter_evaluate_entity);
    CHECK(table->filter_set_reload_callback == &nm_filter_set_reload_callback);
    CHECK(table->camera_get_state == &nm_camera_get_state);
    CHECK(table->camera_world_to_screen == &nm_camera_world_to_screen);
    CHECK(table->camera_set_zoom_override == &nm_camera_set_zoom_override);
    CHECK(table->ui_create_control == &nm_ui_create_control);
    CHECK(table->ui_picture_set_texture == &nm_ui_picture_set_texture);
    CHECK(table->ui_scrollable_get_scroll == &nm_ui_scrollable_get_scroll);
    CHECK(table->ui_scrollable_set_scroll == &nm_ui_scrollable_set_scroll);
    CHECK(table->ui_scrollable_get_content == &nm_ui_scrollable_get_content);
    CHECK(table->ui_tab_container_get_count == &nm_ui_tab_container_get_count);
    CHECK(table->ui_tab_container_get_active == &nm_ui_tab_container_get_active);
    CHECK(table->ui_tab_container_select == &nm_ui_tab_container_select);
    CHECK(table->ui_tab_container_add_tab == &nm_ui_tab_container_add_tab);
    CHECK(table->ui_tab_container_subscribe_changed == &nm_ui_tab_container_subscribe_changed);
    CHECK(table->ui_combobox_get_count == &nm_ui_combobox_get_count);
    CHECK(table->ui_combobox_get_selected == &nm_ui_combobox_get_selected);
    CHECK(table->ui_combobox_set_selected == &nm_ui_combobox_set_selected);
    CHECK(table->ui_combobox_add_item == &nm_ui_combobox_add_item);
    CHECK(table->ui_combobox_clear == &nm_ui_combobox_clear);
    CHECK(table->ui_combobox_subscribe_changed == &nm_ui_combobox_subscribe_changed);
    CHECK(table->ui_listbox_get_count == &nm_ui_listbox_get_count);
    CHECK(table->ui_listbox_get_selected == &nm_ui_listbox_get_selected);
    CHECK(table->ui_listbox_set_selected == &nm_ui_listbox_set_selected);
    CHECK(table->ui_listbox_insert_item == &nm_ui_listbox_insert_item);
    CHECK(table->ui_listbox_clear == &nm_ui_listbox_clear);
    CHECK(table->ui_listbox_subscribe_changed == &nm_ui_listbox_subscribe_changed);
    CHECK(table->tooltip_set_item_augment_callback == &nm_tooltip_set_item_augment_callback);
    CHECK(table->tooltip_add_item_section == &nm_tooltip_add_item_section);
    CHECK(table->affinity_set_router_callback == &nm_affinity_set_router_callback);
    CHECK(table->geal_register_builtin == &nm_geal_register_builtin);
    CHECK(table->geal_unregister_builtin == &nm_geal_unregister_builtin);
    CHECK(table->geal_invoke_function == &nm_geal_invoke_function);
    CHECK(table->ruleset_register_native == &nm_ruleset_register_native);
    CHECK(table->ruleset_unregister_native == &nm_ruleset_unregister_native);
    CHECK(table->ui_register_custom_control_kind == &nm_ui_register_custom_control_kind);
    CHECK(table->ui_unregister_custom_control_kind == &nm_ui_unregister_custom_control_kind);
    CHECK(table->stack_set_u32_wire_enabled == &nm_stack_set_u32_wire_enabled);
    CHECK(table->stack_set_format_millions_enabled == &nm_stack_set_format_millions_enabled);
    CHECK(table->stack_set_entity_override == &nm_stack_set_entity_override);
    CHECK(table->ui_set_compact_sockets_enabled == &nm_ui_set_compact_sockets_enabled);
    CHECK(table->world_play_effect == &nm_world_play_effect);
    CHECK(table->world_create_client_object_ex == &nm_world_create_client_object_ex);
    CHECK(table->world_get_player_allocation_key == &nm_world_get_player_allocation_key);
    CHECK(table->world_get_world_item_allocation == &nm_world_get_world_item_allocation);
    CHECK(table->world_get_entity_life_pools == &nm_world_get_entity_life_pools);
    CHECK(table->world_has_player_quest_flag == &nm_world_has_player_quest_flag);
    CHECK(table->world_list_player_quest_flags == &nm_world_list_player_quest_flags);
    CHECK(table->ui_picture_set_texture_ex == &nm_ui_picture_set_texture_ex);
    CHECK(table->ui_scrollable_set_range == &nm_ui_scrollable_set_range);
    CHECK(table->ui_scrollable_update_bounds == &nm_ui_scrollable_update_bounds);
    CHECK(table->ui_tab_container_add_tab_ex == &nm_ui_tab_container_add_tab_ex);
    CHECK(table->ui_tab_container_clear_tabs == &nm_ui_tab_container_clear_tabs);
    CHECK(table->ui_combobox_get_selected_text == &nm_ui_combobox_get_selected_text);
    CHECK(table->ui_set_auto_width == &nm_ui_set_auto_width);
    CHECK(table->ui_label_set_color == &nm_ui_label_set_color);
    CHECK(table->ui_get_text == &nm_ui_get_text);
    CHECK(table->ui_classify_control == &nm_ui_classify_control);
    CHECK(table->ui_add_child == &nm_ui_add_child);
    CHECK(table->ui_ingame_close_all_panels == &nm_ui_ingame_close_all_panels);
    CHECK(table->ui_split_window_show == &nm_ui_split_window_show);
    CHECK(table->ui_inventory_set_cosmetics == &nm_ui_inventory_set_cosmetics);
    CHECK(table->audio_play_ogg_3d == &nm_audio_play_ogg_3d);
    CHECK(table->audio_set_channel_3d == &nm_audio_set_channel_3d);
    CHECK(table->audio_set_listener_3d == &nm_audio_set_listener_3d);
    CHECK(table->inv_get_info == &nm_inv_get_info);
    CHECK(table->inv_list_items == &nm_inv_list_items);
    CHECK(table->item_get_extra == &nm_item_get_extra);
    CHECK(table->stash_list_tabs == &nm_stash_list_tabs);
    CHECK(table->stash_select_tab == &nm_stash_select_tab);
    CHECK(table->stash_get_affinities == &nm_stash_get_affinities);
    CHECK(table->world_get_entity_extra == &nm_world_get_entity_extra);
    CHECK(table->world_get_label_state == &nm_world_get_label_state);
    CHECK(table->world_set_entity_lifecycle_callback == &nm_world_set_entity_lifecycle_callback);
    CHECK(table->screens_get_panel_handles == &nm_screens_get_panel_handles);
    CHECK(table->chat_add_local == &nm_chat_add_local);
    CHECK(table->camera_get_state_ex == &nm_camera_get_state_ex);
    CHECK(table->camera_set_overrides == &nm_camera_set_overrides);
    CHECK(table->filter_list_installed == &nm_filter_list_installed);
    CHECK(table->filter_select == &nm_filter_select);
    CHECK(table->filter_parse_and_evaluate == &nm_filter_parse_and_evaluate);
    CHECK(table->filter_get_world_item_custom_sound == &nm_filter_get_world_item_custom_sound);
    CHECK(table->stats_set_changed_callback == &nm_stats_set_changed_callback);
    CHECK(table->geal_get_stock_builtin_count == &nm_geal_get_stock_builtin_count);
    CHECK(table->geal_get_stock_builtin_at == &nm_geal_get_stock_builtin_at);
    CHECK(table->lookup_offset == &nm_lookup_offset);
    CHECK(table->lookup_constant == &nm_lookup_constant);
    CHECK(table->item_get_details == &nm_item_get_details);
    CHECK(table->item_list_mods == &nm_item_list_mods);
    CHECK(table->item_get_sockets == &nm_item_get_sockets);
    CHECK(table->world_list_entity_buffs == &nm_world_list_entity_buffs);
    CHECK(table->world_set_buff_callback == &nm_world_set_buff_callback);
    CHECK(table->world_get_player_identity == &nm_world_get_player_identity);
    CHECK(table->world_set_player_lifecycle_callback == &nm_world_set_player_lifecycle_callback);
    CHECK(table->world_get_actor_state == &nm_world_get_actor_state);
    CHECK(table->world_list_actor_skills == &nm_world_list_actor_skills);
    CHECK(table->world_list_deployed_objects == &nm_world_list_deployed_objects);
    CHECK(table->world_get_terrain_info == &nm_world_get_terrain_info);
    CHECK(table->world_read_terrain_walkability == &nm_world_read_terrain_walkability);
    CHECK(table->world_get_terrain_height == &nm_world_get_terrain_height);
    CHECK(table->world_list_minimap_icons == &nm_world_list_minimap_icons);
    CHECK(table->passive_get_tree_state == &nm_passive_get_tree_state);
    CHECK(table->passive_list_allocated == &nm_passive_list_allocated);
    CHECK(table->passive_set_search_text == &nm_passive_set_search_text);
    CHECK(table->world_list_monster_mods == &nm_world_list_monster_mods);
    CHECK(table->world_get_ground_effect == &nm_world_get_ground_effect);
    CHECK(table->screens_get_p2_panels == &nm_screens_get_p2_panels);
    CHECK(table->net_register_packet_observer == &nm_net_register_packet_observer);
    CHECK(table->net_unregister_packet_observer == &nm_net_unregister_packet_observer);

    // SHA-256 build recognition matches LocalExile ClientBuilds.cs verbatim
    CHECK(nativemods::identify_build_by_sha256("e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d")
          == NM_BUILD_3_29_3D_328228);
    CHECK(nativemods::identify_build_by_sha256("cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c")
          == NM_BUILD_3_29_3C_327984);
    CHECK(nativemods::identify_build_by_sha256("01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf")
          == NM_BUILD_3_29_3C_328126);
    CHECK(nativemods::identify_build_by_sha256("0000000000000000000000000000000000000000000000000000000000000000")
          == NM_BUILD_UNKNOWN);

    // RIP-relative decoder & patched-executable signature fallback (issue #12: 3.29.3c must not match 3.29.3d)
    const uint8_t app_ref_3c[7] = {0x48, 0x8b, 0x05, 0xa1, 0x34, 0x4e, 0x04}; // 0x0f3b37 + 0x44e34a1 = 0x45d6fd8
    const uint8_t app_ref_3d[7] = {0x48, 0x8b, 0x05, 0xb1, 0x34, 0x4e, 0x04}; // 0x0f3b37 + 0x44e34b1 = 0x45d6fe8
    uint64_t decoded_rva = 0;
    CHECK(nativemods::decode_rip_relative_target_rva(0x00f3b30ull, app_ref_3c, sizeof(app_ref_3c), decoded_rva));
    CHECK(decoded_rva == 0x45d6fd8ull);
    CHECK(nativemods::decode_rip_relative_target_rva(0x00f3b30ull, app_ref_3d, sizeof(app_ref_3d), decoded_rva));
    CHECK(decoded_rva == 0x45d6fe8ull);
    CHECK(!nativemods::decode_rip_relative_target_rva(0x00f3b30ull, app_ref_3c, 6u, decoded_rva));

    const char* match_src = nullptr;
    CHECK(nativemods::identify_build_by_signature(0x6aed1652u, 0x45d6fd8ull, true, &match_src)
          == NM_BUILD_3_29_3C_327984);
    CHECK(std::strcmp(match_src, "signature-match-3.29.3c-327984") == 0);
    CHECK(nativemods::identify_build_by_signature(0x6af1219eu, 0x45d6fd8ull, true, &match_src)
          == NM_BUILD_3_29_3C_328126);
    CHECK(std::strcmp(match_src, "signature-match-3.29.3c-328126") == 0);
    CHECK(nativemods::identify_build_by_signature(0x6af26d5eu, 0x45d6fe8ull, true, &match_src)
          == NM_BUILD_3_29_3D_328228);
    CHECK(std::strcmp(match_src, "signature-match-3.29.3d") == 0);
    // Timestamp / app_global_rva conflict or unknown future build timestamp must refuse rather than guess 3.29.3d
    CHECK(nativemods::identify_build_by_signature(0x6af26d5eu, 0x45d6fd8ull, true, &match_src)
          == NM_BUILD_UNKNOWN);
    CHECK(std::strcmp(match_src, "signature-timestamp-mismatch") == 0);
    CHECK(nativemods::identify_build_by_signature(0x6b000000u, 0x45d6fe8ull, true, &match_src)
          == NM_BUILD_UNKNOWN);
    CHECK(std::strcmp(match_src, "signature-unknown-timestamp") == 0);
    CHECK(nativemods::identify_build_by_signature(0u, 0x45d6fe8ull, true, &match_src)
          == NM_BUILD_UNKNOWN);
    CHECK(nativemods::identify_build_by_signature(0x6af26d5eu, 0x45d6fe8ull, false, &match_src)
          == NM_BUILD_UNKNOWN);
    CHECK(std::strcmp(match_src, "none") == 0);

    // Refuses NM_BUILD_UNKNOWN
    CHECK(nm_initialize_for_build(NM_BUILD_UNKNOWN, 0x140000000ull, 0x4d9a000u, nullptr) == NM_ERR_UNSUPPORTED_BUILD);

    ++g_tests_passed;
    return 0;
}

int test_address_table_3293d_and_3293c() {
    // 3.29.3d with rebased module (DYNAMIC_BASE / ASLR)
    constexpr uint64_t kRebased = 0x7ff610000000ull;
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3D_328228,
              kRebased,
              0x4d9a000u,
              "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d") == NM_OK);

    nm_host_info_t host{};
    CHECK(nm_get_host_info(&host) == NM_OK);
    CHECK(host.build_id == NM_BUILD_3_29_3D_328228);
    CHECK(std::strcmp(host.build_version, "3.29.3d") == 0);
    CHECK(host.image_base == kRebased);
    CHECK(host.symbol_count == 639u);

    nm_symbol_info_t sym{};
    CHECK(nm_lookup_symbol("frame.state_stack_pass_a", &sym) == NM_OK);
    CHECK(sym.rva == 0x1528f40ull);
    CHECK(sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(sym.expected_bytes_hex != nullptr && std::strcmp(sym.expected_bytes_hex, "48895c241048896c24184889742420") == 0);

    CHECK(nm_lookup_symbol("frame.state_stack_pass_a_hook", &sym) == NM_OK);
    CHECK(sym.rva == 0x1528fbfull);
    CHECK(sym.runtime_address == kRebased + 0x1528fbfull);
    CHECK(std::strcmp(sym.expected_bytes_hex, "488b5d284883eb10") == 0);

    CHECK(nm_lookup_symbol("files.hash_to_wstring_view", &sym) == NM_OK);
    CHECK(sym.rva == 0x0e40af0ull);
    CHECK(nm_lookup_symbol("files.hash_and_register_path", &sym) == NM_OK);
    CHECK(sym.rva == 0x0e40a90ull);
    CHECK(nm_lookup_symbol("runtime.wstring_destroy", &sym) == NM_OK);
    CHECK(sym.rva == 0x0134500ull);
    CHECK(nm_lookup_symbol("ui.control_set_position", &sym) == NM_OK);
    CHECK(sym.rva == 0x18b1080ull);
    CHECK(nm_lookup_symbol("ui.control_set_size", &sym) == NM_OK);
    CHECK(sym.rva == 0x1906a30ull);
    CHECK(nm_lookup_symbol("ui.control_get_abs_pos", &sym) == NM_OK);
    CHECK(sym.rva == 0x18b1250ull);
    CHECK(nm_lookup_symbol("ui.control_detach", &sym) == NM_OK);
    CHECK(sym.rva == 0x18b5a00ull);
    CHECK(nm_lookup_symbol("ui.children_remove_at", &sym) == NM_OK);
    CHECK(sym.rva == 0x18b6720ull);
    CHECK(nm_lookup_symbol("ui.event_list_get_ctrl", &sym) == NM_OK);
    CHECK(sym.rva == 0x055ae30ull);
    CHECK(nm_lookup_symbol("files.filesystem_holder_get", &sym) == NM_OK);
    CHECK(sym.rva == 0x0e571d0ull);
    CHECK(nm_lookup_symbol("files.hot_reload_singleton", &sym) == NM_OK);
    CHECK(sym.rva == 0x10062a0ull);
    CHECK(nm_lookup_symbol("network.stream_reader", &sym) == NM_OK);
    CHECK(sym.rva == 0x0df9ed0ull);

    CHECK(nm_lookup_symbol("rulesets.creator_table", &sym) == NM_OK);
    CHECK(sym.rva == 0x475dc70ull);
    CHECK(sym.runtime_address == kRebased + 0x475dc70ull);

    CHECK(nm_lookup_symbol("network.hnc_mask", &sym) == NM_OK);
    CHECK(sym.rva == 0x2feaeb0ull);

    // Phase 1 verified symbols on 3.29.3d (deduplicated + ASLR-safe vtables)
    CHECK(nm_lookup_symbol("frame.state_stack_global", &sym) == NM_OK);
    CHECK(sym.rva == 0x45d6fc0ull && sym.kind == NM_SYM_DATA && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("frame.state_stack_get", &sym) == NM_OK);
    CHECK(sym.rva == 0x00f2890ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("frame.state_stack_on_wndmsg", &sym) == NM_OK);
    CHECK(sym.rva == 0x1529910ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("frame.vtable_create_char_state", &sym) == NM_OK);
    CHECK(sym.rva == 0x31f28e0ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("network.login_write_create_char_0x12", &sym) == NM_OK);
    CHECK(sym.rva == 0x2146de0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("frame.create_char_result_handler", &sym) == NM_OK);
    CHECK(sym.rva == 0x0cf7fb0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.league_overlay_fill", &sym) == NM_OK);
    CHECK(sym.rva == 0x0cccff0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.vtable_league_card", &sym) == NM_OK);
    CHECK(sym.rva == 0x31eccb0ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("ui.vtable_pc_hud", &sym) == NM_OK);
    CHECK(sym.rva == 0x31fbf20ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("ui.vtable_control", &sym) == NM_OK);
    CHECK(sym.rva == 0x34a8f28ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("ui.ingame_ui_init", &sym) == NM_OK);
    CHECK(sym.rva == 0x0dad910ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.cursor_get_held_item", &sym) == NM_OK);
    CHECK(sym.rva == 0x16fcbc0ull && sym.kind == NM_SYM_CODE);

    // Phase 2 verified symbols on 3.29.3d (World, Stats, Lifecycle, ItemFilter, Camera)
    CHECK(nm_lookup_symbol("world.get_instance_client", &sym) == NM_OK);
    CHECK(sym.rva == 0x00f3740ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("world.entity_mgr_find_by_id", &sym) == NM_OK);
    CHECK(sym.rva == 0x1ec5880ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("world.client_world_init_area", &sym) == NM_OK);
    CHECK(sym.rva == 0x1653ee0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("components.get_positioned", &sym) == NM_OK);
    CHECK(sym.rva == 0x020f350ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("components.get_world_item", &sym) == NM_OK);
    CHECK(sym.rva == 0x0141a20ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("components.get_stats", &sym) == NM_OK);
    CHECK(sym.rva == 0x013e140ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("stats.notify_listeners", &sym) == NM_OK);
    CHECK(sym.rva == 0x24d67d0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("frame.area_loading_leave", &sym) == NM_OK);
    CHECK(sym.rva == 0x152b710ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.options_singleton_get", &sym) == NM_OK);
    CHECK(sym.rva == 0x190abe0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.options_singleton_global", &sym) == NM_OK);
    CHECK(sym.rva == 0x475e9f0ull && sym.kind == NM_SYM_DATA && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("items.filter_match", &sym) == NM_OK);
    CHECK(sym.rva == 0x0e15970ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.filter_notify_loaded", &sym) == NM_OK);
    CHECK(sym.rva == 0x1935130ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.filter_style_dtor_custom_sounds", &sym) == NM_OK);
    CHECK(sym.rva == 0x0134470ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.world_item_is_visible", &sym) == NM_OK);
    CHECK(sym.rva == 0x15e5ed0ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.vtable_world_label_mgr", &sym) == NM_OK);
    CHECK(sym.rva == 0x31e7f30ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("world.camera_world_to_screen", &sym) == NM_OK);
    CHECK(sym.rva == 0x0fd3b40ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("world.vtable_camera_follow", &sym) == NM_OK);
    CHECK(sym.rva == 0x3221068ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);

    // Phase 4 verified symbols on 3.29.3d (Rich UI, Tooltips, Stash Affinity, GEAL, Rulesets, Custom UI)
    CHECK(nm_lookup_symbol("ui.tab_container_add_tab", &sym) == NM_OK);
    CHECK(sym.rva == 0x18de750ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.control_listbox_insert_item", &sym) == NM_OK);
    CHECK(sym.rva == 0x1904470ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.item_popup_build_sections", &sym) == NM_OK);
    CHECK(sym.rva == 0x16c5740ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.stash_get_affinity_targets", &sym) == NM_OK);
    CHECK(sym.rva == 0x0a83460ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("items.compute_affinity_bitset", &sym) == NM_OK);
    CHECK(sym.rva == 0x1589b20ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("network.vtable_packet_move_affinity_0xe1", &sym) == NM_OK);
    CHECK(sym.rva == 0x35caa80ull && sym.kind == NM_SYM_VTABLE && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("geal.arg_name_hash_table", &sym) == NM_OK);
    CHECK(sym.rva == 0x2fca088ull && sym.kind == NM_SYM_DATA && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("rulesets.default_slot6_sentinel", &sym) == NM_OK);
    CHECK(sym.rva == 0x135d510ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.control_factory_map_global", &sym) == NM_OK);
    CHECK(sym.rva == 0x475e990ull && sym.kind == NM_SYM_DATA && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("ui.parser_parse_property", &sym) == NM_OK);
    CHECK(sym.rva == 0x1872270ull && sym.kind == NM_SYM_CODE);
    CHECK(nm_lookup_symbol("ui.control_release_or_destroy", &sym) == NM_OK);
    CHECK(sym.rva == 0x18b6810ull && sym.kind == NM_SYM_CODE);

    // Every vtable symbol in 3.29.3d MUST have expected_bytes_hex == nullptr (ASLR safety).
    for (uint32_t i = 0; i < host.symbol_count; ++i) {
        nm_symbol_info_t s{};
        CHECK(nm_get_symbol_at(i, &s) == NM_OK);
        if (s.kind == NM_SYM_VTABLE) {
            CHECK(s.expected_bytes_hex == nullptr);
        }
    }

    CHECK(nm_lookup_symbol("nonexistent.symbol", &sym) == NM_ERR_SYMBOL_NOT_FOUND);

    const nativemods::EmbeddedOffset* off_flags_3d =
        nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.control.flags");
    CHECK(off_flags_3d != nullptr);
    CHECK(off_flags_3d->offset == 0x1e8u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "frame.state_stack.active_begin")->offset == 0x08u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.league_overlay.cards_flow")->offset == 0x3c0u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.ingame_ui.inventory_panel")->offset == 0x628u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.item_view.entity")->offset == 0x420u);
    // Phase 2 offsets & stale world.object_map fix (0x8d8 -> 0xa18)
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "world.object_map")->offset == 0xa18u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "world.client_world.entity_manager")->offset == 0xa18u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "world.client_world.local_player")->offset == 0x970u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "stats.comp.entries_begin")->offset == 0xf0u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "frame.ingame_state.camera_ctrl")->offset == 0x270u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "world.camera.view_proj")->offset == 0x100u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.world_item.filter_style")->offset == 0x70u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "nonexistent.offset") == nullptr);

    // 3.29.3c build 328126 (hotfix): all 455 symbols verified with hotfix-specific data/vtable RVAs
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3C_328126,
              kRebased,
              0x4d9a000u,
              "01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf") == NM_OK);

    CHECK(nm_get_host_info(&host) == NM_OK);
    CHECK(std::strcmp(host.build_version, "3.29.3c") == 0);
    CHECK(host.symbol_count == 639u);
    CHECK(nm_lookup_symbol("ui.item_popup_build_sections", &sym) == NM_OK);
    CHECK(sym.rva == 0x16c5740ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(nm_lookup_symbol("ui.control_factory_map_global", &sym) == NM_OK);
    CHECK(sym.rva == 0x475e9a0ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(nm_lookup_symbol("items.filter_notify_loaded", &sym) == NM_OK);
    CHECK(sym.rva == 0x1935130ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(nm_lookup_symbol("ui.vtable_world_label_mgr", &sym) == NM_OK);
    CHECK(sym.rva == 0x31e7f50ull && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("network.login_write_create_char_0x12", &sym) == NM_OK);
    CHECK(sym.rva == 0x2146de0ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(nm_lookup_symbol("ui.vtable_pc_hud", &sym) == NM_OK);
    CHECK(sym.rva == 0x31fbf20ull && sym.expected_bytes_hex == nullptr);
    CHECK(nm_lookup_symbol("items.vtable_stack", &sym) == NM_OK);
    CHECK(sym.rva == 0x363f6b8ull && sym.expected_bytes_hex == nullptr);

    CHECK(nm_lookup_symbol("frame.state_stack_pass_a", &sym) == NM_OK);
    CHECK(sym.rva == 0x1528f40ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(sym.expected_bytes_hex != nullptr && std::strcmp(sym.expected_bytes_hex, "48895c241048896c24184889742420") == 0);

    CHECK(nm_lookup_symbol("frame.state_stack_pass_a_hook", &sym) == NM_OK);
    CHECK(sym.rva == 0x1528fbfull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);

    CHECK(nm_lookup_symbol("files.hash_to_wstring_view", &sym) == NM_OK);
    CHECK(sym.rva == 0x0e40af0ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);

    CHECK(nm_lookup_symbol("runtime.wstring_destroy", &sym) == NM_OK);
    CHECK(sym.rva == 0x134500ull && sym.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(sym.expected_bytes_hex != nullptr && std::strcmp(sym.expected_bytes_hex, "40534883ec20488b5118488bd94883fa") == 0);

    CHECK(nm_lookup_symbol("network.hnc_mask", &sym) == NM_OK);
    CHECK(sym.rva == 0x2feaed0ull);

    CHECK(nm_lookup_symbol("rulesets.creator_table", &sym) == NM_OK);
    CHECK(sym.rva == 0x475dc80ull && sym.runtime_address == kRebased + 0x475dc80ull);
    CHECK(sym.status == NM_SYM_STATUS_STATIC_VERIFIED);

    const nativemods::EmbeddedOffset* off_flags_3c =
        nativemods::find_offset(NM_BUILD_3_29_3C_328126, "ui.control.flags");
    CHECK(off_flags_3c != nullptr);
    CHECK(off_flags_3c->offset == 0x1e8u);
    CHECK(nm_shutdown() == NM_OK);

    for (int cycle = 0; cycle < 2; ++cycle) {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        CHECK(nm_get_host_info(&host) == NM_OK);
        CHECK((host.flags & NM_HOST_FLAG_FILE_HOOKS_ARMED) == 0);
        CHECK(nm_shutdown() == NM_OK);
    }

    // 3.29.3c build 327984 (release): distinct table for the 24 RVAs that differ from build 328126
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3C_327984,
              kRebased,
              0x4d9a000u,
              "cc8aa38345be2a837575215d2ce142ebecf7b007345843265b335ebb8ac5964c") == NM_OK);
    CHECK(nm_get_host_info(&host) == NM_OK);
    CHECK(std::strcmp(host.build_version, "3.29.3c") == 0);
    CHECK(host.symbol_count == 639u);
    CHECK(nm_lookup_symbol("rulesets.creator_table", &sym) == NM_OK && sym.rva == 0x475dc70ull);
    CHECK(nm_lookup_symbol("ui.control_factory_map_global", &sym) == NM_OK && sym.rva == 0x475e990ull);
    CHECK(nm_lookup_symbol("items.vtable_stack", &sym) == NM_OK && sym.rva == 0x363f6e8ull);
    CHECK(nm_lookup_symbol("ui.vtable_input_binding_row", &sym) == NM_OK && sym.rva == 0x317d300ull);
    CHECK(nm_lookup_symbol("world.vtable_camera_follow", &sym) == NM_OK && sym.rva == 0x32210e8ull);
    for (nm_build_id_t bid : {NM_BUILD_3_29_3C_327984, NM_BUILD_3_29_3C_328126}) {
        uint32_t cnt = 0;
        const auto* tbl = nativemods::get_symbol_table(bid, cnt);
        CHECK(tbl != nullptr && cnt == 639u);
        uint32_t unverified_code = 0;
        for (uint32_t i = 0; i < cnt; ++i) {
            CHECK((tbl[i].status == NM_SYM_STATUS_UNVERIFIED) == (tbl[i].rva == 0ull));
            if (tbl[i].kind == NM_SYM_CODE && !tbl[i].rva) ++unverified_code;
            if (tbl[i].kind == NM_SYM_VTABLE || tbl[i].kind == NM_SYM_DATA) {
                CHECK(tbl[i].expected_bytes_hex == nullptr);
            }
        }
        CHECK(unverified_code == 82u);  // 20 skill, 11 league, 34 Atlas, 10 live FX/diag, 4 label layout, 3 loading screen
    }
    CHECK(nm_shutdown() == NM_OK);

    // Synthetic mode: ui_get_enabled returns INVALID_ARG / NOT_SUPPORTED_ON_PLATFORM cleanly
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    {
        uint8_t dummy_ctrl[64] = {};
        int32_t enabled = 123;
        CHECK(nm_ui_get_enabled(nullptr, &enabled) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_get_enabled(dummy_ctrl, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_get_enabled(dummy_ctrl, &enabled) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(enabled == 0);
    }
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_byte_verification_wildcards() {
    const uint8_t sample[] = {
        0x48, 0x8b, 0x05, 0xb1, 0x34, 0x4e, 0x04, 0x48, 0x89, 0x07, 0x48, 0x8b, 0x05
    };
    const uint64_t addr = reinterpret_cast<uint64_t>(sample);

    CHECK(nm_verify_bytes(addr, "488b05????????488907488b05") == NM_OK);
    CHECK(nm_verify_bytes(addr, "488b05b1344e04488907488b05") == NM_OK);
    CHECK(nm_verify_bytes(addr, "488b05????????488907488b06") == NM_ERR_BYTE_MISMATCH);
    CHECK(nm_verify_bytes(addr, "488b0") == NM_ERR_INVALID_ARG); // odd length

    ++g_tests_passed;
    return 0;
}

// Globals for inline & vtable detour tests
using TestAddFn = int(*)(int);
#if !defined(_WIN32) && (defined(__x86_64__) || defined(_M_X64))
TestAddFn g_inline_trampoline = nullptr;
TestAddFn g_inline_trampoline2 = nullptr;
int g_detour_hits = 0;
int g_detour_hits2 = 0;

int inline_detour_fn(int x) {
    ++g_detour_hits;
    return g_inline_trampoline(x) + 100;
}

int inline_detour_fn2(int x) {
    ++g_detour_hits2;
    return g_inline_trampoline2(x) + 1000;
}
#endif

int vtable_orig_fn(int x) { return x * 2; }
TestAddFn g_vtable_orig = nullptr;
TestAddFn g_vtable_orig2 = nullptr;
int vtable_detour_fn(int x) { return g_vtable_orig(x) + 7; }
int vtable_detour_fn2(int x) { return g_vtable_orig2(x) + 50; }

int test_inline_and_vtable_hooks() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

#if !defined(_WIN32) && (defined(__x86_64__) || defined(_M_X64))
    // Synthesize a clean position-independent x86-64 function in RWX memory:
    //   14x NOP (0x90)             -- cleanly stolen by 14-byte abs jmp patch
    //   8D 47 05                   -- lea eax, [rdi + 5]  (SysV x64 arg0=edi)
    //   C3                         -- ret
    void* code_page = mmap(nullptr, 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(code_page != MAP_FAILED);
    auto* code = static_cast<uint8_t*>(code_page);
    std::memset(code, 0x90, 16);
    code[16] = 0x8D;
    code[17] = 0x47;
    code[18] = 0x05;
    code[19] = 0xC3;

    auto target_fn = reinterpret_cast<TestAddFn>(code_page);
    CHECK(target_fn(10) == 15);

    // Wrong expected bytes MUST fail without touching target memory
    void* tramp_raw = nullptr;
    nm_hook_handle_t handle = NM_HOOK_INVALID;
    CHECK(nm_install_inline_hook_at(
              reinterpret_cast<uint64_t>(code_page),
              "deadbeef",
              reinterpret_cast<void*>(&inline_detour_fn),
              &tramp_raw,
              &handle) == NM_ERR_BYTE_MISMATCH);
    CHECK(target_fn(10) == 15);

    // Matching expected bytes installs detour + trampoline cleanly
    g_detour_hits = 0;
    CHECK(nm_install_inline_hook_at(
              reinterpret_cast<uint64_t>(code_page),
              "9090909090909090",
              reinterpret_cast<void*>(&inline_detour_fn),
              &tramp_raw,
              &handle) == NM_OK);
    CHECK(handle != NM_HOOK_INVALID);
    CHECK(tramp_raw != nullptr);
    g_inline_trampoline = reinterpret_cast<TestAddFn>(tramp_raw);

    // Multi-mod raw detour chaining at same address MUST compose cleanly and unhook independently!
    void* tramp_raw2 = nullptr;
    nm_hook_handle_t handle2 = NM_HOOK_INVALID;
    g_detour_hits2 = 0;
    CHECK(nm_install_inline_hook_at(
              reinterpret_cast<uint64_t>(code_page),
              "9090909090909090",
              reinterpret_cast<void*>(&inline_detour_fn2),
              &tramp_raw2,
              &handle2) == NM_OK);
    CHECK(handle2 != NM_HOOK_INVALID && handle2 != handle && tramp_raw2 != nullptr);
    g_inline_trampoline2 = reinterpret_cast<TestAddFn>(tramp_raw2);

    // Call target: runs detour2 -> detour1 -> trampoline -> original -> +1100
    CHECK(target_fn(10) == 1115);
    CHECK(g_detour_hits == 1);
    CHECK(g_detour_hits2 == 1);

    // Remove first detour independently: detour2 still runs!
    CHECK(nm_remove_hook(handle) == NM_OK);
    CHECK(nm_remove_hook(handle) == NM_ERR_HOOK_NOT_FOUND);
    CHECK(target_fn(10) == 1015);
    CHECK(g_detour_hits == 1);
    CHECK(g_detour_hits2 == 2);

    // Remove second detour: restores original 14 bytes and original behavior
    CHECK(nm_remove_hook(handle2) == NM_OK);
    CHECK(target_fn(10) == 15);
    CHECK(code[0] == 0x90 && code[13] == 0x90);

    munmap(code_page, 4096);
#endif

    // Vtable hook + multi-mod vtable raw chaining test
    void* vtable[4] = {
        nullptr,
        reinterpret_cast<void*>(&vtable_orig_fn),
        nullptr,
        nullptr,
    };
    void* orig_slot = nullptr;
    nm_hook_handle_t vt_handle = NM_HOOK_INVALID;
    CHECK(nm_install_vtable_hook(vtable, 1, reinterpret_cast<void*>(&vtable_detour_fn), &orig_slot, &vt_handle) == NM_OK);
    g_vtable_orig = reinterpret_cast<TestAddFn>(orig_slot);
    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 27);

    void* orig_slot2 = nullptr;
    nm_hook_handle_t vt_handle2 = NM_HOOK_INVALID;
    CHECK(nm_install_vtable_hook(vtable, 1, reinterpret_cast<void*>(&vtable_detour_fn2), &orig_slot2, &vt_handle2) == NM_OK);
    g_vtable_orig2 = reinterpret_cast<TestAddFn>(orig_slot2);
    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 77);

    // Remove first vtable hook independently: second keeps running
    CHECK(nm_remove_hook(vt_handle) == NM_OK);
    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 70);

    CHECK(nm_remove_hook(vt_handle2) == NM_OK);
    CHECK(vtable[1] == reinterpret_cast<void*>(&vtable_orig_fn));
    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 20);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_exception_wall() {
    int64_t result = 0;
    nm_exception_info_t ex{};

    // Happy path
    auto ok_fn = [](void* ctx) -> int64_t {
        return *static_cast<int64_t*>(ctx) * 3;
    };
    int64_t arg = 14;
    CHECK(nm_call_guarded(ok_fn, &arg, &result, &ex) == NM_OK);
    CHECK(result == 42);
    CHECK(ex.exception_code == 0);

    // Simulated MSVC 0xE06D7363 exception wall isolation
    auto throw_msvc = [](void*) -> int64_t {
        throw nativemods::SimulatedMsvcException("Metadata/UI/Bad.ui(12,4): duplicate id 'root'");
    };
    CHECK(nm_call_guarded(throw_msvc, nullptr, &result, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == NM_MSVC_CXX_EXCEPTION_CODE);
    CHECK(std::strstr(ex.message, "duplicate id") != nullptr);

    // Standard C++ exception isolation
    auto throw_std = [](void*) -> int64_t {
        throw std::runtime_error("boom");
    };
    CHECK(nm_call_guarded(throw_std, nullptr, &result, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == NM_MSVC_CXX_EXCEPTION_CODE);
    CHECK(std::strstr(ex.message, "boom") != nullptr);

    ++g_tests_passed;
    return 0;
}

int test_game_allocator_header_abi() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    void* ptr = nullptr;
    constexpr size_t kPayloadSize = 128;
    CHECK(nm_game_alloc(kPayloadSize, 16, NM_DEFAULT_ALLOC_TAG, &ptr) == NM_OK);
    CHECK(ptr != nullptr);
    CHECK((reinterpret_cast<uintptr_t>(ptr) % 16) == 0);

    // Verify exact 16-byte header matching 08-deep-analysis.md §6 and spikes/agent.js#L159
    const auto* hdr = reinterpret_cast<const nm_game_alloc_header_t*>(static_cast<const uint8_t*>(ptr) - 16);
    CHECK(hdr->size == kPayloadSize);
    CHECK(hdr->reserved0 == 0);
    CHECK(hdr->log2_align == 4); // log2(16)
    CHECK(hdr->tag == 0x0500);
    CHECK(hdr->reserved1 == 0);

    // Exact 32-bit word at payload - 4 must be 0x00050004 (matching spikes/agent.js)
    uint32_t meta_word = 0;
    std::memcpy(&meta_word, static_cast<const uint8_t*>(ptr) - 4, sizeof(meta_word));
    CHECK(meta_word == 0x00050004u);

    std::memset(ptr, 0xAB, kPayloadSize);
    CHECK(nm_game_free(ptr, 16) == NM_OK);

    // Invalid alignments must fail cleanly
    CHECK(nm_game_alloc(64, 8, 0, &ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_game_alloc(64, 24, 0, &ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_game_alloc(64, 8192, 0, &ptr) == NM_ERR_INVALID_ARG);
    // size + alignment would wrap to a tiny block.
    CHECK(nm_game_alloc(SIZE_MAX - 8, 16, 0, &ptr) == NM_ERR_INVALID_ARG);

    // Freeing with another alignment than the block's is refused instead of freeing a wrong pointer.
    CHECK(nm_game_alloc(64, 64, 0, &ptr) == NM_OK);
    CHECK(nm_game_free(ptr, 16) == NM_ERR_INVALID_ARG);
    CHECK(nm_game_free(ptr, 64) == NM_OK);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_frame_queue_concurrency_and_isolation() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    std::atomic<int> work_count{0};
    auto inc_work = [](void* ud) {
        static_cast<std::atomic<int>*>(ud)->fetch_add(1, std::memory_order_relaxed);
    };
    auto throwing_work = [](void*) {
        throw std::runtime_error("faulty mod callback");
    };

    // Enqueue concurrently from 4 worker threads
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&]() {
            for (int i = 0; i < 50; ++i) {
                (void)nm_enqueue_main_thread(inc_work, &work_count);
            }
        });
    }
    for (auto& th : threads) th.join();
    CHECK(nm_enqueue_main_thread(throwing_work, nullptr) == NM_OK);

    float observed_dt = 0.0f;
    uint64_t frame_tok = 0;
    auto on_frame = [](float dt, void* ud) {
        *static_cast<float*>(ud) += dt;
    };
    CHECK(nm_register_frame_callback(on_frame, &observed_dt, &frame_tok) == NM_OK);

    // Drain in two batches; throwing work must not stop frame callback
    CHECK(nm_drain_main_thread_queue(0.016f, 100) == NM_OK);
    CHECK(work_count.load() == 100);
    CHECK(nm_drain_main_thread_queue(0.016f, 0) == NM_OK);
    CHECK(work_count.load() == 200);
    CHECK(std::fabs(observed_dt - 0.032f) < 1e-5f);

    CHECK(nm_unregister_frame_callback(frame_tok) == NM_OK);
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_file_overlay_and_channels() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // File overlay registration + path normalization (UTF-16LE BOM payload stays zero-copy,
    // plain UTF-8 .ui payload auto-transcodes to UTF-16LE+BOM+CRLF with matching has_file_overlay size).
    static uint8_t kUiPayload[] = {0xFF, 0xFE, 'U', 0x00, 'I', 0x00, '!', 0x00};
    static uint8_t kUtf8UiPayload[] = {'b', 'e', 'g', 'i', 'n', '\n', 'e', 'n', 'd', '\n'};
    static uint8_t kBomlessUtf16Sm[] = {'v', 0x00, 'e', 0x00, 'r', 0x00};
    uint64_t ov_tok = 0;
    auto ov_cb = [](const char* path, uint8_t** out_data, size_t* out_size, void*) -> nm_status_t {
        if (std::strcmp(path, "metadata/ui/mods/garden/stockpile.ui") == 0) {
            *out_data = kUiPayload;
            *out_size = sizeof(kUiPayload);
            return NM_OK;
        }
        if (std::strcmp(path, "metadata/ui/mods/maxwell/maxwellpanel.ui") == 0) {
            *out_data = kUtf8UiPayload;
            *out_size = sizeof(kUtf8UiPayload);
            return NM_OK;
        }
        if (std::strcmp(path, "art/models/mods/maxwell/maxwell.sm") == 0) {
            *out_data = kBomlessUtf16Sm;
            *out_size = sizeof(kBomlessUtf16Sm);
            return NM_OK;
        }
        return NM_ERR_SYMBOL_NOT_FOUND;
    };
    CHECK(nm_register_file_overlay(ov_cb, nullptr, nullptr, &ov_tok) == NM_OK);

    uint8_t* data = nullptr;
    size_t sz = 0;
    CHECK(nm_resolve_file_overlay("Metadata\\UI\\Mods\\Garden\\Stockpile.ui", &data, &sz) == NM_OK);
    CHECK(data == kUiPayload && sz == sizeof(kUiPayload));

    // UTF-8 .ui -> UTF-16LE + BOM + CRLF ("begin\r\nend\r\n" = 2 + 12*2 = 26 bytes)
    size_t transcoded_has_sz = 0;
    CHECK(nm_has_file_overlay("Metadata/UI/Mods/Maxwell/MaxwellPanel.ui", &transcoded_has_sz) == NM_OK);
    CHECK(transcoded_has_sz == 26u);
    CHECK(nm_resolve_file_overlay("Metadata\\UI\\Mods\\Maxwell\\MaxwellPanel.ui", &data, &sz) == NM_OK);
    CHECK(sz == transcoded_has_sz && data != nullptr && data[0] == 0xFFu && data[1] == 0xFEu);
    CHECK(data[2] == 'b' && data[3] == 0x00u && data[12] == '\r' && data[13] == 0x00u && data[14] == '\n' && data[15] == 0x00u);
    CHECK(nm_free_file_overlay_buffer(data) == NM_OK);

    // BOM-less UTF-16LE .sm (already contains NUL bytes) must pass through untouched!
    CHECK(nm_resolve_file_overlay("Art/Models/Mods/Maxwell/maxwell.sm", &data, &sz) == NM_OK);
    CHECK(data == kBomlessUtf16Sm && sz == sizeof(kBomlessUtf16Sm));

    CHECK(nm_resolve_file_overlay("Metadata/UI/Missing.ui", &data, &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(nm_unregister_file_overlay(ov_tok) == NM_OK);

    // Host-ruleset channel (0x2c9 RX, 0x2ca TX)
    struct TxCapture { uint16_t opcode = 0; uint32_t ruleset = 0; std::vector<uint8_t> bytes; } tx_cap;
    auto tx_fn = [](uint16_t opcode, uint32_t ruleset_id, const uint8_t* payload, uint32_t len, void* ud) -> nm_status_t {
        auto* c = static_cast<TxCapture*>(ud);
        c->opcode = opcode;
        c->ruleset = ruleset_id;
        c->bytes.assign(payload, payload + len);
        return NM_OK;
    };
    CHECK(nm_set_packet_tx_override(tx_fn, &tx_cap) == NM_OK);

    std::vector<uint8_t> rx_bytes;
    uint64_t rs_tok = 0;
    auto rs_cb = [](uint32_t id, const uint8_t* p, uint32_t len, void* ud) {
        if (id == 0xA0u) static_cast<std::vector<uint8_t>*>(ud)->assign(p, p + len);
    };
    CHECK(nm_register_ruleset_handler(0xA0u, rs_cb, &rx_bytes, &rs_tok) == NM_OK);

    // Reject out-of-range ruleset id (>= 0xAF) and payload (> 0xFFFF)
    uint64_t bad_tok = 0;
    CHECK(nm_register_ruleset_handler(NM_RULESET_SLOT_COUNT, rs_cb, &rx_bytes, &bad_tok) == NM_ERR_INVALID_ARG);
    const uint8_t msg[] = {0xDE, 0xAD, 0xBE, 0xEF};
    CHECK(nm_send_ruleset_packet(0xA0u, msg, NM_RULESET_MAX_PAYLOAD + 1u) == NM_ERR_PAYLOAD_TOO_LARGE);

    // Valid ruleset RX and TX
    CHECK(nm_dispatch_ruleset_rx(0xA0u, msg, sizeof(msg)) == NM_OK);
    CHECK(rx_bytes.size() == 4 && rx_bytes[0] == 0xDE && rx_bytes[3] == 0xEF);
    // Unregistered ruleset id silently drops (10-verification.md §3)
    CHECK(nm_dispatch_ruleset_rx(0x99u, msg, sizeof(msg)) == NM_OK);

    CHECK(nm_send_ruleset_packet(0xA0u, msg, sizeof(msg)) == NM_OK);
    CHECK(tx_cap.opcode == NM_OPCODE_RULESET_C2S);
    CHECK(tx_cap.ruleset == 0xA0u);
    CHECK(tx_cap.bytes.size() == 4);

    // Chat fallback & suppression return value:
    // Callback returns 1 to suppress from game chat panel, 0 to pass through.
    std::string chat_captured;
    uint64_t chat_tok = 0;
    auto chat_cb = [](const char*, const char* text, void* ud) -> int32_t {
        *static_cast<std::string*>(ud) = text;
        if (std::strncmp(text, "##NM ", 5) == 0 || std::strcmp(text, "/suppress_me") == 0) {
            return 1;
        }
        return 0;
    };
    CHECK(nm_register_chat_channel_handler(chat_cb, &chat_captured, &chat_tok) == NM_OK);
    CHECK(nm_dispatch_chat_rx("System", "Hello Wraeclast") == 0);
    CHECK(chat_captured == "Hello Wraeclast");
    CHECK(nm_dispatch_chat_rx("System", "/suppress_me") == 1);
    CHECK(chat_captured == "/suppress_me");
    CHECK(nm_dispatch_chat_rx("System", "##NM open garden") == 1);
    CHECK(chat_captured == "##NM open garden");

    CHECK(nm_send_chat_line("/nm plant WildSeed") == NM_OK);
    CHECK(tx_cap.opcode == NM_OPCODE_CHAT_C2S);

    // Raw packet TX & 0x02FC+ opcode handler group + nm_stream_read
    const uint8_t raw_tx[] = {0x11, 0x22, 0x33};
    CHECK(nm_send_raw_packet(0x02FDu, raw_tx, sizeof(raw_tx)) == NM_OK);
    CHECK(tx_cap.opcode == 0x02FDu);
    CHECK(tx_cap.bytes == std::vector<uint8_t>({0x11, 0x22, 0x33}));

    struct OpcodeCapture {
        uint16_t             opcode = 0;
        std::vector<uint8_t> streamed;
        std::vector<uint8_t> direct;
    } op_cap;
    auto op_cb = [](uint16_t opcode, void* stream, const uint8_t* payload, uint32_t len, void* ud) -> int32_t {
        auto* c = static_cast<OpcodeCapture*>(ud);
        c->opcode = opcode;
        c->direct.assign(payload, payload + len);
        c->streamed.resize(len);
        if (len > 0 && nm_stream_read(stream, c->streamed.data(), len) != NM_OK) {
            return 0;
        }
        return 1;
    };
    uint64_t op_tok = 0;
    CHECK(nm_register_opcode_handler_group(0x02FCu, 0x0310u, op_cb, &op_cap, &op_tok) == NM_OK);
    const uint8_t op_rx[] = {0xCA, 0xFE, 0xBA, 0xBE};
    int32_t op_handled = 0;
    CHECK(nm_dispatch_opcode_rx(0x0300u, op_rx, sizeof(op_rx), &op_handled) == NM_OK);
    CHECK(op_handled == 1 && op_cap.opcode == 0x0300u);
    CHECK(op_cap.direct == std::vector<uint8_t>({0xCA, 0xFE, 0xBA, 0xBE}));
    CHECK(op_cap.streamed == std::vector<uint8_t>({0xCA, 0xFE, 0xBA, 0xBE}));
    op_handled = 1;
    CHECK(nm_dispatch_opcode_rx(0x0200u, op_rx, sizeof(op_rx), &op_handled) == NM_OK);
    CHECK(op_handled == 0);
    CHECK(nm_unregister_opcode_handler_group(op_tok) == NM_OK);

    // Non-Windows bootstrapper cleanly reports platform unsupported rather than crashing
#if !defined(_WIN32)
    CHECK(nm_bootstrap_managed_host("hostfxr.dll", "host.runtimeconfig.json", "LocalExile.Client.Host.dll")
          == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
#endif

    CHECK(nm_unregister_ruleset_handler(rs_tok) == NM_OK);
    CHECK(nm_unregister_chat_channel_handler(chat_tok) == NM_OK);
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_prologue_length_and_sha256() {
    // Verify whole-instruction stolen lengths (>= 14B, zero split instructions) on ALL 9 real 3.29.3d hook prologues!
    // 1. frame.state_stack_pass_a (0x1528f40): 5 + 5 + 5 = 15 bytes
    const uint8_t pass_a[] = {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18,
        0x48, 0x89, 0x74, 0x24, 0x20, 0x57, 0x48, 0x83, 0xEC, 0x50,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(pass_a, 14) == 15);

    // 2. files.exists_query (0x0e55340): 5 + 1 + 7 + 3 = 16 bytes
    const uint8_t fs_exists[] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x81, 0xEC, 0xA0, 0x00, 0x00, 0x00,
        0x48, 0x8B, 0xF9, 0x0F, 0x57, 0xC0,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(fs_exists, 14) == 16);

    // 3. files.size_query (0x0e557f0): 5 + 5 + 1 + 1 + 2 = 14 bytes
    const uint8_t fs_size[] = {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18,
        0x55, 0x57, 0x41, 0x56, 0x48, 0x8D, 0x6C, 0x24, 0xB9,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(fs_size, 14) == 14);

    // 4. files.read_variant_2 (0x0e55aa0): 5 + 5 + 1 + 1 + 2 = 14 bytes
    const uint8_t fs_range[] = {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18,
        0x55, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(fs_range, 14) == 14);

    // 5. files.read_whole_file (0x0e564d0) & read_variant_5 (0x0e56af0): 5 + 5 + 1 + 1 + 1 + 2 = 15 bytes
    const uint8_t fs_whole[] = {
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x54, 0x24, 0x10,
        0x55, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(fs_whole, 14) == 15);

    // 6. ui.control_load (0x18b08d0): 5 + 5 + 1 + 8 = 19 bytes
    const uint8_t ui_load[] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x7C, 0x24, 0x10,
        0x55, 0x48, 0x8D, 0xAC, 0x24, 0xB0, 0xFE, 0xFF, 0xFF, 0x48, 0x81, 0xEC, 0x50, 0x02, 0x00, 0x00,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(ui_load, 14) == 19);

    // 7. network.chat_panel_listener (0x017a270): 5 + 5 + 1 + 1 + 2 = 14 bytes
    const uint8_t chat_rx[] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x18,
        0x55, 0x57, 0x41, 0x56, 0x48, 0x8D, 0x6C, 0x24, 0xB0,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(chat_rx, 14) == 14);

    // 8. rulesets.s2c_0x2c9_filter (0x15a6b50): 5 + 1 + 1 + 1 + 2 + 2 + 2 = 14 bytes (stops cleanly before 41 57 push r15)
    const uint8_t rs_filter[] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x55, 0x56, 0x57,
        0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x8D, 0x6C, 0x24, 0xD9,
    };
    CHECK(nativemods::HookEngine::compute_stolen_length(rs_filter, 14) == 14);

    // Self-contained SHA-256 test vectors (NIST FIPS 180-4)
    CHECK(nativemods::sha256_hex_bytes(nullptr, 0) ==
          "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    const uint8_t abc[] = {'a', 'b', 'c'};
    CHECK(nativemods::sha256_hex_bytes(abc, 3) ==
          "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");

    ++g_tests_passed;
    return 0;
}

int test_disk_overlay_precedence_lazy_size_and_range() {
    namespace fs = std::filesystem;
    const fs::path root = fs::temp_directory_path() /
        ("nativemods_shim_overlay_range_test_" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
    std::error_code ec;
    CHECK(fs::create_directory(root, ec));
    const auto write = [](const fs::path& p, const std::string& s) {
        fs::create_directories(p.parent_path());
        std::ofstream ofs(p, std::ios::binary);
        ofs.exceptions(std::ios::badbit | std::ios::failbit);
        ofs.write(s.data(), static_cast<std::streamsize>(s.size()));
    };

    // Track privileged cleanup (junctions and denied ACLs) so early CHECK returns never leave them behind.
    const fs::path junction = root / "high" / "LinkedSub";
    const fs::path denied = root / "acl" / "Denied";
    const fs::path read_only_dir = root / "acl" / "ReadOnlyNoExec";
#ifdef _WIN32
    const std::string allow = "icacls \"" + denied.string() + "\" /remove:d *S-1-1-0 >nul 2>&1";
#endif
    struct Cleanup {
        std::function<void()> undo;
        ~Cleanup() {
            if (undo) undo();
        }
    } cleanup{[&] {
        std::error_code ignored;
#ifdef _WIN32
        RemoveDirectoryW(junction.c_str());
        std::system(allow.c_str());
#else
        fs::permissions(denied, fs::perms::owner_all, ignored);
        fs::permissions(read_only_dir, fs::perms::owner_all, ignored);
#endif
        fs::remove_all(root, ignored);
    }};

    std::string big(300000, '\0');
    for (size_t i = 0; i < big.size(); ++i) big[i] = static_cast<char>(i * 7);
    write(root / "low" / "Art" / "a.dds", "LOW");
    write(root / "low" / "Art" / "only_low.dds", big);
    write(root / "high" / "Art" / "a.dds", "HIGHER");
    const std::string ot_text = "version 2\r\n";
    write(root / "high" / "Metadata" / "x.ot", ot_text);
    write(root / "high" / "Metadata" / "large.ot", std::string(4194305, 'x'));
    write(root / "high" / "Metadata" / "retry.ot", ot_text);
    write(root / "high" / "Metadata" / "oversized.ot", "x");
    fs::resize_file(root / "high" / "Metadata" / "oversized.ot", 32u * 1024 * 1024 + 1);
    write(root / "outside" / "secret.dds", "SECRET");

#ifdef _WIN32
    // Directory junctions work without admin or Developer Mode and must be skipped as reparse points.
    const std::string mkj = "cmd /c mklink /J \"" + junction.string() + "\" \"" + (root / "outside").string() + "\" >nul 2>&1";
    CHECK(std::system(mkj.c_str()) == 0);
#else
    fs::create_symlink(root / "low" / "Art" / "only_low.dds", root / "high" / "external.dds");
    fs::create_symlink(root / "outside", junction);
#endif
    nativemods::OverlayAndChannels ov;
    uint64_t lo = 0, hi = 0;
    std::atomic<bool> ready{false};
    CHECK(ov.register_file_overlay_dir((root / "low").string().c_str(), &lo, nullptr, &ready) == NM_ERR_NOT_INITIALIZED);
    CHECK(lo == 0);
    ready = true;
    CHECK(ov.register_file_overlay_dir((root / "low").string().c_str(), &lo, nullptr, &ready) == NM_OK);
    size_t files = 0;
    CHECK(ov.register_file_overlay_dir((root / "high").string().c_str(), &hi, &files) == NM_OK);
    CHECK(files == 4 && ov.indexed_disk_file_count() == 6);  // includes shadowed a.dds; excludes link & oversized.ot
    CHECK(ov.has_file_overlay("LinkedSub/secret.dds", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(ov.has_file_overlay("Metadata/oversized.ot", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
#ifndef _WIN32
    CHECK(ov.has_file_overlay("external.dds", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
#endif

    size_t sz = 0;
    CHECK(ov.has_file_overlay("art/a.dds", &sz) == NM_OK && sz == 6);  // later dir wins
    CHECK(ov.has_file_overlay("Art/only_low.dds", &sz) == NM_OK && sz == big.size());
    CHECK(ov.has_file_overlay("Metadata/x.ot", &sz) == NM_OK && sz == 2u + ot_text.size() * 2u);  // lazy, normalized
    CHECK(ov.has_file_overlay("Metadata/x.ot", &sz) == NM_OK && sz == 2u + ot_text.size() * 2u);  // cached
    std::vector<uint8_t> resolved;
    CHECK(ov.resolve_file_overlay_owned("Metadata/large.ot", resolved));
    CHECK(ov.has_file_overlay("Metadata/large.ot", &sz) == NM_OK && sz == resolved.size());

    // Deleted file becomes unavailable consistently across exists/size/read, and recovers on invalidate_disk_path.
    const auto retry = root / "high" / "Metadata" / "retry.ot";
    fs::rename(retry, root / "held");
    CHECK(ov.has_file_overlay("Metadata/retry.ot", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(ov.has_file_overlay("Metadata/retry.ot", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(!ov.resolve_file_overlay_owned("Metadata/retry.ot", resolved));
    fs::rename(root / "held", retry);
    ov.invalidate_disk_path("Metadata/retry.ot");
    CHECK(ov.has_file_overlay("Metadata/retry.ot", &sz) == NM_OK && sz == 2u + ot_text.size() * 2u);

    std::vector<uint8_t> buf(70000, 0xCC);
    uint64_t copied = 0;
    CHECK(ov.read_disk_overlay_range("Art/only_low.dds", 250000, buf.size(), buf.data(), &copied));
    CHECK(copied == 50000);  // clamped at end of file
    CHECK(std::memcmp(buf.data(), big.data() + 250000, 50000) == 0);
    CHECK(ov.read_disk_overlay_range("Art/a.dds", 1, 3, buf.data(), &copied) && copied == 3);
    CHECK(std::memcmp(buf.data(), "IGH", 3) == 0);
    CHECK(!ov.read_disk_overlay_range("Metadata/x.ot", 0, 4, buf.data(), &copied));  // text takes the whole-file path
    CHECK(!ov.read_disk_overlay_range("Art/missing.dds", 0, 4, buf.data(), &copied));
    CHECK(ov.read_disk_overlay_range("Art/a.dds", UINT64_MAX, 1, buf.data(), &copied) && copied == 0);
    CHECK(ov.read_disk_overlay_range("Art/a.dds", 5, UINT64_MAX, buf.data(), &copied) && copied == 1);
    CHECK(buf[0] == 'R');

    // A file replaced after the scan: the size query follows what the last read saw.
    fs::resize_file(root / "low" / "Art" / "only_low.dds", 1000);
    CHECK(ov.read_disk_overlay_range("Art/only_low.dds", 0, buf.size(), buf.data(), &copied) && copied == 1000);
    CHECK(ov.has_file_overlay("Art/only_low.dds", &sz) == NM_OK && sz == 1000);
    write(root / "low" / "Art" / "only_low.dds", big);
    CHECK(ov.resolve_file_overlay_owned("Art/only_low.dds", resolved) && resolved.size() == big.size());
    CHECK(ov.has_file_overlay("Art/only_low.dds", &sz) == NM_OK && sz == big.size());

    // Publishing managed known paths must never rescan disk roots (reuses disk_dirs and disk_filters).
    write(root / "low" / "Art" / "later.dds", "new");
    write(root / "high" / "Art" / "unscanned.dds", "new");
    const auto before_pub = ov.acquire_index();
    uint64_t token = 0;
    auto cb = [](const char*, uint8_t** data, size_t* size, void*) -> nm_status_t {
        static uint8_t payload[] = {'C'};
        *data = payload;
        *size = sizeof(payload);
        return NM_OK;
    };
    CHECK(ov.register_file_overlay(cb, nullptr, nullptr, &token) == NM_OK);
    CHECK(!ov.read_disk_overlay_range("Art/a.dds", 0, 1, buf.data(), &copied));
    const char* known = "Art/a.dds";
    CHECK(ov.set_file_overlay_known_paths(token, &known, 1) == NM_OK);
    const auto after_pub = ov.acquire_index();
    CHECK(after_pub->disk_dirs.size() == before_pub->disk_dirs.size());
    CHECK(after_pub->disk_dirs[0] == before_pub->disk_dirs[0]);
    CHECK(after_pub->disk_filters[0] == before_pub->disk_filters[0]);
    CHECK(!ov.read_disk_overlay_range("ART\\a.dds", 0, 1, buf.data(), &copied));
    CHECK(ov.resolve_file_overlay_owned(known, resolved) && resolved.size() == 1 && resolved[0] == 'C');
    CHECK(ov.read_disk_overlay_range("Art/only_low.dds", 0, 1, buf.data(), &copied) && copied == 1);
    CHECK(ov.unregister_file_overlay(token) == NM_OK);
    CHECK(ov.set_file_overlay_known_paths(token, &known, 1) == NM_ERR_INVALID_ARG);
    CHECK(ov.has_file_overlay("Art/later.dds", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(ov.has_file_overlay("Art/unscanned.dds", &sz) == NM_ERR_SYMBOL_NOT_FOUND);

    // Deleting a shadowing higher-priority file falls through to the lower-priority root on the first read.
    fs::rename(root / "high" / "Art" / "a.dds", root / "high" / "Art" / "b.dds");
    CHECK(ov.read_disk_overlay_range("Art/a.dds", 0, 6, buf.data(), &copied) && copied == 3);
    CHECK(std::memcmp(buf.data(), "LOW", 3) == 0);
    CHECK(ov.has_file_overlay("Art/a.dds", &sz) == NM_OK && sz == 3);

    // Editing a text file or growing it past 32 MiB updates cleanly on invalidate_disk_path without re-walking.
    write(root / "high" / "Metadata" / "x.ot", std::string(ot_text.size(), '\n'));
    ov.invalidate_disk_path("Metadata/x.ot");
    CHECK(ov.has_file_overlay("Metadata/x.ot", &sz) == NM_OK && sz == 2u + ot_text.size() * 4u);
    fs::resize_file(retry, 32u * 1024 * 1024 + 1);
    ov.invalidate_disk_path("Metadata/retry.ot");
    CHECK(ov.has_file_overlay("Metadata/retry.ot", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(!ov.resolve_file_overlay_owned("Metadata/retry.ot", resolved));

    CHECK(ov.unregister_file_overlay_dir(hi) == NM_OK);
    CHECK(ov.unregister_file_overlay_dir(lo) == NM_OK);

    // Batch startup registration skips unreadable/non-directory roots and returns per-root counts.
    write(root / "not_a_dir", "file");
    std::vector<uint64_t> batch_tokens;
    std::vector<size_t> batch_counts;
    CHECK(ov.register_file_overlay_dirs(
              {(root / "not_a_dir").string(), (root / "low").string()}, &batch_tokens, &batch_counts) == NM_OK);
    CHECK(batch_tokens.size() == 2 && batch_tokens[0] == 0 && batch_tokens[1] != 0);
    CHECK(batch_counts.size() == 2 && batch_counts[0] == 0 && batch_counts[1] == 3);

    const std::wstring wide = L"Art/\U0001F600.dds";
    const std::string utf8 = "art/\xF0\x9F\x98\x80.dds";
    CHECK(ov.hash_virtual_path_ci_wide(wide.data(), wide.size()) == ov.hash_virtual_path_ci_utf8(utf8.data(), utf8.size()));
    const wchar_t lone[] = {L'a', static_cast<wchar_t>(0xD83D), L'.', L'd'};  // unpaired surrogate -> U+FFFD
    CHECK(ov.hash_virtual_path_ci_wide(lone, 4) == ov.hash_virtual_path_ci_utf8("a\xEF\xBF\xBD.d", 6));
#if !defined(_WIN32)
    const wchar_t oob[] = {static_cast<wchar_t>(0x110000), static_cast<wchar_t>(-1)};
    CHECK(ov.hash_virtual_path_ci_wide(oob, 2) == ov.hash_virtual_path_ci_utf8("\xEF\xBF\xBD\xEF\xBF\xBD", 6));
#endif
    std::weak_ptr<const nativemods::OverlayIndex> original = ov.acquire_index();
    {
        auto pin = ov.acquire_index();
        CHECK(ov.register_file_overlay(cb, nullptr, nullptr, &token) == NM_OK);
        std::weak_ptr<const nativemods::OverlayIndex> middle = ov.acquire_index();
        CHECK(ov.unregister_file_overlay(token) == NM_OK);
        CHECK(middle.expired());
        CHECK(ov.acquire_index()->disk_filters.front() == pin->disk_filters.front());
        // A link put in an indexed file's place is refused, not followed or served as an empty file.
        fs::rename(root / "low" / "Art" / "a.dds", root / "saved");
#ifdef _WIN32
        const bool linked = CreateSymbolicLinkW((root / "low" / "Art" / "a.dds").c_str(), (root / "saved").c_str(),
                                                0x2 /* SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE */) != 0;
#else
        fs::create_symlink(root / "saved", root / "low" / "Art" / "a.dds");
        const bool linked = true;
#endif
        if (linked) {
            CHECK(!ov.resolve_file_overlay_owned("Art/a.dds", resolved));
            CHECK(!ov.read_disk_overlay_range("Art/a.dds", 0, 1, buf.data(), &copied));
            CHECK(ov.has_file_overlay("Art/a.dds", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
        } else {
            std::printf("  [SKIP] link in place of an indexed file (no symlink privilege)\n");
        }
        ov.clear();
        CHECK(ov.acquire_index().get() == nullptr);
        CHECK(pin.get()->disk_dirs.size() == 1 && pin.get()->disk_dirs[0]->contains("art/only_low.dds"));
        CHECK(!original.expired());
    }
    CHECK(original.expired());
    CHECK(ov.has_file_overlay("Art/only_low.dds", &sz) == NM_ERR_SYMBOL_NOT_FOUND);

    // An unreadable subdirectory (including POSIX r-- without x) costs a mount only that subdirectory.
    write(root / "acl" / "Art" / "ok.dds", "OK");
    write(denied / "hidden.dds", "NO");
#ifdef _WIN32
    const std::string deny = "icacls \"" + denied.string() + "\" /deny *S-1-1-0:(RD) >nul 2>&1";
    bool locked = std::system(deny.c_str()) == 0;
    if (locked) {
        // Wine's icacls stub exits 0 without enforcing NTFS ACLs on Linux filesystems.
        WIN32_FIND_DATAW probe_fd{};
        HANDLE probe = FindFirstFileW((denied / "*").c_str(), &probe_fd);
        if (probe != INVALID_HANDLE_VALUE) {
            FindClose(probe);
            locked = false;
        }
    }
#else
    write(read_only_dir / "hidden2.dds", "NO2");
    fs::permissions(denied, fs::perms::none, ec);
    std::error_code ec2;
    fs::permissions(read_only_dir, fs::perms::owner_read, ec2);
    const bool locked = !ec && !ec2 && ::geteuid() != 0;  // root ignores directory modes
#endif
    if (locked) {
        uint64_t acl_tok = 0;
        CHECK(ov.register_file_overlay_dir((root / "acl").string().c_str(), &acl_tok, &files) == NM_OK);
        CHECK(files == 1 && ov.has_file_overlay("Art/ok.dds", &sz) == NM_OK && sz == 2);
        CHECK(ov.has_file_overlay("Denied/hidden.dds", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
#ifndef _WIN32
        CHECK(ov.has_file_overlay("ReadOnlyNoExec/hidden2.dds", nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
        // An untraversable (0400) root directory must fail registration, not mount as an empty overlay.
        uint64_t ro_root_tok = 0;
        CHECK(ov.register_file_overlay_dir(read_only_dir.string().c_str(), &ro_root_tok, &files) ==
              NM_ERR_INVALID_DATA);
        CHECK(ro_root_tok == 0);
#endif
        CHECK(ov.unregister_file_overlay_dir(acl_tok) == NM_OK);
    } else {
        std::printf("  [SKIP] inaccessible overlay subdirectory (could not deny access)\n");
    }

    // Deeply nested subdirectories past kMaxOverlayDirDepth (128) are skipped iteratively without stack overflow.
    {
        const fs::path deep_root = root / "deep";
        fs::path cur = deep_root;
        std::string deep_rel;
#ifdef _WIN32
        const fs::path ext_root = fs::path(L"\\\\?\\" + fs::absolute(deep_root).wstring());
        cur = ext_root;
#endif
        fs::create_directories(cur, ec);
        if (!ec) {
            write(cur / "shallow.dds", "OK");
            for (int depth = 0; depth < 140 && !ec; ++depth) {
                cur /= "d";
                fs::create_directory(cur, ec);
                deep_rel += "d/";
            }
            if (!ec) {
                write(cur / "too_deep.dds", "DEEP");
                uint64_t deep_tok = 0;
                size_t deep_files = 0;
#ifdef _WIN32
                const std::string reg_root = "\\\\?\\" + fs::absolute(deep_root).string();
#else
                const std::string reg_root = deep_root.string();
#endif
                CHECK(ov.register_file_overlay_dir(reg_root.c_str(), &deep_tok, &deep_files) == NM_OK);
                CHECK(deep_files == 1);
                CHECK(ov.has_file_overlay("shallow.dds", &sz) == NM_OK && sz == 2);
                CHECK(ov.has_file_overlay((deep_rel + "too_deep.dds").c_str(), nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
                CHECK(ov.unregister_file_overlay_dir(deep_tok) == NM_OK);
            }
            // Remove bottom-up so long paths clean up reliably on Windows without hitting MAX_PATH.
            std::error_code rm_ec;
            fs::remove(cur / "too_deep.dds", rm_ec);
            for (int depth = 0; depth < 140; ++depth) {
                fs::remove(cur, rm_ec);
                cur = cur.parent_path();
            }
            fs::remove(cur / "shallow.dds", rm_ec);
            fs::remove(cur, rm_ec);
        }
    }
    std::printf("  [OK] disk overlay precedence, lazy text size, range read\n");
    ++g_tests_passed;
    return 0;
}

int test_disk_overlays_audio_and_wire_encoders() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // Create temp overlay directory with binary (.datc64) and text (.ot) files
    namespace fs = std::filesystem;
    const fs::path tmp_root = fs::temp_directory_path() /
        ("nativemods_shim_overlay_test_" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
    std::error_code ec;
    CHECK(fs::create_directory(tmp_root, ec));
    fs::create_directories(tmp_root / "Data", ec);
    fs::create_directories(tmp_root / "Metadata" / "Pet" / "Mods" / "Maxwell", ec);

    const std::vector<uint8_t> dat_bytes = {0x04, 0x02, 0x00, 0x00, 0xBB, 0xBB, 0xBB, 0xBB};
    {
        std::ofstream ofs(tmp_root / "Data" / "Pet.datc64", std::ios::binary);
        ofs.write(reinterpret_cast<const char*>(dat_bytes.data()), static_cast<std::streamsize>(dat_bytes.size()));
    }
    const std::string ot_text = "version 2\r\nextends \"Metadata/Pet/Pet\"\r\n";
    {
        std::ofstream ofs(tmp_root / "Metadata" / "Pet" / "Mods" / "Maxwell" / "MaxwellPet.ot", std::ios::binary);
        ofs.write(ot_text.data(), static_cast<std::streamsize>(ot_text.size()));
    }

    uint64_t dir_tok = 0;
    CHECK(nm_register_file_overlay_dir(tmp_root.string().c_str(), &dir_tok) == NM_OK);
    CHECK(dir_tok != 0);

    size_t sz = 0;
    CHECK(nm_has_file_overlay("data\\pet.datc64", &sz) == NM_OK);
    CHECK(sz == dat_bytes.size());
    CHECK(nm_has_file_overlay("Metadata/Pet/Mods/Maxwell/MaxwellPet.ot", &sz) == NM_OK);
    // Plain UTF-8 .ot on disk auto-transcodes to UTF-16LE + BOM + CRLF (2 + len*2 bytes).
    CHECK(sz == 2u + ot_text.size() * 2u);
    CHECK(nm_has_file_overlay("Data/DoesNotExist.datc64", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    // Reject path traversal
    CHECK(nm_has_file_overlay("../etc/passwd", &sz) == NM_ERR_SYMBOL_NOT_FOUND);

    uint8_t* resolved = nullptr;
    size_t resolved_sz = 0;
    CHECK(nm_resolve_file_overlay("DATA/PET.DATC64", &resolved, &resolved_sz) == NM_OK);
    CHECK(resolved != nullptr && resolved_sz == dat_bytes.size());
    CHECK(std::memcmp(resolved, dat_bytes.data(), dat_bytes.size()) == 0);
    CHECK(nm_free_file_overlay_buffer(resolved) == NM_OK);

    CHECK(nm_resolve_file_overlay("Metadata/Pet/Mods/Maxwell/MaxwellPet.ot", &resolved, &resolved_sz) == NM_OK);
    CHECK(resolved != nullptr && resolved_sz == 2u + ot_text.size() * 2u);
    CHECK(resolved[0] == 0xFFu && resolved[1] == 0xFEu && resolved[2] == 'v' && resolved[3] == 0x00u);
    CHECK(nm_free_file_overlay_buffer(resolved) == NM_OK);

    CHECK(nm_unregister_file_overlay_dir(dir_tok) == NM_OK);
    CHECK(nm_has_file_overlay("Data/Pet.datc64", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    std::ofstream(tmp_root / ".offline-node-dat") << "Standalone node DAT output.\n";
    uint64_t marked_tok = 0;
    CHECK(nm_register_file_overlay_dir(tmp_root.string().c_str(), &marked_tok) == NM_OK);
    CHECK(nm_has_file_overlay("Data/Pet.datc64", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(nm_unregister_file_overlay_dir(marked_tok) == NM_OK);
    fs::remove_all(tmp_root, ec);

    // FMOD 3D init must pass FMOD_INIT_NORMAL (0x0) on both default and NOSOUND init
    // so listener up = (0, 0, -1) matches all three PoE 3.29 Z-down left-handed camera axes.
    CHECK(nativemods::LiveAudioManager::kFmodInitNormal == 0x00000000u);
    {
        struct MockFmodInit {
            int init_calls = 0;
            uint32_t seen_flags[2] = {0xFFFFFFFFu, 0xFFFFFFFFu};
            uint32_t set_output_type = 0u;
            int set_output_calls = 0;
        } mock_init{};
        bool used_nosound = false;
        const int32_t rc = nativemods::LiveAudioManager::init_fmod_system_with_fallback(
            &mock_init,
            64,
            +[](void* sys, int32_t, uint32_t flags, void*) -> int32_t {
                auto* m = static_cast<MockFmodInit*>(sys);
                if (m->init_calls < 2) {
                    m->seen_flags[m->init_calls] = flags;
                }
                return (++m->init_calls == 1) ? -1 : 0;
            },
            +[](void* sys, uint32_t output_type) -> int32_t {
                auto* m = static_cast<MockFmodInit*>(sys);
                m->set_output_calls++;
                m->set_output_type = output_type;
                return 0;
            },
            &used_nosound);
        CHECK(rc == 0);
        CHECK(used_nosound);
        CHECK(mock_init.init_calls == 2);
        CHECK(mock_init.set_output_calls == 1);
        CHECK(mock_init.set_output_type == nativemods::LiveAudioManager::kFmodOutputNoSound);
        CHECK(mock_init.seen_flags[0] == nativemods::LiveAudioManager::kFmodInitNormal);
        CHECK(mock_init.seen_flags[1] == nativemods::LiveAudioManager::kFmodInitNormal);
    }
    // Default init succeeds: NOSOUND fallback is never invoked.
    {
        struct MockFmodInit {
            int init_calls = 0;
            uint32_t seen_flags = 0xFFFFFFFFu;
            int set_output_calls = 0;
        } mock_ok{};
        bool used_nosound = true;
        const int32_t rc = nativemods::LiveAudioManager::init_fmod_system_with_fallback(
            &mock_ok,
            64,
            +[](void* sys, int32_t, uint32_t flags, void*) -> int32_t {
                auto* m = static_cast<MockFmodInit*>(sys);
                m->init_calls++;
                m->seen_flags = flags;
                return 0;
            },
            +[](void* sys, uint32_t) -> int32_t {
                static_cast<MockFmodInit*>(sys)->set_output_calls++;
                return 0;
            },
            &used_nosound);
        CHECK(rc == 0);
        CHECK(!used_nosound);
        CHECK(mock_ok.init_calls == 1);
        CHECK(mock_ok.set_output_calls == 0);
        CHECK(mock_ok.seen_flags == nativemods::LiveAudioManager::kFmodInitNormal);
    }
    // Both default and NOSOUND init fail: used_nosound remains false.
    {
        struct MockFmodInit {
            int init_calls = 0;
            int set_output_calls = 0;
        } mock_both_fail{};
        bool used_nosound = true;
        const int32_t rc = nativemods::LiveAudioManager::init_fmod_system_with_fallback(
            &mock_both_fail,
            64,
            +[](void* sys, int32_t, uint32_t, void*) -> int32_t {
                static_cast<MockFmodInit*>(sys)->init_calls++;
                return -2;
            },
            +[](void* sys, uint32_t) -> int32_t {
                static_cast<MockFmodInit*>(sys)->set_output_calls++;
                return 0;
            },
            &used_nosound);
        CHECK(rc == -2);
        CHECK(!used_nosound);
        CHECK(mock_both_fail.init_calls == 2);
        CHECK(mock_both_fail.set_output_calls == 1);
    }
    // system_set_output(NOSOUND) fails: retry is skipped, original init rc is preserved, and used_nosound remains false.
    {
        struct MockFmodInit {
            int init_calls = 0;
            int set_output_calls = 0;
        } mock_out_fail{};
        bool used_nosound = true;
        const int32_t rc = nativemods::LiveAudioManager::init_fmod_system_with_fallback(
            &mock_out_fail,
            64,
            +[](void* sys, int32_t, uint32_t, void*) -> int32_t {
                static_cast<MockFmodInit*>(sys)->init_calls++;
                return -1;
            },
            +[](void* sys, uint32_t) -> int32_t {
                static_cast<MockFmodInit*>(sys)->set_output_calls++;
                return -3;
            },
            &used_nosound);
        CHECK(rc == -1);
        CHECK(!used_nosound);
        CHECK(mock_out_fail.init_calls == 1);
        CHECK(mock_out_fail.set_output_calls == 1);
    }
    // Null system, null system_init, or non-positive max_channels returns -1 and leaves used_nosound false.
    {
        bool used_nosound = true;
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  nullptr, 64,
                  +[](void*, int32_t, uint32_t, void*) -> int32_t { return 0; },
                  nullptr, &used_nosound) == -1);
        CHECK(!used_nosound);

        int dummy = 0;
        used_nosound = true;
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  &dummy, 64, nullptr, nullptr, &used_nosound) == -1);
        CHECK(!used_nosound);

        used_nosound = true;
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  &dummy, 0,
                  +[](void*, int32_t, uint32_t, void*) -> int32_t { return 0; },
                  nullptr, &used_nosound) == -1);
        CHECK(!used_nosound);

        used_nosound = true;
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  &dummy, -1,
                  +[](void*, int32_t, uint32_t, void*) -> int32_t { return 0; },
                  nullptr, &used_nosound) == -1);
        CHECK(!used_nosound);

        // out_nosound == nullptr and system_set_output == nullptr must not crash.
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  &dummy, 64,
                  +[](void*, int32_t, uint32_t, void*) -> int32_t { return 0; },
                  nullptr, nullptr) == 0);
        CHECK(nativemods::LiveAudioManager::init_fmod_system_with_fallback(
                  &dummy, 64,
                  +[](void*, int32_t, uint32_t, void*) -> int32_t { return -5; },
                  nullptr, nullptr) == -5);

        // map_fmod_status mappings verified against PoE 3.29.3d fmod.dll (FMOD Core 2.03).
        CHECK(nativemods::LiveAudioManager::map_fmod_status(29) == NM_ERR_INVALID_ARG);
        CHECK(nativemods::LiveAudioManager::map_fmod_status(30) == NM_ERR_INVALID_ARG);
        CHECK(nativemods::LiveAudioManager::map_fmod_status(31) == NM_ERR_INVALID_ARG);
        CHECK(nativemods::LiveAudioManager::map_fmod_status(36) == NM_ERR_INVALID_ARG);
        CHECK(nativemods::LiveAudioManager::map_fmod_status(67) == NM_ERR_NOT_INITIALIZED);
        CHECK(nativemods::LiveAudioManager::map_fmod_status(74) == NM_ERR_INVALID_DATA);
    }

    // Live audio C ABI lifecycle (looping OGG + volume + is_playing + stop + event)
    int32_t handle = 0;
    CHECK(nm_audio_play_ogg("Audio/Mods/Maxwell/stock_market.ogg", 0.75f, 1, &handle) == NM_OK);
    CHECK(handle > 0);
    int32_t playing = 0;
    CHECK(nm_audio_is_playing(handle, &playing) == NM_OK);
    CHECK(playing == 1);
    CHECK(nm_audio_set_volume(handle, 0.4f) == NM_OK);
    CHECK(nm_audio_stop(handle) == NM_OK);
    CHECK(nm_audio_is_playing(handle, &playing) == NM_OK);
    CHECK(playing == 0);

    int32_t evt_handle = 0;
    CHECK(nm_audio_play_event("event:/Mods/Maxwell/Summon", 0.9f, &evt_handle) == NM_OK);
    CHECK(evt_handle > 0);
    CHECK(nm_audio_stop(evt_handle) == NM_OK);

    // Verify exact PoE 3.29 C->S wire encoders (0x0015 chat & 0x02CA ruleset compact-int)
    const auto chat_wire = nativemods::LiveEngineHooks::encode_c2s_chat_packet("/maxwell");
    CHECK(chat_wire.size() == 4 + 8 + 1);
    CHECK(chat_wire[0] == 0x00 && chat_wire[1] == 0x15);
    CHECK(chat_wire[2] == 0x00 && chat_wire[3] == 0x08);
    CHECK(chat_wire[4] == '/' && chat_wire[12] == 0x00);

    const auto mixed_chat = nativemods::LiveEngineHooks::encode_c2s_chat_packet("A\xE2\x82\xAC");
    CHECK(mixed_chat == std::vector<uint8_t>({0x00, 0x15, 0x00, 0x02, 'A', 0x80, 0xAC, 0x20, 0x00}));

    const std::vector<uint8_t> small_payload = {0x01, 0x02, 0x03};
    const auto raw = nativemods::LiveEngineHooks::encode_c2s_raw_packet(0x02FD, small_payload.data(), 3);
    CHECK(raw == std::vector<uint8_t>({0x02, 0xFD, 0x01, 0x02, 0x03}));
    CHECK(nativemods::LiveEngineHooks::encode_c2s_raw_packet(0x02FD, nullptr, 0) ==
          std::vector<uint8_t>({0x02, 0xFD}));
    CHECK(nativemods::LiveEngineHooks::encode_c2s_ruleset_packet(0x9E, nullptr, 0) ==
          std::vector<uint8_t>({0x02, 0xCA, 0x9E, 0x00}));
    const auto rs_small = nativemods::LiveEngineHooks::encode_c2s_ruleset_packet(0x9E, small_payload.data(), 3);
    CHECK(rs_small.size() == 7);
    CHECK(std::memcmp(rs_small.data() + 4, small_payload.data(), small_payload.size()) == 0);
    CHECK(rs_small[0] == 0x02 && rs_small[1] == 0xCA && rs_small[2] == 0x9E && rs_small[3] == 0x03);

    const std::vector<uint8_t> med_payload(200, 0xAA);
    const auto rs_med = nativemods::LiveEngineHooks::encode_c2s_ruleset_packet(0xA2, med_payload.data(), 200);
    CHECK(rs_med.size() == 5 + 200);
    CHECK(std::memcmp(rs_med.data() + 5, med_payload.data(), med_payload.size()) == 0);
    CHECK(rs_med[0] == 0x02 && rs_med[1] == 0xCA && rs_med[2] == 0xA2);
    CHECK(rs_med[3] == 0x80 && rs_med[4] == 200);

    const std::vector<uint8_t> big_payload(0x4005, 0x55);
    const auto rs_big = nativemods::LiveEngineHooks::encode_c2s_ruleset_packet(0xA2, big_payload.data(), 0x4005);
    CHECK(rs_big.size() == 6 + 0x4005);
    CHECK(std::memcmp(rs_big.data() + 6, big_payload.data(), big_payload.size()) == 0);
    CHECK(rs_big[3] == 0xC0 && rs_big[4] == 0x40 && rs_big[5] == 0x05);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_overlay_hash_prefilter_and_connection_token() {
    // 1. Verify exact UTF-8 <-> UTF-16LE case-insensitive slash-normalized hash parity
    const char* u8_a = "Data/MTXTypes.datc64";
    const char* u8_b = "/data\\mtxtypes.datc64";
    const wchar_t* w_a = L"Data\\MTXTypes.datc64";
    const wchar_t* w_b = L"/DATA/MtxTypes.datc64";
    const uint64_t h_u8_a = nativemods::OverlayAndChannels::hash_virtual_path_ci_utf8(u8_a, std::strlen(u8_a));
    const uint64_t h_u8_b = nativemods::OverlayAndChannels::hash_virtual_path_ci_utf8(u8_b, std::strlen(u8_b));
    const uint64_t h_w_a  = nativemods::OverlayAndChannels::hash_virtual_path_ci_wide(w_a, std::wcslen(w_a));
    const uint64_t h_w_b  = nativemods::OverlayAndChannels::hash_virtual_path_ci_wide(w_b, std::wcslen(w_b));
    CHECK(h_u8_a != 0);
    CHECK(h_u8_a == h_u8_b);
    CHECK(h_u8_a == h_w_a);
    CHECK(h_u8_a == h_w_b);

    // 2. Verify nm_set_file_overlay_known_paths prevents callback invocations for all non-matching stock paths!
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    static uint8_t kPanelBytes[] = {0xFF, 0xFE, 'O', 0x00, 'K', 0x00};
    struct FilterProbe {
        int calls = 0;
    } probe;

    auto filtered_cb = [](const char* path, uint8_t** out_data, size_t* out_size, void* ud) -> nm_status_t {
        auto* p = static_cast<FilterProbe*>(ud);
        ++p->calls;
        if (std::strcmp(path, "metadata/ui/mods/maxwell/maxwellpanel.ui") == 0) {
            *out_data = kPanelBytes;
            *out_size = sizeof(kPanelBytes);
            return NM_OK;
        }
        return NM_ERR_SYMBOL_NOT_FOUND;
    };

    uint64_t tok = 0;
    CHECK(nm_register_file_overlay(filtered_cb, nullptr, &probe, &tok) == NM_OK);
    const char* known[] = {"Metadata\\UI\\Mods\\Maxwell\\MaxwellPanel.ui"};
    CHECK(nm_set_file_overlay_known_paths(tok, known, 1) == NM_OK);

    // Query 2000 stock game paths -> callback MUST NOT be invoked even once!
    size_t sz = 0;
    for (int i = 0; i < 2000; ++i) {
        std::string stock = "Art/Textures/Stock_" + std::to_string(i) + ".dds";
        CHECK(nm_has_file_overlay(stock.c_str(), &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    }
    CHECK(probe.calls == 0);

    // Query the registered overlay path (with different casing/slashes) -> callback IS invoked!
    CHECK(nm_has_file_overlay("METADATA/ui/mods/maxwell/MAXWELLPANEL.UI", &sz) == NM_OK);
    CHECK(sz == sizeof(kPanelBytes));
    CHECK(probe.calls == 1);

    // Empty known path list -> callback bypassed completely!
    CHECK(nm_set_file_overlay_known_paths(tok, nullptr, 0) == NM_OK);
    CHECK(nm_has_file_overlay("Metadata/UI/Mods/Maxwell/MaxwellPanel.ui", &sz) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(probe.calls == 1);

    // 3. Verify nm_get_active_connection_token returns 0 cleanly on synthetic build
    uint64_t conn_tok = 0xDEADBEEFull;
    CHECK(nm_get_active_connection_token(&conn_tok) == NM_OK);
    CHECK(conn_tok == 0ull);

    // 4. Verify native UI ABI argument validation & safe non-live status codes
    void* ui_ptr = nullptr;
    uint64_t click_tok = 0;
    auto dummy_click = [](void*, void*) {};
    CHECK(nm_ui_get_root(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_window(nullptr, &ui_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_window("Metadata/UI/Mods/Siphon/SiphonPicker.ui", &ui_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_create_window_with_ids(nullptr, nullptr, "a", &ui_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_window_with_ids(nullptr, "Metadata/UI/Mods/Siphon/SiphonPicker.ui", "a", &ui_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_find_child(nullptr, "affix_row_0", &ui_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_visible(nullptr, 0) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_text(nullptr, "test", 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_subscribe_click(nullptr, dummy_click, nullptr, &click_tok) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_subscribe_click(reinterpret_cast<void*>(0x1234), dummy_click, nullptr, &click_tok)
          == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    CHECK(nm_unregister_file_overlay(tok) == NM_OK);
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_x64_decoder_and_rip_relocation() {
    using nativemods::HookEngine;

    // 1. Verify full x64 instruction length decoder coverage
    const uint8_t rex_mov[]   = {0x48, 0x89, 0x5C, 0x24, 0x10};                 // 5B
    const uint8_t vex2_zero[] = {0xC5, 0xF8, 0x77};                             // vzeroupper (3B)
    const uint8_t vex2_mov[]  = {0xC5, 0xF8, 0x28, 0xC1};                       // vmovaps xmm0, xmm1 (4B)
    const uint8_t vex3_op[]   = {0xC4, 0xE2, 0x7D, 0x18, 0x05, 0, 0, 0, 0};     // vbroadcastss ymm0, [rip+0] (9B)
    const uint8_t vex3_3a[]   = {0xC4, 0xE3, 0x79, 0x0F, 0xC1, 0x04};           // vpalignr (6B)
    const uint8_t evex_mov[]  = {0x62, 0xF1, 0x7C, 0x48, 0x28, 0xC1};           // vmovaps zmm0, zmm1 (6B)
    const uint8_t op_0f38[]   = {0x66, 0x0F, 0x38, 0x00, 0xC1};                 // pshufb (5B)
    const uint8_t op_0f3a[]   = {0x66, 0x0F, 0x3A, 0x0F, 0xC1, 0x04};           // palignr imm8 (6B)
    const uint8_t f6_test[]   = {0xF6, 0x05, 0x00, 0x00, 0x00, 0x00, 0x01};     // test byte [rip+0], 1 (7B)
    const uint8_t f6_not[]    = {0xF6, 0xD0};                                   // not al (2B)
    const uint8_t f7_test[]   = {0x48, 0xF7, 0xC1, 0x01, 0x00, 0x00, 0x00};     // test rcx, 1 (7B)
    const uint8_t f7_neg[]    = {0x48, 0xF7, 0xD8};                             // neg rax (3B)
    const uint8_t call_rel[]  = {0xE8, 0x10, 0x00, 0x00, 0x00};                 // call +16 (5B)
    const uint8_t jcc_near[]  = {0x0F, 0x84, 0x20, 0x00, 0x00, 0x00};           // je near (6B)
    const uint8_t jcc_short[] = {0x75, 0x05};                                   // jne short (2B)
    const uint8_t jmp_short[] = {0xEB, 0xFE};                                   // jmp short (2B)
    const uint8_t mov_imm64[] = {0x48, 0xB8, 1, 2, 3, 4, 5, 6, 7, 8};           // movabs rax, imm64 (10B)
    const uint8_t invalid64[] = {0x06, 0x90, 0x90};                             // push es (invalid in x64)

    CHECK(HookEngine::decode_x64_insn(rex_mov, sizeof(rex_mov)).length == 5);
    CHECK(HookEngine::decode_x64_insn(vex2_zero, sizeof(vex2_zero)).length == 3);
    CHECK(HookEngine::decode_x64_insn(vex2_mov, sizeof(vex2_mov)).length == 4);
    const auto d_vex3 = HookEngine::decode_x64_insn(vex3_op, sizeof(vex3_op));
    CHECK(d_vex3.length == 9 && d_vex3.is_rip_relative && d_vex3.disp_offset == 5);
    CHECK(HookEngine::decode_x64_insn(vex3_3a, sizeof(vex3_3a)).length == 6);
    CHECK(HookEngine::decode_x64_insn(evex_mov, sizeof(evex_mov)).length == 6);
    CHECK(HookEngine::decode_x64_insn(op_0f38, sizeof(op_0f38)).length == 5);
    CHECK(HookEngine::decode_x64_insn(op_0f3a, sizeof(op_0f3a)).length == 6);
    const auto d_f6 = HookEngine::decode_x64_insn(f6_test, sizeof(f6_test));
    CHECK(d_f6.length == 7 && d_f6.is_rip_relative && d_f6.disp_offset == 2);
    CHECK(HookEngine::decode_x64_insn(f6_not, sizeof(f6_not)).length == 2);
    CHECK(HookEngine::decode_x64_insn(f7_test, sizeof(f7_test)).length == 7);
    CHECK(HookEngine::decode_x64_insn(f7_neg, sizeof(f7_neg)).length == 3);
    CHECK(HookEngine::decode_x64_insn(call_rel, sizeof(call_rel)).is_rel_branch);
    CHECK(HookEngine::decode_x64_insn(jcc_near, sizeof(jcc_near)).length == 6);
    CHECK(HookEngine::decode_x64_insn(jcc_short, sizeof(jcc_short)).length == 2);
    CHECK(HookEngine::decode_x64_insn(jmp_short, sizeof(jmp_short)).length == 2);
    CHECK(HookEngine::decode_x64_insn(mov_imm64, sizeof(mov_imm64)).length == 10);
    CHECK(HookEngine::decode_x64_insn(invalid64, sizeof(invalid64)).length == 0);
    // compute_stolen_length MUST return 0 on unknown/invalid opcodes rather than splitting!
    CHECK(HookEngine::compute_stolen_length(invalid64, 14) == 0);

    // 2. Verify RIP-relative relocation unit logic (disp32, E8, E9, 0F 8x, short 7x/EB promotion)
    const uint8_t sample_stolen[] = {
        0x8B, 0x05, 0x10, 0x00, 0x00, 0x00, // mov eax, [rip+0x10] -> target = orig + 6 + 0x10 = orig + 0x16
        0x74, 0x03,                         // je +3 (internal -> off 8+3=11)
        0x83, 0xC0, 0x01,                   // add eax, 1 (3B -> off 8..11)
        0xEB, 0x20,                         // jmp short +0x20 -> target = orig + 0x0D + 0x20 = orig + 0x2D
        0xE8, 0x40, 0x00, 0x00, 0x00,       // call +0x40 -> target = orig + 0x12 + 0x40 = orig + 0x52
    };
    const uint64_t orig_base = 0x100000000ull;
    const uint64_t tramp_base = 0x100020000ull;
    std::vector<uint8_t> relocated;
    CHECK(HookEngine::relocate_instructions(orig_base, sample_stolen, sizeof(sample_stolen), tramp_base, relocated));
    // Expected layout:
    //   0..5:   8B 05 <disp32 = (orig_base+0x16) - (tramp_base+6)> (6B)
    //   6..11:  0F 84 <rel32 = +3> (promoted je skipping 3B add eax, 1!) (6B)
    //   12..14: 83 C0 01 (3B)
    //   15..19: E9 <rel32 = (orig_base+0x2D) - (tramp_base+20)> (promoted jmp!) (5B)
    //   20..24: E8 <rel32 = (orig_base+0x52) - (tramp_base+25)> (5B)
    //   25..38: FF 25 00 00 00 00 <u64 (orig_base+18)> (14B)
    CHECK(relocated.size() == 39);
    int32_t d_rip = 0, d_je = 0, d_jmp = 0, d_call = 0;
    std::memcpy(&d_rip, &relocated[2], 4);
    std::memcpy(&d_je, &relocated[8], 4);
    std::memcpy(&d_jmp, &relocated[16], 4);
    std::memcpy(&d_call, &relocated[21], 4);
    CHECK(static_cast<int64_t>(tramp_base + 6) + d_rip == static_cast<int64_t>(orig_base + 0x16));
    CHECK(relocated[6] == 0x0Fu && relocated[7] == 0x84u && d_je == 3);
    CHECK(relocated[15] == 0xE9u && static_cast<int64_t>(tramp_base + 20) + d_jmp == static_cast<int64_t>(orig_base + 0x2D));
    CHECK(relocated[20] == 0xE8u && static_cast<int64_t>(tramp_base + 25) + d_call == static_cast<int64_t>(orig_base + 0x52));

    // 3. Live execution of a hooked function whose prologue contains [rip+disp32] + short branch + call!
#if !defined(_WIN32) && (defined(__x86_64__) || defined(_M_X64))
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    void* exec_page = HookEngine::alloc_exec_page(4096);
    CHECK(exec_page != nullptr);
    auto* mem = static_cast<uint8_t*>(exec_page);
    // Data word at mem + 0x200 = 100
    const int32_t data_val = 100;
    std::memcpy(mem + 0x200, &data_val, 4);
    // Helper at mem + 0x100: eax = edi * 2; ret
    mem[0x100] = 0x8D; mem[0x101] = 0x04; mem[0x102] = 0x3F; // lea eax, [rdi+rdi]
    mem[0x103] = 0xC3;
    // Target function at mem + 0x00:
    //   0:  8B 05 <0x200 - 6>  (mov eax, [rip + data_val])  (6B)
    //   6:  85 FF              (test edi, edi)              (2B)
    //   8:  74 05              (je +5 -> +15)               (2B)
    //   10: E8 <0x100 - 15>    (call helper)                (5B -> 15B stolen!)
    //   15: 03 C7              (add eax, edi)               (2B)
    //   17: C3                 (ret)                        (1B)
    const int32_t disp_data = 0x200 - 6;
    const int32_t disp_call = 0x100 - 15;
    mem[0] = 0x8B; mem[1] = 0x05; std::memcpy(mem + 2, &disp_data, 4);
    mem[6] = 0x85; mem[7] = 0xFF;
    mem[8] = 0x74; mem[9] = 0x05;
    mem[10] = 0xE8; std::memcpy(mem + 11, &disp_call, 4);
    mem[15] = 0x03; mem[16] = 0xC7;
    mem[17] = 0xC3;

    using Fn = int(*)(int);
    auto fn = reinterpret_cast<Fn>(mem);
    CHECK(fn(0) == 100); // skips call helper -> 100 + 0
    CHECK(fn(7) == 21);  // calls helper (14) + 7 = 21

    nm_hook_handle_t h = NM_HOOK_INVALID;
    int pre_seen = 0;
    auto pre_cb = [](nm_hook_context_t* ctx, void* ud) {
        ++(*static_cast<int*>(ud));
        if (ctx->args[0] == 5) ctx->args[0] = 7;
    };
    CHECK(nm_install_inline_chain_hook(reinterpret_cast<uint64_t>(mem), nullptr, NM_HOOK_PHASE_PRE, 0, pre_cb, &pre_seen, &h) == NM_OK);
    CHECK(fn(0) == 100);
    CHECK(fn(5) == 21);
    CHECK(pre_seen == 2);
    CHECK(nm_remove_hook(h) == NM_OK);
    CHECK(fn(5) == 15);
    HookEngine::free_exec_page(exec_page, 4096);
    CHECK(nm_shutdown() == NM_OK);
#elif defined(_WIN32) && (defined(__x86_64__) || defined(_M_X64))
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    void* exec_page = HookEngine::alloc_exec_page(4096);
    CHECK(exec_page != nullptr);
    auto* mem = static_cast<uint8_t*>(exec_page);
    const int32_t data_val = 100;
    std::memcpy(mem + 0x200, &data_val, 4);
    // Helper at mem + 0x100: eax = ecx * 2; ret
    mem[0x100] = 0x8D; mem[0x101] = 0x04; mem[0x102] = 0x09; // lea eax, [rcx+rcx]
    mem[0x103] = 0xC3;
    // Target function (Win64 arg0 = ecx):
    //   0:  8B 05 <0x200 - 6>  (mov eax, [rip + data_val])  (6B)
    //   6:  85 C9              (test ecx, ecx)              (2B)
    //   8:  74 05              (je +5 -> +15)               (2B)
    //   10: E8 <0x100 - 15>    (call helper)                (5B -> 15B stolen!)
    //   15: 03 C1              (add eax, ecx)               (2B)
    //   17: C3                 (ret)                        (1B)
    const int32_t disp_data = 0x200 - 6;
    const int32_t disp_call = 0x100 - 15;
    mem[0] = 0x8B; mem[1] = 0x05; std::memcpy(mem + 2, &disp_data, 4);
    mem[6] = 0x85; mem[7] = 0xC9;
    mem[8] = 0x74; mem[9] = 0x05;
    mem[10] = 0xE8; std::memcpy(mem + 11, &disp_call, 4);
    mem[15] = 0x03; mem[16] = 0xC1;
    mem[17] = 0xC3;

    using Fn = int(NM_CALL*)(int);
    auto fn = reinterpret_cast<Fn>(mem);
    CHECK(fn(0) == 100);
    CHECK(fn(7) == 21);

    nm_hook_handle_t h = NM_HOOK_INVALID;
    int pre_seen = 0;
    auto pre_cb = [](nm_hook_context_t* ctx, void* ud) {
        ++(*static_cast<int*>(ud));
        if (ctx->args[0] == 5) ctx->args[0] = 7;
    };
    CHECK(nm_install_inline_chain_hook(reinterpret_cast<uint64_t>(mem), nullptr, NM_HOOK_PHASE_PRE, 0, pre_cb, &pre_seen, &h) == NM_OK);
    CHECK(fn(0) == 100);
    CHECK(fn(5) == 21);
    CHECK(pre_seen == 2);
    CHECK(nm_remove_hook(h) == NM_OK);
    CHECK(fn(5) == 15);
    HookEngine::free_exec_page(exec_page, 4096);
    CHECK(nm_shutdown() == NM_OK);
#endif

    ++g_tests_passed;
    return 0;
}

namespace {
#if defined(__GNUC__) || defined(__clang__)
#  define NM_NOINLINE __attribute__((noinline))
#else
#  define NM_NOINLINE __declspec(noinline)
#endif

NM_NOINLINE int64_t NM_CALL chain_target_fn(int64_t a, int64_t b, int64_t c, int64_t d, int64_t e, int64_t f, int64_t g, int64_t h) {
    return a + b + c + d + e + f + g + h;
}

NM_NOINLINE double NM_CALL chain_vtable_float_target(int64_t a, double b) {
    return static_cast<double>(a) + b;
}
} // namespace

int test_multimod_pre_post_hook_chains() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. Inline pre/post chain: priority ordering, arg rewrite, return mutation, skip_original, independent unhook
    using Chain8Fn = int64_t(NM_CALL*)(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t);
    volatile Chain8Fn call_target = &chain_target_fn;
    std::vector<int> trace;
    auto pre_low = [](nm_hook_context_t* ctx, void* ud) {
        static_cast<std::vector<int>*>(ud)->push_back(1);
        ctx->args[0] += 10;
    };
    auto pre_high = [](nm_hook_context_t* ctx, void* ud) {
        static_cast<std::vector<int>*>(ud)->push_back(2);
        if (ctx->args[7] == 999) {
            ctx->return_value = 7777;
            ctx->skip_original = 1;
        }
    };
    auto post_one = [](nm_hook_context_t* ctx, void* ud) {
        static_cast<std::vector<int>*>(ud)->push_back(3);
        ctx->return_value += 100;
    };
    auto post_two = [](nm_hook_context_t* ctx, void* ud) {
        static_cast<std::vector<int>*>(ud)->push_back(4);
        ctx->return_value *= 2;
    };

    nm_hook_handle_t h_pre_low = 0, h_pre_high = 0, h_post_1 = 0, h_post_2 = 0;
    const uint64_t target_addr = reinterpret_cast<uint64_t>(&chain_target_fn);
    CHECK(nm_install_inline_chain_hook(target_addr, nullptr, NM_HOOK_PHASE_PRE, 10, pre_high, &trace, &h_pre_high) == NM_OK);
    CHECK(nm_install_inline_chain_hook(target_addr, nullptr, NM_HOOK_PHASE_PRE, -5, pre_low, &trace, &h_pre_low) == NM_OK);
    CHECK(nm_install_inline_chain_hook(target_addr, nullptr, NM_HOOK_PHASE_POST, 1, post_one, &trace, &h_post_1) == NM_OK);
    CHECK(nm_install_inline_chain_hook(target_addr, nullptr, NM_HOOK_PHASE_POST, 2, post_two, &trace, &h_post_2) == NM_OK);

    // Normal call: args[0] += 10 -> sum = (1+10)+2+3+4+5+6+7+8 = 46; post_1 (+100) = 146; post_2 (*2) = 292
    trace.clear();
    CHECK(call_target(1, 2, 3, 4, 5, 6, 7, 8) == 292);
    CHECK((trace == std::vector<int>{1, 2, 3, 4}));

    // Skip original: return = 7777 -> post_1 (+100) = 7877 -> post_2 (*2) = 15754
    trace.clear();
    CHECK(call_target(1, 2, 3, 4, 5, 6, 7, 999) == 15754);
    CHECK((trace == std::vector<int>{1, 2, 3, 4}));

    // Independent unhooking: remove post_one & pre_low; remaining pre_high + post_two stay active!
    CHECK(nm_remove_hook(h_post_1) == NM_OK);
    CHECK(nm_remove_hook(h_pre_low) == NM_OK);
    trace.clear();
    CHECK(call_target(1, 2, 3, 4, 5, 6, 7, 8) == 72); // 36 * 2
    CHECK((trace == std::vector<int>{2, 4}));

    CHECK(nm_remove_hook(h_pre_high) == NM_OK);
    CHECK(nm_remove_hook(h_post_2) == NM_OK);
    CHECK(call_target(1, 2, 3, 4, 5, 6, 7, 8) == 36);

    // 2. Vtable pre/post chain with float return value mutation
    void* vt[2] = {nullptr, reinterpret_cast<void*>(&chain_vtable_float_target)};
    nm_hook_handle_t hv_pre = 0, hv_post = 0;
    auto vt_pre = [](nm_hook_context_t* ctx, void*) {
        ctx->args[0] += 5;
    };
    auto vt_post = [](nm_hook_context_t* ctx, void*) {
        double d = 0.0;
        std::memcpy(&d, &ctx->return_float, sizeof(d));
        d += 0.5;
        std::memcpy(&ctx->return_float, &d, sizeof(d));
    };
    CHECK(nm_install_vtable_chain_hook(vt, 1, NM_HOOK_PHASE_PRE, 0, vt_pre, nullptr, &hv_pre) == NM_OK);
    CHECK(nm_install_vtable_chain_hook(vt, 1, NM_HOOK_PHASE_POST, 0, vt_post, nullptr, &hv_post) == NM_OK);
    using VtFloatFn = double(NM_CALL*)(int64_t, double);
    const double r = reinterpret_cast<VtFloatFn>(vt[1])(10, 2.25);
    CHECK(std::fabs(r - 17.75) < 1e-9);
    CHECK(nm_remove_hook(hv_pre) == NM_OK);
    CHECK(nm_remove_hook(hv_post) == NM_OK);
    CHECK(vt[1] == reinterpret_cast<void*>(&chain_vtable_float_target));

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

namespace {
NM_NOINLINE double NM_CALL mix_8args_double(int64_t a0, float f1, double d2, int64_t a3, float f4, double d5, int64_t a6, int64_t a7) {
    return static_cast<double>(a0 + a3 + a6 + a7) + static_cast<double>(f1) + d2 + static_cast<double>(f4) + d5;
}

NM_NOINLINE int64_t NM_CALL throw_8args(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t) {
    throw nativemods::SimulatedMsvcException("8-arg fault");
}

#if defined(_WIN32)
NM_NOINLINE int64_t NM_CALL raise_seh_8args(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t) {
    // As MSVC raises a throw of the game executable: the fourth parameter is the thrower's image base.
    const ULONG_PTR args[4] = {0x19930520, 0, 0, reinterpret_cast<ULONG_PTR>(GetModuleHandleW(nullptr))};
    RaiseException(NM_MSVC_CXX_EXCEPTION_CODE, 0, 4, args);
    return 0;
}

// A C++ exception another module throws, as CoreCLR does inside itself: its own handlers must see it, not the guard.
int g_foreign_throws_seen = 0;

LONG CALLBACK resume_foreign_throw(PEXCEPTION_POINTERS ep) {
    if (ep->ExceptionRecord->ExceptionCode != NM_MSVC_CXX_EXCEPTION_CODE) return EXCEPTION_CONTINUE_SEARCH;
    ++g_foreign_throws_seen;
    return EXCEPTION_CONTINUE_EXECUTION;
}

NM_NOINLINE int64_t NM_CALL raise_foreign_8args(int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t, int64_t) {
    const ULONG_PTR args[4] = {0x19930520, 0, 0, reinterpret_cast<ULONG_PTR>(GetModuleHandleW(L"kernel32.dll"))};
    RaiseException(NM_MSVC_CXX_EXCEPTION_CODE, 0, 4, args);
    return 42;
}

#if defined(_MSC_VER) || defined(__x86_64__)
volatile bool g_stop_recursion = false; // never set; keeps the compiler from seeing endless recursion

NM_NOINLINE int64_t recurse_until_overflow(volatile uint8_t* prev) {
    volatile uint8_t frame[512];
    frame[0] = static_cast<uint8_t>(prev ? prev[0] + 1 : 0);
    if (g_stop_recursion) return frame[0];
    return recurse_until_overflow(frame) + frame[0];
}

struct OverflowRun {
    nm_status_t         status = NM_OK;
    nm_exception_info_t ex{};
};

// Own thread with a small stack: its guard page is spent by the overflow, and the thread ends right after.
DWORD WINAPI overflow_thread(LPVOID raw) {
    auto* run = static_cast<OverflowRun*>(raw);
    auto overflow = [](void*) -> int64_t { return recurse_until_overflow(nullptr); };
    run->status = nm_call_guarded(overflow, nullptr, nullptr, &run->ex);
    return 0;
}
#endif
#endif
} // namespace

// The wall must report SEH faults with their real code and address, and C++ exceptions with what(), under the
// exception model the DLL ships with (/EHa on MSVC/clang-cl, where a catch(...) would also catch SEH).
int test_exception_wall_seh_faults() {
#if defined(_WIN32) && (defined(_MSC_VER) || defined(__x86_64__))
    nm_exception_info_t ex{};
    auto write_null = [](void*) -> int64_t {
        *static_cast<volatile int*>(nullptr) = 1;
        return 0;
    };
    CHECK(nm_call_guarded(write_null, nullptr, nullptr, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == EXCEPTION_ACCESS_VIOLATION);
    CHECK(ex.exception_address != 0);

    nm_native_call_desc_t nowhere{};
    nowhere.target_address = 0x1234;
    CHECK(nm_call_native_guarded(&nowhere, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == EXCEPTION_ACCESS_VIOLATION);
    CHECK(ex.exception_address == 0x1234);

    auto throw_std = [](void*) -> int64_t { throw std::runtime_error("boom after fault"); };
    CHECK(nm_call_guarded(throw_std, nullptr, nullptr, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == NM_MSVC_CXX_EXCEPTION_CODE);
    CHECK(std::strstr(ex.message, "boom after fault") != nullptr);

    OverflowRun run{};
    HANDLE th = CreateThread(nullptr, 256 * 1024, &overflow_thread, &run, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
    CHECK(th != nullptr);
    CHECK(WaitForSingleObject(th, 30000) == WAIT_OBJECT_0);
    CloseHandle(th);
    CHECK(run.status == NM_ERR_GAME_EXCEPTION);
    CHECK(run.ex.exception_code == EXCEPTION_STACK_OVERFLOW);

    // The managed IRawMemory.TryRead copies with ntdll memmove through this call: a source page released after the
    // caller's (cached) check must fail the call and leave the destination untouched.
    void* page = VirtualAlloc(nullptr, 0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    CHECK(page != nullptr);
    CHECK(VirtualFree(page, 0, MEM_RELEASE) != 0);
    unsigned char dest[16];
    std::memset(dest, 0xAB, sizeof(dest));
    nm_native_call_desc_t copy{};
    copy.target_address = reinterpret_cast<uint64_t>(GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "memmove"));
    CHECK(copy.target_address != 0);
    copy.arg_count = 3;
    copy.args[0] = reinterpret_cast<uint64_t>(dest);
    copy.args[1] = reinterpret_cast<uint64_t>(page);
    copy.args[2] = sizeof(dest);
    CHECK(nm_call_native_guarded(&copy, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == EXCEPTION_ACCESS_VIOLATION);
    for (unsigned char b : dest) CHECK(b == 0xAB);
#endif
    ++g_tests_passed;
    return 0;
}

int test_guarded_8arg_int_float_calls() {
    nm_native_call_desc_t desc{};
    desc.target_address = reinterpret_cast<uint64_t>(&mix_8args_double);
    desc.arg_count = 8;
    desc.float_arg_mask = (1u << 1) | (1u << 2) | (1u << 4) | (1u << 5);
    desc.return_is_float = 1;

    float f1 = 1.5f, f4 = 2.5f;
    double d2 = 3.25, d5 = 4.75;
    uint32_t f1_bits = 0, f4_bits = 0;
    std::memcpy(&f1_bits, &f1, 4);
    std::memcpy(&f4_bits, &f4, 4);

    desc.args[0] = 10;
    desc.args[1] = f1_bits;
    std::memcpy(&desc.args[2], &d2, 8);
    desc.args[3] = 20;
    desc.args[4] = f4_bits;
    std::memcpy(&desc.args[5], &d5, 8);
    desc.args[6] = 30;
    desc.args[7] = 40;

    nm_exception_info_t ex{};
    CHECK(nm_call_native_guarded(&desc, &ex) == NM_OK);
    double out_d = 0.0;
    std::memcpy(&out_d, &desc.out_float_bits, 8);
    CHECK(std::fabs(out_d - 112.0) < 1e-9);

    // Fault isolation on 8-arg call
    nm_native_call_desc_t bad{};
    bad.target_address = reinterpret_cast<uint64_t>(&throw_8args);
    bad.arg_count = 8;
    CHECK(nm_call_native_guarded(&bad, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == NM_MSVC_CXX_EXCEPTION_CODE);

#if defined(_WIN32)
    nm_native_call_desc_t bad_seh{};
    bad_seh.target_address = reinterpret_cast<uint64_t>(&raise_seh_8args);
    bad_seh.arg_count = 8;
    CHECK(nm_call_native_guarded(&bad_seh, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == NM_MSVC_CXX_EXCEPTION_CODE);

    // Last in the vectored chain, after the guard's handler, so it only sees what the guard left alone.
    PVOID after_guard = AddVectoredExceptionHandler(0, &resume_foreign_throw);
    nm_native_call_desc_t foreign{};
    foreign.target_address = reinterpret_cast<uint64_t>(&raise_foreign_8args);
    foreign.arg_count = 8;
    CHECK(nm_call_native_guarded(&foreign, &ex) == NM_OK);
    CHECK(foreign.out_int == 42u);
    CHECK(g_foreign_throws_seen == 1);
    RemoveVectoredExceptionHandler(after_guard);

    // Faults are the guard's wherever they happen, here at an address in no module.
    nm_native_call_desc_t nowhere{};
    nowhere.target_address = 0x1234;
    nowhere.arg_count = 8;
    CHECK(nm_call_native_guarded(&nowhere, &ex) == NM_ERR_GAME_EXCEPTION);
    CHECK(ex.exception_code == EXCEPTION_ACCESS_VIOLATION);
#endif

    ++g_tests_passed;
    return 0;
}

int test_utf16_extensions_nobom_and_overlay_reclaim() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // Verify all 17 ClientTextEncoding extensions (.ffx/.fxgraph -> BOM+CRLF, .sm/.mat/.amd -> NO BOM+CRLF).
    static uint8_t kUtf8Sample[] = {'a', '\n', 'b', '\n'};
    uint64_t tok = 0;
    auto cb = [](const char*, uint8_t** out_data, size_t* out_size, void*) -> nm_status_t {
        *out_data = kUtf8Sample;
        *out_size = sizeof(kUtf8Sample);
        return NM_OK;
    };
    CHECK(nm_register_file_overlay(cb, nullptr, nullptr, &tok) == NM_OK);

    const char* bom_exts[] = {"a.ui", "a.ot", "a.otc", "a.it", "a.itc", "a.ao", "a.aoc",
                              "a.act", "a.epk", "a.ddt", "a.pet", "a.trl", "a.ffx", "a.fxgraph"};
    for (const char* p : bom_exts) {
        uint8_t* data = nullptr;
        size_t sz = 0;
        CHECK(nm_resolve_file_overlay(p, &data, &sz) == NM_OK);
        // 2 (BOM) + 6 code units ("a\r\nb\r\n") * 2 = 14 bytes
        CHECK(sz == 14u && data[0] == 0xFFu && data[1] == 0xFEu && data[2] == 'a' && data[3] == 0x00u);
        CHECK(nm_free_file_overlay_buffer(data) == NM_OK);
    }

    const char* nobom_exts[] = {"a.sm", "a.mat", "a.amd"};
    for (const char* p : nobom_exts) {
        uint8_t* data = nullptr;
        size_t sz = 0;
        CHECK(nm_resolve_file_overlay(p, &data, &sz) == NM_OK);
        // NO BOM: 6 code units ("a\r\nb\r\n") * 2 = 12 bytes, starts directly with 'a', 0x00
        CHECK(sz == 12u && data[0] == 'a' && data[1] == 0x00u && data[2] == '\r' && data[3] == 0x00u);
        CHECK(nm_free_file_overlay_buffer(data) == NM_OK);
    }
    CHECK(nm_unregister_file_overlay(tok) == NM_OK);

    // A pin keeps just its own snapshot alive across publications.
    nativemods::OverlayAndChannels ov;
    uint64_t t1 = 0;
    CHECK(ov.register_file_overlay(cb, nullptr, nullptr, &t1) == NM_OK);
    std::weak_ptr<const nativemods::OverlayIndex> first = ov.acquire_index();
    {
        auto pinned = ov.acquire_index();
        CHECK(static_cast<bool>(pinned));
        for (int i = 0; i < 10; ++i) {
            const char* p = "Data/Test.datc64";
            CHECK(ov.set_file_overlay_known_paths(t1, &p, 1) == NM_OK);
        }
        CHECK(!first.expired());
    }
    CHECK(first.expired());
    {
        auto held = ov.acquire_index();
        ov.clear();
        CHECK(held != nullptr && !held->empty);
    }

    // Clipboard round-trip (mutex-backed stub on Linux, CF_UNICODETEXT on Windows)
    CHECK(nm_clipboard_set_text("LocalExile-0.2.0") == NM_OK);
    size_t clip_len = 0;
    CHECK(nm_clipboard_get_text(nullptr, 0, &clip_len) == NM_OK);
    CHECK(clip_len == std::strlen("LocalExile-0.2.0"));
    char small_buf[4] = {};
    CHECK(nm_clipboard_get_text(small_buf, sizeof(small_buf), &clip_len) == NM_ERR_BUFFER_TOO_SMALL);
    char full_buf[64] = {};
    CHECK(nm_clipboard_get_text(full_buf, sizeof(full_buf), &clip_len) == NM_OK);
    CHECK(std::strcmp(full_buf, "LocalExile-0.2.0") == 0);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

namespace {
nm_hook_handle_t   g_self_inline_handle = NM_HOOK_INVALID;
TestAddFn          g_self_inline_tramp = nullptr;
std::atomic<int>   g_self_inline_hits{0};
nm_status_t        g_self_inline_remove_st = NM_ERR_INVALID_ARG;

int self_removing_inline_detour(int x) {
    g_self_inline_hits.fetch_add(1, std::memory_order_relaxed);
    const nm_hook_handle_t h = g_self_inline_handle;
    g_self_inline_handle = NM_HOOK_INVALID;
    g_self_inline_remove_st = nm_remove_hook(h);
    return g_self_inline_tramp(x) + 100;
}

nm_hook_handle_t   g_self_vt_handle = NM_HOOK_INVALID;
TestAddFn          g_self_vt_orig = nullptr;
std::atomic<int>   g_self_vt_hits{0};
nm_status_t        g_self_vt_remove_st = NM_ERR_INVALID_ARG;

int self_removing_vtable_detour(int x) {
    g_self_vt_hits.fetch_add(1, std::memory_order_relaxed);
    const nm_hook_handle_t h = g_self_vt_handle;
    g_self_vt_handle = NM_HOOK_INVALID;
    g_self_vt_remove_st = nm_remove_hook(h);
    return g_self_vt_orig(x) + 50;
}

NM_NOINLINE int64_t NM_CALL vt_stress_target(int64_t x) {
    return x * 3 + 1;
}
} // namespace

int test_relocate_internal_jump_over_2gb() {
    using nativemods::HookEngine;

    // Stolen bytes containing an internal `je` jumping past a 5B external `jmp` (which
    // expands to 14B when tramp_base is >2GB from orig_base), plus a trailing external `jmp short`.
    const uint8_t stolen[] = {
        0x85, 0xFF,                         // 0:  test edi, edi (2B)
        0x74, 0x05,                         // 2:  je +5 -> orig + 9 (2B, internal!)
        0xE9, 0x40, 0x00, 0x00, 0x00,       // 4:  jmp +0x40 -> orig + 0x49 (5B, external -> 14B)
        0x83, 0xC7, 0x01,                   // 9:  add edi, 1 (3B, internal target!)
        0xEB, 0x20,                         // 12: jmp short +0x20 -> orig + 0x34 (2B, external -> 14B)
    };
    const uint64_t orig_base  = 0x100000000ull;
    const uint64_t tramp_base = 0x300000000ull; // +8GB (> 2GB!)

    std::vector<uint8_t> out;
    CHECK(HookEngine::relocate_instructions(orig_base, stolen, sizeof(stolen), tramp_base, out));
    // Expected layout:
    //   0..1:   85 FF (2B)
    //   2..7:   0F 84 <rel32 = 14> (6B) -> target = tramp_base + 8 + 14 = tramp_base + 22
    //   8..21:  FF 25 00 00 00 00 <orig_base + 0x49> (14B)
    //   22..24: 83 C7 01 (3B)  <-- exact internal target!
    //   25..38: FF 25 00 00 00 00 <orig_base + 0x34> (14B)
    //   39..52: FF 25 00 00 00 00 <orig_base + 14> (14B)
    CHECK(out.size() == 53u);
    CHECK(out[2] == 0x0Fu && out[3] == 0x84u);
    int32_t je_disp = 0;
    std::memcpy(&je_disp, &out[4], 4);
    CHECK(je_disp == 14);
    CHECK(out[22] == 0x83u && out[23] == 0xC7u && out[24] == 0x01u);

    // Also verify internal backward `jmp short` + internal `jrcxz` over >2GB
    const uint8_t stolen_loop[] = {
        0x83, 0xC7, 0x01,                   // 0: add edi, 1 (3B, internal target)
        0xE3, 0x05,                         // 3: jrcxz +5 -> orig + 10 (2B, internal!)
        0xE9, 0x50, 0x00, 0x00, 0x00,       // 5: jmp +0x50 -> external (5B -> 14B)
        0xEB, 0xF4,                         // 10: jmp short -12 -> orig + 0 (2B, internal backward!)
        0x90, 0x90,                         // 12: nop; nop (2B)
    };
    out.clear();
    CHECK(HookEngine::relocate_instructions(orig_base, stolen_loop, sizeof(stolen_loop), tramp_base, out));
    // Expected layout:
    //   0..2:   83 C7 01 (3B)
    //   3..11:  E3 02 EB 05 E9 <rel32 = 14> (9B) -> target = tramp_base + 12 + 14 = tramp_base + 26
    //   12..25: FF 25 ... (14B)
    //   26..30: E9 <rel32 = -31> (5B) -> target = tramp_base + 31 - 31 = tramp_base + 0
    //   31..32: 90 90 (2B)
    //   33..46: FF 25 ... (14B)
    CHECK(out.size() == 47u);
    CHECK(out[3] == 0xE3u && out[7] == 0xE9u);
    int32_t jrcxz_disp = 0;
    std::memcpy(&jrcxz_disp, &out[8], 4);
    CHECK(jrcxz_disp == 14);
    CHECK(out[26] == 0xE9u);
    int32_t back_disp = 0;
    std::memcpy(&back_disp, &out[27], 4);
    CHECK(back_disp == -31);

    ++g_tests_passed;
    return 0;
}

int test_raw_detour_self_removal() {
    using nativemods::HookEngine;
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. Inline raw detour calling nm_remove_hook(self) BEFORE calling out_trampoline
    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    auto* code = static_cast<uint8_t*>(code_page);
    std::memset(code, 0x90, 16);
#if defined(_WIN32)
    // lea eax, [rcx + 10] ; ret
    code[16] = 0x8D; code[17] = 0x41; code[18] = 0x0A; code[19] = 0xC3;
#else
    // lea eax, [rdi + 10] ; ret
    code[16] = 0x8D; code[17] = 0x47; code[18] = 0x0A; code[19] = 0xC3;
#endif
#if defined(_WIN32)
    FlushInstructionCache(GetCurrentProcess(), code_page, 4096);
#else
    __builtin___clear_cache(static_cast<char*>(code_page), static_cast<char*>(code_page) + 4096);
#endif

    auto target_fn = reinterpret_cast<TestAddFn>(code_page);
    CHECK(target_fn(5) == 15);

    g_self_inline_hits.store(0, std::memory_order_relaxed);
    g_self_inline_remove_st = NM_ERR_INVALID_ARG;
    g_self_inline_handle = NM_HOOK_INVALID;
    void* tramp = nullptr;
    CHECK(nm_install_inline_hook_at(
              reinterpret_cast<uint64_t>(code_page),
              "9090909090909090",
              reinterpret_cast<void*>(&self_removing_inline_detour),
              &tramp,
              &g_self_inline_handle) == NM_OK);
    CHECK(tramp != nullptr && g_self_inline_handle != NM_HOOK_INVALID);
    g_self_inline_tramp = reinterpret_cast<TestAddFn>(tramp);

    // Detour removes itself, then invokes next_stub (must NOT UAF/SEGV!)
    CHECK(target_fn(5) == 115);
    CHECK(g_self_inline_remove_st == NM_OK);
    CHECK(g_self_inline_hits.load(std::memory_order_relaxed) == 1);
    // Subsequent call runs restored original directly
    CHECK(target_fn(5) == 15);
    CHECK(g_self_inline_hits.load(std::memory_order_relaxed) == 1);

    HookEngine::free_exec_page(code_page, 4096);

    // 2. Vtable raw detour calling nm_remove_hook(self) BEFORE calling out_original_fn
    void* vtable[2] = {nullptr, reinterpret_cast<void*>(&vtable_orig_fn)};
    g_self_vt_hits.store(0, std::memory_order_relaxed);
    g_self_vt_remove_st = NM_ERR_INVALID_ARG;
    g_self_vt_handle = NM_HOOK_INVALID;
    void* vt_orig = nullptr;
    CHECK(nm_install_vtable_hook(
              vtable,
              1u,
              reinterpret_cast<void*>(&self_removing_vtable_detour),
              &vt_orig,
              &g_self_vt_handle) == NM_OK);
    CHECK(vt_orig != nullptr && g_self_vt_handle != NM_HOOK_INVALID);
    g_self_vt_orig = reinterpret_cast<TestAddFn>(vt_orig);

    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 70);
    CHECK(g_self_vt_remove_st == NM_OK);
    CHECK(g_self_vt_hits.load(std::memory_order_relaxed) == 1);
    CHECK(vtable[1] == reinterpret_cast<void*>(&vtable_orig_fn));
    CHECK(reinterpret_cast<TestAddFn>(vtable[1])(10) == 20);
    CHECK(g_self_vt_hits.load(std::memory_order_relaxed) == 1);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_concurrent_vtable_chain_install_remove_stress() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    void* vt[2] = {nullptr, reinterpret_cast<void*>(&vt_stress_target)};
    using StressFn = int64_t(NM_CALL*)(int64_t);

    std::atomic<bool> stop{false};
    std::atomic<uint64_t> bad_results{0};
    std::atomic<uint64_t> total_calls{0};

    std::vector<std::thread> callers;
    for (int t = 0; t < 3; ++t) {
        callers.emplace_back([&]() {
            while (!stop.load(std::memory_order_acquire)) {
#if defined(__GNUC__) && !defined(_MSC_VER)
                StressFn fn = __atomic_load_n(reinterpret_cast<StressFn*>(&vt[1]), __ATOMIC_ACQUIRE);
#else
                StressFn fn = std::atomic_ref<StressFn>(*reinterpret_cast<StressFn*>(&vt[1])).load(std::memory_order_acquire);
#endif
                const int64_t r = fn(7);
                if (r != 22 && r != 52 && r != 122 && r != 152) {
                    bad_results.fetch_add(1, std::memory_order_relaxed);
                }
                total_calls.fetch_add(1, std::memory_order_relaxed);
            }
        });
    }

    auto pre_cb = [](nm_hook_context_t* ctx, void*) {
        ctx->args[0] += 10;
    };
    auto post_cb = [](nm_hook_context_t* ctx, void*) {
        ctx->return_value += 100;
    };

    for (int iter = 0; iter < 250; ++iter) {
        nm_hook_handle_t h_pre = NM_HOOK_INVALID;
        nm_hook_handle_t h_post = NM_HOOK_INVALID;
        CHECK(nm_install_vtable_chain_hook(vt, 1u, NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &h_pre) == NM_OK);
        CHECK(nm_install_vtable_chain_hook(vt, 1u, NM_HOOK_PHASE_POST, 0, post_cb, nullptr, &h_post) == NM_OK);
        if ((iter % 8) == 0) {
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        } else {
            std::this_thread::yield();
        }
        if ((iter & 1) == 0) {
            CHECK(nm_remove_hook(h_pre) == NM_OK);
            CHECK(nm_remove_hook(h_post) == NM_OK);
        } else {
            CHECK(nm_remove_hook(h_post) == NM_OK);
            CHECK(nm_remove_hook(h_pre) == NM_OK);
        }
    }

    stop.store(true, std::memory_order_release);
    for (auto& th : callers) {
        th.join();
    }

    CHECK(bad_results.load() == 0);
    CHECK(total_calls.load() > 0);
    CHECK(vt[1] == reinterpret_cast<void*>(&vt_stress_target));
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

namespace {
NM_NOINLINE int64_t NM_CALL unwind_chain_target(int64_t x) {
    volatile int64_t a = x * 3 + 7;
    volatile int64_t b = a ^ 0x12345LL;
    if (x < 0) {
        throw std::runtime_error("chain-target-throw");
    }
    return a + b;
}
} // namespace

int test_short_function_and_midinsn_relocate_rejection() {
    using nativemods::HookEngine;
    nativemods::HookEngine engine;

    // 1. Short <14B leaf function followed by int3 + adjacent FuncB must be rejected without touching FuncB
    void* exec_page = HookEngine::alloc_exec_page(4096);
    CHECK(exec_page != nullptr);
    auto* mem = static_cast<uint8_t*>(exec_page);
    std::memset(mem, 0x90, 256);
    // FuncA at +0: mov eax, edi (2B); ret (1B); int3 (1B)
    mem[0] = 0x89; mem[1] = 0xF8; mem[2] = 0xC3;
    mem[3] = 0xCC;
    // FuncB at +4: mov eax, 42 (5B); ret (1B) -> starts well inside 14-byte steal window!
    const uint8_t funcb_orig[6] = {0xB8, 0x2A, 0x00, 0x00, 0x00, 0xC3};
    std::memcpy(mem + 4, funcb_orig, sizeof(funcb_orig));

    CHECK(HookEngine::compute_stolen_length(mem, 14) == 0);
    auto dummy_detour = +[](int x) -> int { return x + 1; };
    void* orig_ptr = nullptr;
    nm_hook_handle_t bad_h = NM_HOOK_INVALID;
    CHECK(engine.install_inline(
              reinterpret_cast<uint64_t>(mem),
              nullptr,
              reinterpret_cast<void*>(dummy_detour),
              &orig_ptr,
              &bad_h) == NM_ERR_INVALID_ARG);
    CHECK(bad_h == NM_HOOK_INVALID);
    CHECK(std::memcmp(mem + 4, funcb_orig, sizeof(funcb_orig)) == 0);
    using LeafFn = int(*)();
    CHECK(reinterpret_cast<LeafFn>(mem + 4)() == 42);

    // 2. Unconditional JMP thunk (<14B) must also be rejected
    const uint8_t jmp_thunk[16] = {0xE9, 0x10, 0x00, 0x00, 0x00, 0xCC, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90};
    CHECK(HookEngine::compute_stolen_length(jmp_thunk, 14) == 0);

    // 3. Conditional branch jumping past an earlier ret allows continuing past ret cleanly
    const uint8_t cond_skip_ret[16] = {
        0x85, 0xFF,                         // test edi, edi (2B -> 2)
        0x75, 0x03,                         // jnz +3 -> off 7 (2B -> 4)
        0xB0, 0x01,                         // mov al, 1 (2B -> 6)
        0xC3,                               // ret (1B -> 7; jnz target == 7 so allowed!)
        0xB8, 0x2A, 0x00, 0x00, 0x00,       // mov eax, 42 (5B -> 12)
        0x90, 0x90, 0x90, 0xC3,             // nops + ret (-> 16)
    };
    CHECK(HookEngine::compute_stolen_length(cond_skip_ret, 14) >= 14);

    // 4. Mid-instruction internal jump in relocate_instructions must return false
    const uint8_t mid_insn_jmp[9] = {
        0xEB, 0x01,                         // jmp +1 -> off 3 (lands INSIDE 48 89 E5 at 2..5!)
        0x48, 0x89, 0xE5,                   // mov rbp, rsp (off 2..5)
        0x48, 0x83, 0xEC, 0x20,             // sub rsp, 0x20 (off 5..9)
    };
    std::vector<uint8_t> relocated;
    CHECK(!HookEngine::relocate_instructions(0x100000000ull, mid_insn_jmp, sizeof(mid_insn_jmp), 0x100020000ull, relocated));

    HookEngine::free_exec_page(exec_page, 4096);
    ++g_tests_passed;
    return 0;
}

int test_chained_hook_exception_unwind_and_active_calls() {
    nativemods::HookEngine engine;
    const uint64_t target_u64 = reinterpret_cast<uint64_t>(&unwind_chain_target);

    // Check inline chain unwind when target, PRE, and POST callbacks throw C++ exceptions
    auto pre_cb = [](nm_hook_context_t* ctx, void*) {
        if (ctx->args[0] == 111) {
            throw std::runtime_error("pre-throw");
        }
        if (ctx->args[0] == 222) {
            ctx->args[0] = static_cast<uint64_t>(-1LL); // causes target to throw
        }
    };
    auto post_cb = [](nm_hook_context_t* ctx, void*) {
        if (ctx->args[0] == 333) {
            throw std::runtime_error("post-throw");
        }
        ctx->return_value += 1;
    };

    nm_hook_handle_t h_pre = NM_HOOK_INVALID;
    nm_hook_handle_t h_post = NM_HOOK_INVALID;
    CHECK(engine.install_inline_chain(target_u64, nullptr, NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &h_pre) == NM_OK);
    CHECK(engine.install_inline_chain(target_u64, nullptr, NM_HOOK_PHASE_POST, 0, post_cb, nullptr, &h_post) == NM_OK);

    // Normal execution
    const int64_t ok_res = unwind_chain_target(5);
    CHECK(ok_res != 0);
    CHECK(engine.chain_active_calls(NM_HOOK_INLINE_DETOUR, target_u64) == 0u);

    // 1. Exception in PRE callback
    bool caught_pre = false;
    try {
        (void)unwind_chain_target(111);
    } catch (const std::runtime_error& e) {
        caught_pre = (std::string(e.what()) == "pre-throw");
    }
    CHECK(caught_pre);
    CHECK(engine.chain_active_calls(NM_HOOK_INLINE_DETOUR, target_u64) == 0u);

    // 2. Exception in original_callable target
    bool caught_target = false;
    try {
        (void)unwind_chain_target(222);
    } catch (const std::runtime_error& e) {
        caught_target = (std::string(e.what()) == "chain-target-throw");
    }
    CHECK(caught_target);
    CHECK(engine.chain_active_calls(NM_HOOK_INLINE_DETOUR, target_u64) == 0u);

    // 3. Exception in POST callback
    bool caught_post = false;
    try {
        (void)unwind_chain_target(333);
    } catch (const std::runtime_error& e) {
        caught_post = (std::string(e.what()) == "post-throw");
    }
    CHECK(caught_post);
    CHECK(engine.chain_active_calls(NM_HOOK_INLINE_DETOUR, target_u64) == 0u);

    // 4. Clean retirement after exception unwind (no leaked active_calls)
    CHECK(engine.remove(h_pre) == NM_OK);
    CHECK(engine.remove(h_post) == NM_OK);
    engine.sweep_retired_now();
    CHECK(engine.retired_chain_count() == 0u);

    // 5. Same check for vtable chain
    void* vt[2] = {nullptr, reinterpret_cast<void*>(&unwind_chain_target)};
    nm_hook_handle_t hv = NM_HOOK_INVALID;
    CHECK(engine.install_vtable_chain(vt, 1u, NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &hv) == NM_OK);
    bool caught_vt = false;
    try {
        using Fn = int64_t(NM_CALL*)(int64_t);
        (void)reinterpret_cast<Fn>(vt[1])(222);
    } catch (const std::runtime_error& e) {
        caught_vt = (std::string(e.what()) == "chain-target-throw");
    }
    CHECK(caught_vt);
    CHECK(engine.chain_active_calls(NM_HOOK_VTABLE_SLOT, reinterpret_cast<uint64_t>(&vt[1])) == 0u);
    CHECK(engine.remove(hv) == NM_OK);
    engine.sweep_retired_now();
    CHECK(engine.retired_chain_count() == 0u);

    ++g_tests_passed;
    return 0;
}

int test_poe_bom_stripping_and_net_bounds() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. BOM handling for .sm/.mat/.amd (strip BOM) and .ui/.ot (ensure FF FE BOM + CRLF)
    struct SampleCase {
        const char* path;
        std::vector<uint8_t> input;
        std::vector<uint8_t> expected;
    };
    const std::vector<SampleCase> cases = {
        // UTF-16LE BOM supplied for .sm -> BOM stripped, LF -> CRLF
        {"mods/test/a.sm", {0xFF, 0xFE, 'a', 0x00, '\n', 0x00, 'b', 0x00}, {'a', 0x00, '\r', 0x00, '\n', 0x00, 'b', 0x00}},
        // UTF-16BE BOM supplied for .mat -> transcoded to LE without BOM + CRLF
        {"mods/test/a.mat", {0xFE, 0xFF, 0x00, 'a', 0x00, '\n', 0x00, 'b'}, {'a', 0x00, '\r', 0x00, '\n', 0x00, 'b', 0x00}},
        // UTF-8 BOM supplied for .amd -> BOM stripped, transcoded to LE without BOM + CRLF
        {"mods/test/a.amd", {0xEF, 0xBB, 0xBF, 'a', '\n', 'b'}, {'a', 0x00, '\r', 0x00, '\n', 0x00, 'b', 0x00}},
        // BOM-less UTF-16LE supplied for .ui -> gets FF FE BOM + CRLF
        {"mods/test/a.ui", {'a', 0x00, '\n', 0x00, 'b', 0x00}, {0xFF, 0xFE, 'a', 0x00, '\r', 0x00, '\n', 0x00, 'b', 0x00}},
        // UTF-16BE supplied for .ot -> transcoded to UTF-16LE WITH FF FE BOM + CRLF
        {"mods/test/a.ot", {0xFE, 0xFF, 0x00, 'a', 0x00, '\n', 0x00, 'b'}, {0xFF, 0xFE, 'a', 0x00, '\r', 0x00, '\n', 0x00, 'b', 0x00}},
    };

    for (const auto& sc : cases) {
        uint64_t tok = 0;
        const auto* vec_ptr = &sc.input;
        auto cb = [](const char*, uint8_t** out_data, size_t* out_size, void* ud) -> nm_status_t {
            const auto* v = static_cast<const std::vector<uint8_t>*>(ud);
            *out_data = const_cast<uint8_t*>(v->data());
            *out_size = v->size();
            return NM_OK;
        };
        CHECK(nm_register_file_overlay(cb, nullptr, const_cast<std::vector<uint8_t>*>(vec_ptr), &tok) == NM_OK);
        uint8_t* resolved = nullptr;
        size_t resolved_len = 0;
        CHECK(nm_resolve_file_overlay(sc.path, &resolved, &resolved_len) == NM_OK);
        CHECK(resolved_len == sc.expected.size());
        CHECK(std::memcmp(resolved, sc.expected.data(), resolved_len) == 0);
        CHECK(nm_free_file_overlay_buffer(resolved) == NM_OK);
        CHECK(nm_unregister_file_overlay(tok) == NM_OK);
    }

    // 2. Opcode handler group min_opcode < 0x02FC rejected
    uint64_t grp_tok = 0;
    auto raw_cb = [](uint16_t, void*, const uint8_t*, uint32_t, void*) -> int { return 0; };
    CHECK(nm_register_opcode_handler_group(0x02FBu, 0x02FEu, raw_cb, nullptr, &grp_tok) == NM_ERR_INVALID_ARG);
    CHECK(nm_register_opcode_handler_group(0x0000u, 0x02FCu, raw_cb, nullptr, &grp_tok) == NM_ERR_INVALID_ARG);
    CHECK(nm_register_opcode_handler_group(0x02FCu, 0x02FFu, raw_cb, nullptr, &grp_tok) == NM_OK);
    CHECK(nm_unregister_opcode_handler_group(grp_tok) == NM_OK);

    // 3. nm_send_raw_packet length bounds (0 / nullptr -> NM_ERR_INVALID_ARG, > 65536 -> NM_ERR_PAYLOAD_TOO_LARGE)
    uint8_t sample_pkt[4] = {1, 2, 3, 4};
    CHECK(nm_send_raw_packet(0x02FCu, sample_pkt, 0u) == NM_ERR_INVALID_ARG);
    CHECK(nm_send_raw_packet(0x02FCu, nullptr, 4u) == NM_ERR_INVALID_ARG);
    std::vector<uint8_t> oversized(65537u, 0xAAu);
    CHECK(nm_send_raw_packet(0x02FCu, oversized.data(), static_cast<uint32_t>(oversized.size())) == NM_ERR_PAYLOAD_TOO_LARGE);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_live_ui_vtable_mismatch_guards() {
#if defined(_WIN32)
    nativemods::HookEngine hooks;
    nativemods::GameAllocator alloc;
    nativemods::OverlayAndChannels ov;
    nativemods::LiveEngineHooks live;
    live.install_live_hooks(NM_BUILD_3_29_3D_328228, 0x140000000ull, hooks, alloc, ov);

    struct alignas(16) FakeControl {
        void**  vtbl;
        uint8_t body[2048];
    };
    void* dummy_vtable[160]{};
    FakeControl fake{};
    fake.vtbl = dummy_vtable;
    std::memset(fake.body, 0, sizeof(fake.body));

    char buf[64]{};
    size_t out_len = 0;
    int32_t checked = 0;
    uint64_t tok = 0;
    auto dummy_cb = [](void*, void*) {};

    CHECK(live.ui_textbox_get_text(&fake, buf, sizeof(buf), &out_len) == NM_ERR_INVALID_ARG);
    CHECK(live.ui_textbox_set_text(&fake, "hello") == NM_ERR_INVALID_ARG);
    CHECK(live.ui_textbox_subscribe_changed(&fake, dummy_cb, nullptr, &tok) == NM_ERR_INVALID_ARG);
    CHECK(live.ui_textbox_subscribe_submitted(&fake, dummy_cb, nullptr, &tok) == NM_ERR_INVALID_ARG);
    CHECK(live.ui_checkbox_get_checked(&fake, &checked) == NM_ERR_INVALID_ARG);
    CHECK(live.ui_checkbox_set_checked(&fake, 1) == NM_ERR_INVALID_ARG);
    CHECK(live.ui_checkbox_subscribe_changed(&fake, dummy_cb, nullptr, &tok) == NM_ERR_INVALID_ARG);

    live.reset(&hooks);
#endif
    ++g_tests_passed;
    return 0;
}

int test_phase1_prologues_hookengine_safety() {
    // Verify HookEngine::compute_stolen_length >= 14 on all 11 Phase 1 live 3.29.3d hook prologues.
    const char* kPhase1Hooks[] = {
        "frame.state_stack_on_wndmsg",
        "ui.ingame_ui_init",
        "frame.ingame_state_leave",
        "ui.league_overlay_fill",
        "frame.create_char_enter",
        "frame.create_char_leave",
        "ui.tab_container_select",
        "ui.map_stash_select_group",
        "ui.map_stash_select_key",
        "network.login_write_create_char_0x12",
        "frame.create_char_result_handler",
    };

    auto hex_nibble = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };

    for (const char* name : kPhase1Hooks) {
        const nativemods::EmbeddedSymbol* sym = nativemods::find_symbol(NM_BUILD_3_29_3D_328228, name);
        CHECK(sym != nullptr && sym->expected_bytes_hex != nullptr);
        const size_t hex_len = std::strlen(sym->expected_bytes_hex);
        CHECK(hex_len == 32u); // 16 verified bytes
        uint8_t buf[32];
        std::memset(buf, 0x90, sizeof(buf));
        for (size_t i = 0; i < 16u; ++i) {
            const int hi = hex_nibble(sym->expected_bytes_hex[i * 2]);
            const int lo = hex_nibble(sym->expected_bytes_hex[i * 2 + 1]);
            CHECK(hi >= 0 && lo >= 0);
            buf[i] = static_cast<uint8_t>((hi << 4) | lo);
        }
        const size_t stolen = nativemods::HookEngine::compute_stolen_length(buf, 14);
        CHECK(stolen >= 14u && stolen <= 16u);
    }

    ++g_tests_passed;
    return 0;
}

int test_phase1_input_screens_hover_and_pregame_callbacks() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. Input interception & suppression (Ctrl+Shift+RMB suppressed; plain RMB passes through; exceptions isolated)
    struct InputCapture {
        int      calls = 0;
        uint32_t last_mods = 0;
        uint8_t  last_text_focused = 0;
    } icap{};

    auto input_cb = [](const nm_input_event_t* ev, void* ud) -> int32_t {
        auto* c = static_cast<InputCapture*>(ud);
        ++c->calls;
        c->last_mods = ev->modifiers;
        c->last_text_focused = ev->is_text_input_focused;
        if (ev->virtual_key == 0xFFu) {
            throw std::runtime_error("faulty input handler");
        }
        if (ev->kind == NM_INPUT_MOUSE_DOWN &&
            ev->mouse_button == NM_MOUSE_RIGHT &&
            (ev->modifiers & (NM_MOD_CTRL | NM_MOD_SHIFT)) == (NM_MOD_CTRL | NM_MOD_SHIFT)) {
            return 1; // suppress before InGameState / UIManager / InventoryGrid
        }
        return 0;
    };

    CHECK(nm_input_set_callback(input_cb, &icap) == NM_OK);

    nm_input_event_t ev{};
    ev.struct_size = sizeof(ev);
    ev.win32_msg = 0x0204u; // WM_RBUTTONDOWN
    ev.kind = NM_INPUT_MOUSE_DOWN;
    ev.mouse_button = NM_MOUSE_RIGHT;
    ev.modifiers = NM_MOD_CTRL | NM_MOD_SHIFT;
    ev.mouse_x = 640;
    ev.mouse_y = 360;
    ev.is_text_input_focused = 0;
    CHECK(nm_dispatch_input_event(&ev) == 1);
    CHECK(icap.calls == 1 && icap.last_mods == (NM_MOD_CTRL | NM_MOD_SHIFT));

    ev.modifiers = NM_MOD_NONE;
    ev.is_text_input_focused = 1;
    CHECK(nm_dispatch_input_event(&ev) == 0);
    CHECK(icap.calls == 2 && icap.last_text_focused == 1);

    // Throwing callback must be isolated and return 0 (never suppress or crash)
    ev.virtual_key = 0xFFu;
    CHECK(nm_dispatch_input_event(&ev) == 0);
    CHECK(icap.calls == 3);

    CHECK(nm_input_set_callback(nullptr, nullptr) == NM_OK);
    ev.modifiers = NM_MOD_CTRL | NM_MOD_SHIFT;
    ev.virtual_key = 0;
    CHECK(nm_dispatch_input_event(&ev) == 0);
    CHECK(icap.calls == 3);

    // 2. Pre-Game S78 rewrite (CharacterCreating) & result callback (CharacterCreated)
    struct PreGameCapture {
        std::string creating_name;
        std::string creating_league;
        std::string creating_state;
        std::string created_name;
        std::string created_league;
        uint16_t    created_result = 0xFFFFu;
        bool        skip_campaign = true;
    } pgcap{};

    auto creating_cb = [](const char* name, const char* league, const char* start_state,
                          char* out_buf, size_t out_cap, void* ud) -> int32_t {
        auto* c = static_cast<PreGameCapture*>(ud);
        c->creating_name = name;
        c->creating_league = league;
        c->creating_state = start_state;
        if (std::strcmp(name, "ThrowExile") == 0) {
            throw std::runtime_error("faulty pregame callback");
        }
        if (!c->skip_campaign) return 0;
        const std::string rewritten = std::string(start_state) + "|nm:skip_campaign=1";
        if (rewritten.size() + 1 > out_cap) return 0;
        std::memcpy(out_buf, rewritten.c_str(), rewritten.size() + 1);
        return 1;
    };
    auto created_cb = [](const char* name, const char* league, uint16_t result_code, void* ud) {
        auto* c = static_cast<PreGameCapture*>(ud);
        c->created_name = name;
        c->created_league = league;
        c->created_result = result_code;
    };

    CHECK(nm_pregame_set_callbacks(creating_cb, created_cb, &pgcap) == NM_OK);

    char out_s78[256] = {};
    CHECK(nm_dispatch_pregame_creating("RangerTest", "Standard", "DexDefault", out_s78, sizeof(out_s78)) == 1);
    CHECK(pgcap.creating_name == "RangerTest" && pgcap.creating_league == "Standard" && pgcap.creating_state == "DexDefault");
    CHECK(std::strcmp(out_s78, "DexDefault|nm:skip_campaign=1") == 0);

    pgcap.skip_campaign = false;
    std::memset(out_s78, 0xCC, sizeof(out_s78));
    CHECK(nm_dispatch_pregame_creating("RangerTest", "Standard", "DexDefault", out_s78, sizeof(out_s78)) == 0);
    CHECK(out_s78[0] == '\0');

    // Exception isolation
    pgcap.skip_campaign = true;
    CHECK(nm_dispatch_pregame_creating("ThrowExile", "Standard", "DexDefault", out_s78, sizeof(out_s78)) == 0);
    CHECK(out_s78[0] == '\0');

    nm_dispatch_pregame_created("RangerTest", "Standard", 0u);
    CHECK(pgcap.created_name == "RangerTest" && pgcap.created_league == "Standard" && pgcap.created_result == 0u);
    nm_dispatch_pregame_created("RangerTest", "Standard", 3u);
    CHECK(pgcap.created_result == 3u);

    // 3. Screen lifecycle callback
    struct ScreenEvtCapture {
        int      count = 0;
        int32_t  last_kind = 0;
        void*    last_handle = nullptr;
        uint64_t last_param = 0;
    } scap{};
    auto screen_cb = [](int32_t kind, void* handle, uint64_t param0, void* ud) {
        auto* c = static_cast<ScreenEvtCapture*>(ud);
        ++c->count;
        c->last_kind = kind;
        c->last_handle = handle;
        c->last_param = param0;
    };
    CHECK(nm_screens_set_callback(screen_cb, &scap) == NM_OK);
    void* fake_overlay = reinterpret_cast<void*>(0x12345678ull);
    nm_dispatch_screen_event(NM_SCREEN_EVT_LEAGUE_OVERLAY_FILLED, fake_overlay, 2ull);
    CHECK(scap.count == 1 && scap.last_kind == NM_SCREEN_EVT_LEAGUE_OVERLAY_FILLED &&
          scap.last_handle == fake_overlay && scap.last_param == 2ull);

    // 4. Null-arg validation & synthetic defaults for screens/hover/input/ui traversal APIs
    nm_screens_state_t sstate{};
    CHECK(nm_screens_get_state(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_screens_get_state(&sstate) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(sstate.struct_size == sizeof(nm_screens_state_t));
    CHECK(sstate.screen == NM_SCREEN_UNKNOWN && sstate.active_stash_tab_index == -1 && sstate.stash_mode == 0xFFFFFFFFu);
    nm_screens_extra_t extra{0u, 0xffu, fake_overlay};
    CHECK(nm_screens_get_state_ex(nullptr, &extra) == NM_ERR_INVALID_ARG);
    CHECK(nm_screens_get_state_ex(&sstate, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_screens_get_state_ex(&sstate, &extra) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(extra.struct_size == sizeof(extra) && !extra.mercenary_encounter && !extra.active_stash_tab_flags);
    for (const auto build : {NM_BUILD_3_29_3C_327984, NM_BUILD_3_29_3C_328126, NM_BUILD_3_29_3D_328228}) {
        const auto* panel = nativemods::find_offset(build, "ui.ingame_ui.mercenary_encounter");
        const auto* flags = nativemods::find_offset(build, "ui.stash_tab_info.flags");
        CHECK(panel && panel->offset == 0xa10u);
        CHECK(flags && flags->offset == 0x3du);
    }

    nm_hover_state_t hstate{};
    CHECK(nm_hover_get_state(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_hover_get_state(&hstate) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(hstate.struct_size == sizeof(nm_hover_state_t));
    CHECK(hstate.cursor_mode == NM_CURSOR_EMPTY && hstate.hovered_item.present == 0 && hstate.hovered_item.grid_x == -1);

    int32_t focused = 99;
    CHECK(nm_input_is_text_focused(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_input_is_text_focused(&focused) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(focused == 0);

    uint8_t dummy[64] = {};
    void* out_ptr = nullptr;
    uint32_t out_u32 = 0;
    uint64_t out_u64 = 0;
    uint16_t out_u16 = 0;
    int32_t out_i32 = 0;
    size_t out_sz = 0;
    char id_buf[32] = {};
    CHECK(nm_ui_get_active_root(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_active_root(&out_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_child_count(nullptr, &out_u32) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_child_count(dummy, &out_u32) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_child_at(nullptr, 0, &out_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_child_at(dummy, 0, &out_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_vtable(nullptr, &out_u64) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_vtable(dummy, &out_u64) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_control_tag(nullptr, &out_u16) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_control_tag(dummy, &out_u16) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_control_id(nullptr, id_buf, sizeof(id_buf), &out_sz) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_control_id(dummy, id_buf, sizeof(id_buf), &out_sz) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_get_control_parent(nullptr, &out_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_get_control_parent(dummy, &out_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_is_visible(nullptr, &out_i32) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_is_visible(dummy, &out_i32) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_width(nullptr, 100.0f) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_width(dummy, 100.0f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_height(nullptr, 40.0f) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_height(dummy, 40.0f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_create_checkbox_child(nullptr, "Skip", &out_ptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_checkbox_child(dummy, "Skip", &out_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_create_stack_layout(dummy, 1, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_stack_layout(dummy, 1, &out_ptr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_layout_update(nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_layout_update(dummy) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_anchor(nullptr, 3, 16.0f, 0, 20.0f) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_anchor(dummy, 3, 16.0f, 0, 20.0f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    // 5. Win32 in-memory stock UI control traversal unit test (runs under Wine / Windows)
#if defined(_WIN32)
    {
        nativemods::HookEngine hooks;
        nativemods::Phase1Services p1;
        p1.install_live_hooks(NM_BUILD_3_29_3D_328228, 0x140000000ull, hooks);

        struct alignas(16) FakeCtrl {
            uint8_t bytes[0x300];
        };
        FakeCtrl parent{};
        FakeCtrl child0{};
        FakeCtrl child1{};
        std::memset(&parent, 0, sizeof(parent));
        std::memset(&child0, 0, sizeof(child0));
        std::memset(&child1, 0, sizeof(child1));

        void* children_arr[2] = {&child0, &child1};
        void* const* begin_ptr = children_arr;
        void* const* end_ptr = children_arr + 2;
        std::memcpy(parent.bytes + 0xC0u, &begin_ptr, sizeof(begin_ptr));
        std::memcpy(parent.bytes + 0xC8u, &end_ptr, sizeof(end_ptr));

        const uint64_t fake_vt = 0x1431eccb0ull;
        const uint16_t fake_tag = NM_TAG_LEAGUE_CARD;
        void* parent_ptr = &parent;
        std::memcpy(child0.bytes + 0x00u, &fake_vt, sizeof(fake_vt));
        std::memcpy(child0.bytes + 0x1D8u, &fake_tag, sizeof(fake_tag));
        std::memcpy(child0.bytes + 0x1E0u, &parent_ptr, sizeof(parent_ptr));

        // Write SSO MSVC std::wstring "card0" at child0 + 0x1B8
        const wchar_t sso_id[] = L"card0";
        const uint64_t sso_len = 5;
        const uint64_t sso_cap = 7;
        std::memcpy(child0.bytes + 0x1B8u, sso_id, sizeof(sso_id));
        std::memcpy(child0.bytes + 0x1B8u + 16u, &sso_len, sizeof(sso_len));
        std::memcpy(child0.bytes + 0x1B8u + 24u, &sso_cap, sizeof(sso_cap));

        uint32_t cnt = 0;
        CHECK(p1.ui_get_child_count(&parent, &cnt) == NM_OK && cnt == 2u);
        void* c0 = nullptr;
        void* c1 = nullptr;
        CHECK(p1.ui_get_child_at(&parent, 0, &c0) == NM_OK && c0 == &child0);
        CHECK(p1.ui_get_child_at(&parent, 1, &c1) == NM_OK && c1 == &child1);
        CHECK(p1.ui_get_child_at(&parent, 2, &c0) == NM_ERR_INVALID_ARG);

        uint64_t vt = 0;
        uint16_t tag = 0;
        void* par = nullptr;
        CHECK(p1.ui_get_vtable(&child0, &vt) == NM_OK && vt == fake_vt);
        CHECK(p1.ui_get_control_tag(&child0, &tag) == NM_OK && tag == NM_TAG_LEAGUE_CARD);
        CHECK(p1.ui_get_control_parent(&child0, &par) == NM_OK && par == &parent);

        char id_out[32] = {};
        size_t id_len = 0;
        CHECK(p1.ui_get_control_id(&child0, id_out, sizeof(id_out), &id_len) == NM_OK);
        CHECK(id_len == 5u && std::strcmp(id_out, "card0") == 0);

        p1.reset(&hooks);
    }
#endif

    // 6. Verify 3.29.3d BaseStatic+0x68 inline RowRef<BaseItemTypes> & MapStashPage+0x550 selected_group layouts (#23)
    {
        struct FakeItemClassRow {
            const wchar_t* class_id;
        } item_class_row{L"Currency"};

        struct FakeBaseItemTypesRow {
            const wchar_t* id;               // +0x00: BaseItemTypes.Id
            void*          item_classes_row; // +0x08: ItemClassesRow*
            void*          item_classes_dat; // +0x10: ItemClassesDat*
        } base_row{
            L"Metadata/Items/Currency/CurrencyRerollRare",
            &item_class_row,
            reinterpret_cast<void*>(0xDEAD0001ull),
        };

        alignas(16) uint8_t fake_base_static[0x98] = {};
        void* base_row_ptr = &base_row;
        void* base_dat_ptr = reinterpret_cast<void*>(0xDEAD0002ull);
        std::memcpy(fake_base_static + 0x68u, &base_row_ptr, sizeof(base_row_ptr));
        std::memcpy(fake_base_static + 0x70u, &base_dat_ptr, sizeof(base_dat_ptr));

        const wchar_t* extracted_meta = nullptr;
        const void* extracted_cls_ref = nullptr;
        CHECK(nativemods::Phase1Services::extract_base_item_type_row(
                  fake_base_static, 0x68u, &extracted_meta, &extracted_cls_ref));
        // Must read BaseItemTypes.Id (NOT ItemClasses.Id) and point to BaseItemTypesRow+0x08!
        CHECK(extracted_meta == base_row.id);
        CHECK(std::wcscmp(extracted_meta, L"Metadata/Items/Currency/CurrencyRerollRare") == 0);
        CHECK(extracted_cls_ref == reinterpret_cast<const uint8_t*>(&base_row) + 0x08u);

        // MapStashPage+0x550 std::optional<std::variant<RowRef0, RowRef1, RowRef2>>
        alignas(16) uint8_t fake_map_page[0x600] = {};
        // Empty optional (has_value == 0) -> -1
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == -1);

        struct FakeMapKeyRow {
            const wchar_t* id;
        } map_t1{L"Metadata/Items/Maps/MapKeyTier1"},
          map_t16{L"Metadata/Items/Maps/MapKeyTier16"},
          map_t17{L"Metadata/Items/Maps/MapKeyTier17"},
          map_special{L"Metadata/Items/Maps/MapKeyUnique"};

        auto set_selected_group = [&](const void* row, int8_t var_idx, uint8_t has_val) {
            std::memset(fake_map_page + 0x550u, 0, 0x20u);
            std::memcpy(fake_map_page + 0x550u, &row, sizeof(row));
            std::memcpy(fake_map_page + 0x560u, &var_idx, sizeof(var_idx));
            std::memcpy(fake_map_page + 0x568u, &has_val, sizeof(has_val));
        };

        set_selected_group(&map_t1, 0, 1);
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == 1);
        set_selected_group(&map_t16, 0, 1);
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == 16);
        set_selected_group(&map_t17, 0, 1);
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == 17);
        // Special group (variant_index != 0) or non-tier ID -> -1
        set_selected_group(&map_t16, 1, 1);
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == -1);
        set_selected_group(&map_special, 0, 1);
        CHECK(nativemods::Phase1Services::read_map_stash_selected_tier(fake_map_page, 0x550u) == -1);

        CHECK(nativemods::Phase1Services::parse_map_key_tier("Metadata/Items/Maps/MapKeyTier14") == 14);
        CHECK(nativemods::Phase1Services::parse_map_key_tier("Metadata/Items/Maps/MapKeyTier0") == -1);
        CHECK(nativemods::Phase1Services::parse_map_key_tier("Metadata/Items/Maps/MapKeyTier16_extra") == -1);
        CHECK(nativemods::Phase1Services::parse_map_key_tier(nullptr) == -1);
    }

    // 7. Shutdown clears all Phase 1 callbacks cleanly
    CHECK(nm_shutdown() == NM_OK);
    CHECK(nm_dispatch_input_event(&ev) == 0);
    CHECK(nm_dispatch_pregame_creating("A", "B", "C", out_s78, sizeof(out_s78)) == 0);

    ++g_tests_passed;
    return 0;
}

int test_phase2_prologues_hookengine_safety() {
    const char* kPhase2Hooks[] = {
        "world.client_world_init_area",
        "frame.area_loading_enter",
        "frame.area_loading_leave",
        "frame.ingame_on_instance_details",
        "world.entity_mgr_insert",
        "world.entity_mgr_remove",
        "world.entity_mark_for_removal",
        "items.filter_match",
        "items.filter_poll_load",
        "items.filter_select_apply",
        "items.filter_notify_loaded",
        "items.filter_style_dtor_custom_sounds",
        "items.world_item_eval_filter",
        "items.world_item_is_visible",
        "ui.world_item_label_update",
        "world.camera_ctrl_update",
        "world.camera_ctrl_mouse_wheel",
        "world.camera_world_to_screen",
    };

    auto hex_nibble = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };

    for (const char* name : kPhase2Hooks) {
        const nativemods::EmbeddedSymbol* sym = nativemods::find_symbol(NM_BUILD_3_29_3D_328228, name);
        CHECK(sym != nullptr && sym->expected_bytes_hex != nullptr);
        CHECK(std::strlen(sym->expected_bytes_hex) == 32u);
        uint8_t buf[32];
        std::memset(buf, 0x90, sizeof(buf));
        for (size_t i = 0; i < 16u; ++i) {
            const int hi = hex_nibble(sym->expected_bytes_hex[i * 2]);
            const int lo = hex_nibble(sym->expected_bytes_hex[i * 2 + 1]);
            CHECK(hi >= 0 && lo >= 0);
            buf[i] = static_cast<uint8_t>((hi << 4) | lo);
        }
        const size_t stolen = nativemods::HookEngine::compute_stolen_length(buf, 14);
        CHECK(stolen >= 14u && stolen <= 24u);
    }

    ++g_tests_passed;
    return 0;
}

int test_phase2_world_rbtree_stats_area_filter_camera() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. World EntityManager MSVC std::map<uint32_t, Entity*> RB-tree traversal & lookup
    {
        struct FakeRbNode {
            FakeRbNode* left;      // +0x00
            FakeRbNode* parent;    // +0x08 (root in header sentinel)
            FakeRbNode* right;     // +0x10
            uint8_t     color;     // +0x18
            uint8_t     is_nil;    // +0x19
            uint8_t     pad[6];    // +0x1a..0x1f
            uint32_t    entity_id; // +0x20
            uint32_t    pad2;      // +0x24
            void*       entity;    // +0x28
        };
        static_assert(sizeof(FakeRbNode) == 0x30u);

        int e10 = 10, e20 = 20, e30 = 30, e40 = 40, e50 = 50;
        FakeRbNode head{};
        FakeRbNode n10{}, n20{}, n30{}, n40{}, n50{};
        head.left = &n10;
        head.parent = &n30; // root
        head.right = &n50;
        head.color = 1;
        head.is_nil = 1;

        auto init_node = [&](FakeRbNode& n, FakeRbNode* l, FakeRbNode* p, FakeRbNode* r, uint32_t id, void* ent) {
            n.left = l ? l : &head;
            n.parent = p ? p : &head;
            n.right = r ? r : &head;
            n.color = 0;
            n.is_nil = 0;
            n.entity_id = id;
            n.entity = ent;
        };
        init_node(n30, &n20, &head, &n40, 30u, &e30);
        init_node(n20, &n10, &n30, &head, 20u, &e20);
        init_node(n10, &head, &n20, &head, 10u, &e10);
        init_node(n40, &head, &n30, &n50, 40u, &e40);
        init_node(n50, &head, &n40, &head, 50u, &e50);

        std::vector<void*> collected;
        const size_t visited = nativemods::Phase2Services::traverse_rb_tree_entities(&head, collected);
        CHECK(visited == 5u && collected.size() == 5u);
        CHECK(nativemods::Phase2Services::find_entity_in_rb_tree(&head, 10u) == &e10);
        CHECK(nativemods::Phase2Services::find_entity_in_rb_tree(&head, 30u) == &e30);
        CHECK(nativemods::Phase2Services::find_entity_in_rb_tree(&head, 50u) == &e50);
        CHECK(nativemods::Phase2Services::find_entity_in_rb_tree(&head, 99u) == nullptr);

        // Max-nodes bound prevents runaway traversal
        std::vector<void*> capped;
        CHECK(nativemods::Phase2Services::traverse_rb_tree_entities(&head, capped, 2u) == 2u);
        CHECK(capped.size() == 2u);
    }

    // 2. StatsComponent +0xf0 sorted vector enumeration (including high-ID >= 0x10000 custom stats)
    {
        nm_stat_entry_t entries[4] = {
            {1, 120},
            {42, 75},
            {0x10000, 999},
            {0x12345, -50},
        };
        alignas(16) uint8_t fake_stats[0x120] = {};
        const nm_stat_entry_t* begin_p = entries;
        const nm_stat_entry_t* end_p = entries + 4;
        std::memcpy(fake_stats + 0xF0u, &begin_p, sizeof(begin_p));
        std::memcpy(fake_stats + 0xF8u, &end_p, sizeof(end_p));

        uint32_t cnt = 0, total = 0;
        // Sizing query
        CHECK(nativemods::Phase2Services::read_stats_vector(fake_stats, 0xF0u, 0xF8u, nullptr, 0u, &cnt, &total) == NM_OK);
        CHECK(cnt == 0u && total == 4u);

        // Partial copy
        nm_stat_entry_t partial[2] = {};
        CHECK(nativemods::Phase2Services::read_stats_vector(fake_stats, 0xF0u, 0xF8u, partial, 2u, &cnt, &total) == NM_OK);
        CHECK(cnt == 2u && total == 4u && partial[0].stat_id == 1 && partial[1].stat_id == 42);

        // Full copy with high-ID custom stats
        nm_stat_entry_t full[8] = {};
        CHECK(nativemods::Phase2Services::read_stats_vector(fake_stats, 0xF0u, 0xF8u, full, 8u, &cnt, &total) == NM_OK);
        CHECK(cnt == 4u && total == 4u);
        CHECK(full[2].stat_id == 0x10000 && full[2].value == 999);
        CHECK(full[3].stat_id == 0x12345 && full[3].value == -50);
    }

    // 3. AreaInfo reading from ClientWorld + WorldAreasRow + InstanceClient rulesets vector
    {
        alignas(16) uint8_t fake_row[0x160] = {};
        const wchar_t* area_id_w = L"1_1_town";
        const wchar_t* area_name_w = L"Lioneye's Watch";
        const int32_t act = 1;
        const uint8_t is_town = 1;
        const int32_t base_lvl = 1;
        const uint16_t hash16 = 0x1234u;
        const uint8_t is_guild_ho = 0;
        const uint8_t is_ho = 0;
        std::memcpy(fake_row + 0x00u, &area_id_w, sizeof(area_id_w));
        std::memcpy(fake_row + 0x08u, &area_name_w, sizeof(area_name_w));
        std::memcpy(fake_row + 0x10u, &act, sizeof(act));
        std::memcpy(fake_row + 0x14u, &is_town, sizeof(is_town));
        std::memcpy(fake_row + 0x26u, &base_lvl, sizeof(base_lvl));
        std::memcpy(fake_row + 0x2Au, &hash16, sizeof(hash16));
        std::memcpy(fake_row + 0x139u, &is_guild_ho, sizeof(is_guild_ho));
        std::memcpy(fake_row + 0x14Eu, &is_ho, sizeof(is_ho));

        std::vector<uint8_t> fake_world(0xA00u, 0);
        const void* row_ptr = fake_row;
        const uint8_t eff_lvl = 68u;
        const uint32_t seed = 0xDEADBEEFu;
        std::memcpy(fake_world.data() + 0xB0u, &row_ptr, sizeof(row_ptr));
        std::memcpy(fake_world.data() + 0xD4u, &eff_lvl, sizeof(eff_lvl));
        std::memcpy(fake_world.data() + 0x8E0u, &seed, sizeof(seed));

        struct FakeRuleset {
            void*    vtable;
            uint32_t id;
            uint32_t pad;
        } rs0{nullptr, 100u, 0}, rs1{nullptr, 101u, 0}, rs2{nullptr, 200u, 0};
        void* rs_ptrs[3] = {&rs0, &rs1, &rs2};
        void* const* rs_begin = rs_ptrs;
        void* const* rs_end = rs_ptrs + 3;

        std::vector<uint8_t> fake_ic(0xD000u, 0);
        std::memcpy(fake_ic.data() + 0xCFD8u, &rs_begin, sizeof(rs_begin));
        std::memcpy(fake_ic.data() + 0xCFE0u, &rs_end, sizeof(rs_end));

        nm_area_info_t info{};
        CHECK(nativemods::Phase2Services::read_area_info_from_structs(fake_world.data(), fake_ic.data(), info));
        CHECK(info.struct_size == sizeof(nm_area_info_t));
        CHECK(info.in_game == 1u);
        CHECK(std::strcmp(info.area_id, "1_1_town") == 0);
        CHECK(std::strcmp(info.area_name, "Lioneye's Watch") == 0);
        CHECK(info.act == 1 && info.area_level == 1 && info.effective_level == 68);
        CHECK(info.hash16 == 0x1234u && info.area_seed == 0xDEADBEEFu);
        CHECK(info.is_town == 1u && info.is_hideout == 0u && info.is_guild_hideout == 0u);
        CHECK(info.ruleset_count == 3u && info.ruleset_ids[0] == 100u && info.ruleset_ids[1] == 101u && info.ruleset_ids[2] == 200u);
    }

    // 4. ItemFilterStyle extraction (Show, Hide, colors 0xRRGGBBAA, sound, icon, temp/perm beam)
    {
        alignas(8) uint8_t raw_style[0x40] = {};
        // Show + TextColor + BorderColor + BgColor
        raw_style[0] = 0x04u | 0x08u | 0x10u;
        // FontSize + AlertSound
        raw_style[1] = 0x01u | 0x02u;
        // MinimapIcon + PlayEffect (without EffectPermanent -> temporary beam)
        raw_style[2] = 0x01u | 0x02u;
        // Text RGBA (255, 0, 128, 255)
        raw_style[3] = 255; raw_style[4] = 0; raw_style[5] = 128; raw_style[6] = 255;
        // Border RGBA (10, 20, 30, 200)
        raw_style[7] = 10; raw_style[8] = 20; raw_style[9] = 30; raw_style[10] = 200;
        // Bg RGBA (0, 0, 0, 240)
        raw_style[11] = 0; raw_style[12] = 0; raw_style[13] = 0; raw_style[14] = 240;
        const int32_t sound_id = 6;
        const uint32_t sound_vol = 300;
        const uint32_t font_sz = 45;
        const int32_t icon_id = 17;
        const int32_t beam_id = 3;
        std::memcpy(raw_style + 0x10u, &sound_id, 4);
        std::memcpy(raw_style + 0x14u, &sound_vol, 4);
        std::memcpy(raw_style + 0x18u, &font_sz, 4);
        std::memcpy(raw_style + 0x1Cu, &icon_id, 4);
        std::memcpy(raw_style + 0x20u, &beam_id, 4);

        nm_item_filter_result_t res{};
        CHECK(nativemods::Phase2Services::extract_item_filter_style(raw_style, -1, res));
        CHECK(res.evaluated == 1u && res.is_visible == 1u);
        CHECK(res.text_rgba == 0xFF0080FFu);
        CHECK(res.border_rgba == 0x0A141EC8u);
        CHECK(res.bg_rgba == 0x000000F0u);
        CHECK(res.font_size == 45u);
        CHECK(res.alert_sound_id == 6 && res.alert_sound_volume == 300u);
        CHECK(res.minimap_icon_shape == 17);
        CHECK(res.beam_color == 3 && res.beam_temporary == 1u);

        // Hide rule + permanent beam
        raw_style[0] |= 0x01u;
        raw_style[2] |= 0x04u;
        CHECK(nativemods::Phase2Services::extract_item_filter_style(raw_style, -1, res));
        CHECK(res.is_visible == 0u && res.beam_temporary == 0u);

        // Visibility override (e.g. WorldItem::never_hidden lifts Hide)
        CHECK(nativemods::Phase2Services::extract_item_filter_style(raw_style, 1, res));
        CHECK(res.is_visible == 1u);
    }

    // 5. Camera row-major DirectX v_row * M WorldToScreen & FOV math
    {
        const float fov = nativemods::Phase2Services::compute_vertical_fov(0.41421357f, 0.5f);
        CHECK(std::fabs(fov - 0.78539816f) < 1e-4f); // 45 degrees == pi/4

        // Row-major matrix with translation in row 3 (M[12..15]):
        //   clip = [x, y, z, 1] * M
        //   cx = 0.5*x + 0.25, cy = 0.5*y - 0.25, cw = 1.0*z + 1.0
        const float mat[16] = {
            0.5f,  0.0f, 0.0f, 0.0f,
            0.0f,  0.5f, 0.0f, 0.0f,
            0.0f,  0.0f, 1.0f, 1.0f,
            0.25f, -0.25f, 0.0f, 1.0f,
        };
        float sx = 0.0f, sy = 0.0f;
        int32_t in_front = 0;

        // World (0, 0, 0) -> cx=0.25, cy=-0.25, cw=1.0 -> sx=960*1.25=1200, sy=540*1.25=675
        CHECK(nativemods::Phase2Services::project_world_to_screen(mat, 1920u, 1080u, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, &sx, &sy, &in_front));
        CHECK(in_front == 1 && std::fabs(sx - 1200.0f) < 1e-3f && std::fabs(sy - 675.0f) < 1e-3f);

        // Ultrawide viewport offset (120, 20) subtracted
        CHECK(nativemods::Phase2Services::project_world_to_screen(mat, 1920u, 1080u, 120.0f, 20.0f, 0.0f, 0.0f, 0.0f, &sx, &sy, &in_front));
        CHECK(in_front == 1 && std::fabs(sx - 1080.0f) < 1e-3f && std::fabs(sy - 655.0f) < 1e-3f);

        // Perspective divide: world (1.5, 2.5, 1.0) -> cx=1.0, cy=1.0, cw=2.0 -> ndc=(0.5, 0.5) -> (1440, 270)
        CHECK(nativemods::Phase2Services::project_world_to_screen(mat, 1920u, 1080u, 0.0f, 0.0f, 1.5f, 2.5f, 1.0f, &sx, &sy, &in_front));
        CHECK(in_front == 1 && std::fabs(sx - 1440.0f) < 1e-3f && std::fabs(sy - 270.0f) < 1e-3f);

        // Behind camera (z = -2.0 -> cw = -1.0 <= 1e-6f)
        CHECK(!nativemods::Phase2Services::project_world_to_screen(mat, 1920u, 1080u, 0.0f, 0.0f, 0.0f, 0.0f, -2.0f, &sx, &sy, &in_front));
        CHECK(in_front == 0);
    }

    // 6. AreaEntered / AreaLeft & FilterReloaded callbacks + exception isolation
    {
        struct AreaCap {
            int         calls = 0;
            int32_t     last_kind = 0;
            std::string last_id;
        } acap{};
        auto area_cb = [](int32_t kind, const nm_area_info_t* info, void* ud) {
            auto* c = static_cast<AreaCap*>(ud);
            ++c->calls;
            c->last_kind = kind;
            c->last_id = info->area_id;
            if (kind == 99) throw std::runtime_error("faulty area cb");
        };
        CHECK(nm_lifecycle_set_area_callback(area_cb, &acap) == NM_OK);

        nm_area_info_t ainfo{};
        ainfo.struct_size = sizeof(ainfo);
        ainfo.in_game = 1;
        std::snprintf(ainfo.area_id, sizeof(ainfo.area_id), "1_1_1");
        nm_dispatch_area_event(NM_AREA_EVT_ENTERED, &ainfo);
        CHECK(acap.calls == 1 && acap.last_kind == NM_AREA_EVT_ENTERED && acap.last_id == "1_1_1");
        nm_dispatch_area_event(NM_AREA_EVT_LEFT, &ainfo);
        CHECK(acap.calls == 2 && acap.last_kind == NM_AREA_EVT_LEFT);
        nm_dispatch_area_event(99, &ainfo); // exception isolated
        CHECK(acap.calls == 3);
        CHECK(nm_lifecycle_set_area_callback(nullptr, nullptr) == NM_OK);
        nm_dispatch_area_event(NM_AREA_EVT_ENTERED, &ainfo);
        CHECK(acap.calls == 3);

        struct FilterCap {
            int         calls = 0;
            int32_t     last_ok = -1;
            std::string last_name;
        } fcap{};
        auto flt_cb = [](int32_t ok, const nm_item_filter_state_t* st, void* ud) {
            auto* c = static_cast<FilterCap*>(ud);
            ++c->calls;
            c->last_ok = ok;
            c->last_name = st->filter_name;
            if (ok == 99) throw std::runtime_error("faulty filter cb");
        };
        CHECK(nm_filter_set_reload_callback(flt_cb, &fcap) == NM_OK);

        nm_item_filter_state_t fst{};
        fst.struct_size = sizeof(fst);
        fst.loaded = 1;
        std::snprintf(fst.filter_name, sizeof(fst.filter_name), "NeverSink.filter");
        nm_dispatch_filter_reloaded(1, &fst);
        CHECK(fcap.calls == 1 && fcap.last_ok == 1 && fcap.last_name == "NeverSink.filter");
        nm_dispatch_filter_reloaded(0, &fst);
        CHECK(fcap.calls == 2 && fcap.last_ok == 0);
        nm_dispatch_filter_reloaded(99, &fst); // exception isolated
        CHECK(fcap.calls == 3);
    }

    // 7. Null-arg / NaN validation & synthetic platform checks for all 18 ABI 0.4.0 entry points
    {
        nm_world_entity_snapshot_t ent{};
        uint32_t cnt = 0, total = 0;
        uint64_t handle = 0;
        int32_t val = 0;
        nm_area_info_t ainfo{};
        nm_item_filter_state_t fst{};
        nm_item_filter_result_t fres{};
        nm_camera_state_t cam{};
        float sx = 0.0f, sy = 0.0f;
        int32_t front = 0;

        CHECK(nm_world_get_local_player(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_local_player(&ent) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_entities(nullptr, nullptr, 0, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_entities(nullptr, nullptr, 1, &cnt, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_entities(nullptr, nullptr, 0, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_entity(1, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_entity(1, &ent) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_create_client_object(nullptr, 0, 0, 0, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_create_client_object("Metadata/Effects/Effect", 1, 2, 3, &handle) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_remove_client_object(0) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_remove_client_object(1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        CHECK(nm_stats_read_entity(0, 1, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_stats_read_entity(0, 1, &val) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_stats_set_local_entity(0, 1, 42) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_stats_list_entity(0, nullptr, 0, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_stats_list_entity(0, nullptr, 0, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        CHECK(nm_lifecycle_get_area_info(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_lifecycle_get_area_info(&ainfo) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        CHECK(nm_filter_get_state(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_get_state(&fst) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_reload() == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_get_world_item_result(1, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_get_world_item_result(1, &fres) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_evaluate_entity(1, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_evaluate_entity(1, &fres) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        CHECK(nm_camera_get_state(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_camera_get_state(&cam) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_camera_world_to_screen(0, 0, 0, nullptr, &sy, &front) == NM_ERR_INVALID_ARG);
        CHECK(nm_camera_world_to_screen(0, 0, 0, &sx, &sy, &front) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_camera_set_zoom_override(NAN) == NM_ERR_INVALID_ARG);
        CHECK(nm_camera_set_zoom_override(INFINITY) == NM_ERR_INVALID_ARG);
        CHECK(nm_camera_set_zoom_override(1.5f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    }

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

namespace {
using TenArgTestFn = uint64_t(NM_CALL*)(
    uint64_t a0, uint64_t a1, uint64_t a2, uint64_t a3,
    uint64_t a4, uint64_t a5, uint64_t a6, uint64_t a7,
    uint64_t a8, uint64_t a9);

std::atomic<TenArgTestFn> g_ten_arg_trampoline{nullptr};
uint64_t                  g_ten_arg_orig_seen[10] = {};
uint64_t                  g_ten_arg_detour_seen[10] = {};
std::atomic<int>          g_ten_arg_detour_calls{0};
std::atomic<bool>         g_ten_arg_post_guarded_ran{false};
thread_local bool         t_ten_arg_in_detour = false;

NM_NOINLINE uint64_t NM_CALL ten_arg_target_fn(
    uint64_t a0, uint64_t a1, uint64_t a2, uint64_t a3,
    uint64_t a4, uint64_t a5, uint64_t a6, uint64_t a7,
    uint64_t a8, uint64_t a9) {
    g_ten_arg_orig_seen[0] = a0;
    g_ten_arg_orig_seen[1] = a1;
    g_ten_arg_orig_seen[2] = a2;
    g_ten_arg_orig_seen[3] = a3;
    g_ten_arg_orig_seen[4] = a4;
    g_ten_arg_orig_seen[5] = a5;
    g_ten_arg_orig_seen[6] = a6;
    g_ten_arg_orig_seen[7] = a7;
    g_ten_arg_orig_seen[8] = a8;
    g_ten_arg_orig_seen[9] = a9;
    return a0 * 1ull + a1 * 3ull + a2 * 7ull + a3 * 11ull +
           a4 * 13ull + a5 * 17ull + a6 * 19ull + a7 * 23ull +
           a8 * 29ull + a9 * 31ull;
}

uint64_t NM_CALL ten_arg_detour_fn(
    uint64_t a0, uint64_t a1, uint64_t a2, uint64_t a3,
    uint64_t a4, uint64_t a5, uint64_t a6, uint64_t a7,
    uint64_t a8, uint64_t a9) {
    g_ten_arg_detour_seen[0] = a0;
    g_ten_arg_detour_seen[1] = a1;
    g_ten_arg_detour_seen[2] = a2;
    g_ten_arg_detour_seen[3] = a3;
    g_ten_arg_detour_seen[4] = a4;
    g_ten_arg_detour_seen[5] = a5;
    g_ten_arg_detour_seen[6] = a6;
    g_ten_arg_detour_seen[7] = a7;
    g_ten_arg_detour_seen[8] = a8;
    g_ten_arg_detour_seen[9] = a9;
    g_ten_arg_detour_calls.fetch_add(1, std::memory_order_relaxed);

    const auto orig = g_ten_arg_trampoline.load(std::memory_order_acquire);
    const uint64_t ret = orig ? orig(a0, a1, a2, a3, a4, a5, a6, a7, a8, a9) : 0ull;

    if (!t_ten_arg_in_detour) {
        struct Guard {
            Guard() noexcept { t_ten_arg_in_detour = true; }
            ~Guard() noexcept { t_ten_arg_in_detour = false; }
        } guard;
        auto post_fn = [](void*) -> int64_t {
            g_ten_arg_post_guarded_ran.store(true, std::memory_order_release);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)nativemods::invoke_guarded(post_fn, nullptr, nullptr, &ex);
    }

    return ret;
}

using TailCheckFn = int(NM_CALL*)(int);
std::atomic<TailCheckFn> g_tail_check_tramp{nullptr};
std::atomic<int>         g_tail_check_raw_hits{0};

int NM_CALL tail_check_raw_detour(int x) {
    g_tail_check_raw_hits.fetch_add(1, std::memory_order_relaxed);
    const auto orig = g_tail_check_tramp.load(std::memory_order_acquire);
    return orig ? (orig(x) + 1000) : 0;
}
} // namespace

namespace {
// Trampoline slot handed to nm_install_inline_hook_at as out_trampoline, read by the detour like a mod's static field.
void*                 g_race_slot = nullptr;
std::atomic<TailCheckFn> g_race_anchor_tramp{nullptr};
std::atomic<int>      g_race_hits{0};
std::atomic<int>      g_race_misses{0};

int NM_CALL race_anchor_detour(int x) {
    return g_race_anchor_tramp.load(std::memory_order_acquire)(x);
}

int NM_CALL race_detour(int x) {
    void* const tramp = std::atomic_ref<void*>(g_race_slot).load(std::memory_order_acquire);
    if (tramp == nullptr) {
        // The hook went live before its trampoline was published: a real detour would call null here.
        g_race_misses.fetch_add(1, std::memory_order_relaxed);
        return x + 7;
    }
    g_race_hits.fetch_add(1, std::memory_order_relaxed);
    return reinterpret_cast<TailCheckFn>(tramp)(x);
}

// Spinner thread for the stress tests. Its state is static: on a timeout the spinner may be wedged in a broken
// detour, so it is abandoned and the process exits instead of unwinding a stack the spinner still reads.
std::atomic<TailCheckFn> g_spin_target{nullptr};
std::atomic<bool>        g_spin_stop{false};
std::atomic<uint64_t>    g_spin_calls{0};
std::atomic<int>         g_spin_bad{0};

void spinner_body() {
    const TailCheckFn target = g_spin_target.load(std::memory_order_acquire);
    while (!g_spin_stop.load(std::memory_order_relaxed)) {
        if (target(10) != 17) g_spin_bad.fetch_add(1, std::memory_order_relaxed);
        g_spin_calls.fetch_add(1, std::memory_order_release);
    }
}

std::thread start_spinner(TailCheckFn target) {
    g_spin_target.store(target, std::memory_order_release);
    g_spin_stop.store(false);
    g_spin_calls.store(0);
    g_spin_bad.store(0);
    return std::thread(&spinner_body);
}

// Waits (10 s per wait) until the spinner made two more calls; a wedged spinner ends the run instead of hanging it.
void wait_spinner_calls(const char* test) {
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
    const uint64_t from = g_spin_calls.load(std::memory_order_acquire);
    while (g_spin_calls.load(std::memory_order_acquire) < from + 2) {
        if (std::chrono::steady_clock::now() > deadline) {
            std::fprintf(stderr, "FAIL in %s: spinner made no progress for 10 s\n", test);
            std::fflush(stderr);
            std::fflush(stdout);
            std::_Exit(1);
        }
        std::this_thread::yield();
    }
}

void make_add7_function(void* code_page) {
    auto* code = static_cast<uint8_t*>(code_page);
    std::memset(code, 0x90, 12);
    code[12] = 0x48u; code[13] = 0x89u; code[14] = 0xC0u; // mov rax, rax (stolen_len == 15)
#if defined(_WIN32)
    code[15] = 0x8Du; code[16] = 0x41u; code[17] = 0x07u; code[18] = 0xC3u; // lea eax, [rcx + 7] ; ret
    FlushInstructionCache(GetCurrentProcess(), code_page, 4096);
#else
    code[15] = 0x8Du; code[16] = 0x47u; code[17] = 0x07u; code[18] = 0xC3u; // lea eax, [rdi + 7] ; ret
    __builtin___clear_cache(static_cast<char*>(code_page), static_cast<char*>(code_page) + 4096);
#endif
}
} // namespace

// A game thread can enter a raw detour the moment its jump is linked, so out_trampoline must be written before that.
// A spinner thread calls the target while a detour is installed and removed again and again; the detour must never see
// its trampoline slot unset.
int test_inline_hook_trampoline_published_before_live() {
    using nativemods::HookEngine;
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    make_add7_function(code_page);
    auto target_fn = reinterpret_cast<TailCheckFn>(code_page);
    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page));
    CHECK(target_fn(10) == 17);

    // An anchor detour keeps the target patched for the whole test, so the loop below only relinks stub slots and
    // isolates the publish order from the prologue rewrite (covered by test_inline_hook_prologue_rewrite_under_load).
    void* anchor_tramp = nullptr;
    nm_hook_handle_t h_anchor = NM_HOOK_INVALID;
    CHECK(nm_install_inline_hook_at(target_addr, nullptr, reinterpret_cast<void*>(&race_anchor_detour), &anchor_tramp, &h_anchor) == NM_OK);
    g_race_anchor_tramp.store(reinterpret_cast<TailCheckFn>(anchor_tramp), std::memory_order_release);
    CHECK(target_fn(10) == 17);

    g_race_hits.store(0);
    g_race_misses.store(0);
    std::thread spinner = start_spinner(target_fn);

    constexpr int kIterations = 1000;
    bool ok = true;
    for (int i = 0; i < kIterations && ok; ++i) {
        std::atomic_ref<void*>(g_race_slot).store(nullptr, std::memory_order_release);
        nm_hook_handle_t h = NM_HOOK_INVALID;
        ok = nm_install_inline_hook_at(target_addr, nullptr, reinterpret_cast<void*>(&race_detour), &g_race_slot, &h) == NM_OK;
        if (!ok) break;
        // Let the spinner run through the live detour, then remove it and wait until any call in flight has finished,
        // so resetting the slot on the next iteration cannot be blamed on this hook.
        wait_spinner_calls(__func__);
        ok = nm_remove_hook(h) == NM_OK;
        wait_spinner_calls(__func__);
    }
    g_spin_stop.store(true);
    spinner.join();

    std::printf("[trampoline-race] hits=%d misses=%d calls=%llu\n", g_race_hits.load(), g_race_misses.load(),
                static_cast<unsigned long long>(g_spin_calls.load()));
    CHECK(ok);
    CHECK(g_race_hits.load() >= kIterations);
    CHECK(g_race_misses.load() == 0);
    CHECK(g_spin_bad.load() == 0);

    CHECK(nm_remove_hook(h_anchor) == NM_OK);
    CHECK(target_fn(10) == 17);
    CHECK(nm_shutdown() == NM_OK);
    HookEngine::free_exec_page(code_page, 4096);
    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
namespace {
void* g_unanchored_slot = nullptr;

int NM_CALL unanchored_detour(int x) {
    const auto tramp = reinterpret_cast<TailCheckFn>(std::atomic_ref<void*>(g_unanchored_slot).load(std::memory_order_acquire));
    return tramp ? tramp(x) : -1;
}

struct ScopedForceThreadFreeze {
    bool prev = false;
    ScopedForceThreadFreeze() : prev(nativemods::hook_test::force_thread_freeze.exchange(true, std::memory_order_relaxed)) {}
    ~ScopedForceThreadFreeze() { nativemods::hook_test::force_thread_freeze.store(prev, std::memory_order_relaxed); }
};

struct ScopedAssumeWine {
    bool prev = false;
    ScopedAssumeWine() : prev(nativemods::hook_test::assume_wine.exchange(true, std::memory_order_relaxed)) {}
    ~ScopedAssumeWine() { nativemods::hook_test::assume_wine.store(prev, std::memory_order_relaxed); }
};
} // namespace
#endif

// Without an anchor hook every install patches the target prologue and every removal restores it, while a spinner
// thread keeps executing it. A thread caught inside the bytes being rewritten must be moved (into the trampoline on
// install, back to the target on removal) instead of resuming in a torn instruction stream.
int test_inline_hook_prologue_rewrite_under_load() {
#if defined(_WIN32)
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    HookEngine engine;
    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    make_add7_function(code_page);
    auto target_fn = reinterpret_cast<TailCheckFn>(code_page);
    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page));
    uint8_t original[19];
    std::memcpy(original, code_page, sizeof(original));
    CHECK(target_fn(10) == 17);

    const uint64_t relocated_before = nativemods::hook_test::threads_relocated.load();
    std::thread spinner = start_spinner(target_fn);
    constexpr int kIterations = 500;
    bool ok = true;
    for (int i = 0; i < kIterations && ok; ++i) {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        ok = engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                   &g_unanchored_slot, &h) == NM_OK;
        if (!ok) break;
        wait_spinner_calls(__func__);
        ok = engine.remove(h) == NM_OK && std::memcmp(code_page, original, sizeof(original)) == 0;
        wait_spinner_calls(__func__);
    }
    g_spin_stop.store(true);
    spinner.join();

    const uint64_t relocated = nativemods::hook_test::threads_relocated.load() - relocated_before;
    std::printf("[prologue-rewrite] iterations=%d calls=%llu bad=%d relocated=%llu\n", kIterations,
                static_cast<unsigned long long>(g_spin_calls.load()), g_spin_bad.load(),
                static_cast<unsigned long long>(relocated));
    CHECK(ok);
    CHECK(relocated > 0); // the spinner was caught inside the rewritten bytes and moved at least once
    CHECK(g_spin_bad.load() == 0);
    CHECK(target_fn(10) == 17);
    engine.sweep_retired_now();
    HookEngine::free_exec_page(code_page, 4096);
#endif
    ++g_tests_passed;
    return 0;
}

namespace {
std::atomic<int>  g_callee_block{0};
std::atomic<int>  g_callee_entered{0};
void*             g_call_slot = nullptr;

NM_NOINLINE int NM_CALL blocking_add7(int x) {
    g_callee_entered.fetch_add(1);
    while (g_callee_block.load() != 0) std::this_thread::yield();
    return x + 7;
}

int NM_CALL call_prologue_detour(int x) {
    const auto tramp = reinterpret_cast<TailCheckFn>(std::atomic_ref<void*>(g_call_slot).load(std::memory_order_acquire));
    return tramp ? tramp(x) + 1000 : -1;
}

// Runs target(10) on a new thread and waits until it is blocked inside blocking_add7.
std::thread call_and_block(TailCheckFn target, int& result) {
    const int entered = g_callee_entered.load();
    g_callee_block.store(1);
    std::thread t([target, &result] { result = target(10); });
    while (g_callee_entered.load() == entered) std::this_thread::yield();
    return t;
}
} // namespace

#if defined(_WIN32)
namespace {
std::atomic<uintptr_t> g_callee_ret{0};

NM_NOINLINE int NM_CALL record_ret_add7(int x) {
    g_callee_ret.store(reinterpret_cast<uintptr_t>(__builtin_return_address(0)));
    return x + 7;
}

DWORD WINAPI never_run_thread(void*) {
    return 0;
}

// A suspended thread whose RIP is on the call at code+4, with a stack as if it had just run "sub rsp, 0x28". After the
// target's own "ret" it returns through the ret gadget at code+0x20 into ExitThread (stack aligned for its entry).
HANDLE park_on_call(uint8_t* code) {
    HANDLE t = CreateThread(nullptr, 0, &never_run_thread, nullptr, CREATE_SUSPENDED, nullptr);
    if (!t) return nullptr;
    CONTEXT c{};
    c.ContextFlags = CONTEXT_FULL;
    if (!GetThreadContext(t, &c)) return nullptr;
    const uintptr_t sp = (static_cast<uintptr_t>(c.Rsp) - 0x100) & ~uintptr_t{15};
    const uintptr_t gadget = reinterpret_cast<uintptr_t>(code + 0x20);
    const uintptr_t exit_thread = reinterpret_cast<uintptr_t>(&ExitThread);
    std::memcpy(reinterpret_cast<void*>(sp + 0x28), &gadget, sizeof(gadget));
    std::memcpy(reinterpret_cast<void*>(sp + 0x30), &exit_thread, sizeof(exit_thread));
    c.Rsp = sp;
    c.Rip = reinterpret_cast<uintptr_t>(code + 4);
    c.Rcx = 10;
    return SetThreadContext(t, &c) ? t : nullptr;
}

DWORD64 rip_of(HANDLE t) {
    CONTEXT c{};
    c.ContextFlags = CONTEXT_CONTROL;
    return GetThreadContext(t, &c) ? c.Rip : DWORD64{0};
}
} // namespace
#endif

// When the 5-byte jump cannot be used (here: CET shadow stacks assumed) a target whose first 14 bytes contain a call is
// hooked as on main: the 14-byte jump overwrites the call, which is relocated into the trampoline. A thread suspended on that call must be moved into the trampoline on install and
// back onto the original call on removal, and then run correctly. (A thread already *inside* the callee cannot be
// moved: known limit, see patch_prologue.)
int test_inline_hook_call_in_prologue_fallback_relocates_threads() {
#if defined(_WIN32)
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    auto* code = static_cast<uint8_t*>(
        HookEngine::alloc_exec_near(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&record_ret_add7)), 4096));
    CHECK(code != nullptr);
    const int64_t rel = static_cast<int64_t>(reinterpret_cast<uintptr_t>(&record_ret_add7)) -
                        static_cast<int64_t>(reinterpret_cast<uintptr_t>(code + 9));
    CHECK(rel >= INT32_MIN && rel <= INT32_MAX);
    // sub rsp, 0x28 ; call record_ret_add7 ; add rsp, 0x28 ; ret      (the first argument passes through)
    std::memset(code, 0xCC, 64);
    const uint8_t body[] = {0x48, 0x83, 0xEC, 0x28, 0xE8, 0, 0, 0, 0, 0x48, 0x83, 0xC4, 0x28, 0xC3};
    std::memcpy(code, body, sizeof(body));
    const int32_t rel32 = static_cast<int32_t>(rel);
    std::memcpy(code + 5, &rel32, 4);
    code[0x20] = 0xC3; // ret gadget for park_on_call
    uint8_t original[sizeof(body)];
    std::memcpy(original, code, sizeof(original));
    FlushInstructionCache(GetCurrentProcess(), code, 4096);
    const auto target = reinterpret_cast<TailCheckFn>(code);
    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code));
    CHECK(target(10) == 17);
    CHECK(g_callee_ret.load() == reinterpret_cast<uintptr_t>(code + 9));

    HANDLE a = park_on_call(code);
    HANDLE b = park_on_call(code);
    CHECK(a != nullptr && b != nullptr);
    const auto on_call = reinterpret_cast<DWORD64>(code + 4);

    HookEngine engine;
    nm_hook_handle_t h = NM_HOOK_INVALID;
    nativemods::hook_test::assume_shadow_stack.store(true);
    const nm_status_t st = engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&call_prologue_detour),
                                                 &g_call_slot, &h);
    nativemods::hook_test::assume_shadow_stack.store(false);
    CHECK(st == NM_OK);
    CHECK(code[0] == 0xFFu && code[1] == 0x25u); // the 14-byte jump, as on main
    const DWORD64 a_rip = rip_of(a);
    CHECK(a_rip != on_call && a_rip != 0);
    CHECK(rip_of(b) == a_rip); // both moved onto the trampoline's copy of the call
    CHECK(target(10) == 1017);

    // A runs the relocated call while hooked: the callee returns into the trampoline, then the target's tail.
    ResumeThread(a);
    CHECK(WaitForSingleObject(a, 10000) == WAIT_OBJECT_0);
    const uintptr_t a_ret = g_callee_ret.load();
    CHECK(a_ret > static_cast<uintptr_t>(a_rip) && a_ret <= static_cast<uintptr_t>(a_rip) + 16);

    // B is moved back onto the original call by the removal and returns into the original code.
    CHECK(engine.remove(h) == NM_OK);
    CHECK(std::memcmp(code, original, sizeof(original)) == 0);
    CHECK(rip_of(b) == on_call);
    engine.sweep_retired_now();
    ResumeThread(b);
    CHECK(WaitForSingleObject(b, 10000) == WAIT_OBJECT_0);
    CHECK(g_callee_ret.load() == reinterpret_cast<uintptr_t>(code + 9));
    CloseHandle(a);
    CloseHandle(b);
    CHECK(target(10) == 17);
    HookEngine::free_exec_page(code, 4096);
#endif
    ++g_tests_passed;
    return 0;
}

// A thread inside a call made from the bytes a hook overwrites returns just past that call. The hook then overwrites
// only up to the end of the call (5-byte jump to a hop) so that return address keeps its original instruction, and the
// trampoline's copy of the call returns to the original code too. A thread is held inside the callee across install
// and across removal; both must return the right value.
int test_inline_hook_call_in_prologue_keeps_return_addresses() {
    using nativemods::HookEngine;
    using Calls = HookEngine::PrologueCalls;
    const uint8_t call_rel[] = {0x48, 0x83, 0xEC, 0x28, 0xE8, 0, 0, 0, 0};
    const uint8_t call_rel_mid[] = {0xE8, 0, 0, 0, 0, 0x90};
    const uint8_t call_rip[] = {0xFF, 0x15, 0, 0, 0, 0};
    const uint8_t call_reg[] = {0xFF, 0xD0};
    const uint8_t call_far[] = {0xFF, 0x1D, 0, 0, 0, 0};
    const uint8_t jmp_rip[] = {0xFF, 0x25, 0, 0, 0, 0};
    const uint8_t push_rbx_sub[] = {0x53, 0x48, 0x83, 0xEC, 0x20, 0xFF, 0xC0}; // push rbx; sub rsp, 32; inc eax
    CHECK(HookEngine::classify_prologue_calls(call_rel, sizeof(call_rel)) == Calls::FinalRelCall);
    CHECK(HookEngine::classify_prologue_calls(call_rel_mid, sizeof(call_rel_mid)) == Calls::Unsafe);
    CHECK(HookEngine::classify_prologue_calls(call_rip, sizeof(call_rip)) == Calls::Unsafe);
    CHECK(HookEngine::classify_prologue_calls(call_reg, sizeof(call_reg)) == Calls::Unsafe);
    CHECK(HookEngine::classify_prologue_calls(call_far, sizeof(call_far)) == Calls::Unsafe);
    CHECK(HookEngine::classify_prologue_calls(jmp_rip, sizeof(jmp_rip)) == Calls::None);
    CHECK(HookEngine::classify_prologue_calls(push_rbx_sub, sizeof(push_rbx_sub)) == Calls::None);
    const uint8_t call_into_stolen[] = {0x90, 0xE8, 0xFA, 0xFF, 0xFF, 0xFF};  // nop ; call <the nop>
    const uint8_t call_just_before[] = {0x90, 0xE8, 0xF9, 0xFF, 0xFF, 0xFF};  // nop ; call <target - 1>
    CHECK(HookEngine::classify_prologue_calls(call_into_stolen, sizeof(call_into_stolen)) == Calls::Unsafe);
    CHECK(HookEngine::classify_prologue_calls(call_just_before, sizeof(call_just_before)) == Calls::FinalRelCall);

    if (HookEngine::user_shadow_stack_enabled()) {
        // Every call-in-prologue install falls back to the 14-byte jump when shadow stacks are enforced.
        std::printf("  SKIP emulated call: user shadow stacks enforced for this process\n");
        ++g_tests_passed;
        return 0;
    }
    // target: sub rsp, 0x28 ; call blocking_add7 ; add rsp, 0x28 ; ret  (the first argument passes through)
    // The 14-byte jump would overwrite the call and its return address (offset 9); the 5-byte one stops at 9.
    auto* code = static_cast<uint8_t*>(
        HookEngine::alloc_exec_near(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&blocking_add7)), 4096));
    CHECK(code != nullptr);
    const int64_t rel = static_cast<int64_t>(reinterpret_cast<uintptr_t>(&blocking_add7)) -
                        static_cast<int64_t>(reinterpret_cast<uintptr_t>(code + 9));
    CHECK(rel >= INT32_MIN && rel <= INT32_MAX);
    std::memset(code, 0xCC, 64);
    const uint8_t body[] = {0x48, 0x83, 0xEC, 0x28, 0xE8, 0, 0, 0, 0, 0x48, 0x83, 0xC4, 0x28, 0xC3};
    std::memcpy(code, body, sizeof(body));
    const int32_t rel32 = static_cast<int32_t>(rel);
    std::memcpy(code + 5, &rel32, 4);
#if defined(_WIN32)
    FlushInstructionCache(GetCurrentProcess(), code, 4096);
#else
    __builtin___clear_cache(reinterpret_cast<char*>(code), reinterpret_cast<char*>(code) + 4096);
#endif
    const auto target = reinterpret_cast<TailCheckFn>(code);
    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code));
    CHECK(target(10) == 17);

    HookEngine engine;
    int held_result = 0;
    std::thread held = call_and_block(target, held_result);
    nm_hook_handle_t h = NM_HOOK_INVALID;
    const nm_status_t st = engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&call_prologue_detour),
                                                 &g_call_slot, &h);
    const bool near_patch = code[0] == 0xE9u && std::memcmp(code + 9, body + 9, sizeof(body) - 9) == 0;
    g_callee_block.store(0);
    held.join();
    CHECK(st == NM_OK);
    CHECK(near_patch);
    CHECK(held_result == 17); // returned into the original "add rsp, 0x28 ; ret", not into the new jump
    CHECK(target(10) == 1017); // detour -> trampoline -> emulated call -> original code after the call

    held = call_and_block(target, held_result); // now inside blocking_add7, called from the trampoline
    CHECK(engine.remove(h) == NM_OK);
    CHECK(std::memcmp(code, body, 5) == 0 && code[5] == static_cast<uint8_t>(rel32 & 0xFF));
    // Free the trampoline now: the held thread's return address must be in the original code, not in the trampoline.
    engine.sweep_retired_now();
    g_callee_block.store(0);
    held.join();
    CHECK(held_result == 1017);
    CHECK(target(10) == 17);

    // An indirect call cannot be emulated: hooked as on main (14-byte jump), and restored on removal. (CET: see
    // test_inline_hook_call_in_prologue_fallback_relocates_threads.)
    uint8_t before[14];
    std::memcpy(before, code, sizeof(before));
    code[4] = 0xFF; code[5] = 0x15; // call [rip + rel32] (never executed)
    uint8_t indirect[14];
    std::memcpy(indirect, code, sizeof(indirect));
    CHECK(engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&call_prologue_detour), &g_call_slot, &h) ==
          NM_OK);
    CHECK(code[0] == 0xFFu && code[1] == 0x25u);
    CHECK(engine.remove(h) == NM_OK);
    CHECK(std::memcmp(code, indirect, sizeof(indirect)) == 0);
    code[4] = before[4]; code[5] = before[5];

    // No trampoline within reach of the 5-byte jump: hooked as on main, the call relocated as a real call.
    nativemods::hook_test::assume_far_trampoline.store(true);
    const nm_status_t st_far = engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&call_prologue_detour),
                                                     &g_call_slot, &h);
    nativemods::hook_test::assume_far_trampoline.store(false);
    CHECK(st_far == NM_OK);
    CHECK(code[0] == 0xFFu && code[1] == 0x25u);
    CHECK(target(10) == 1017);
    CHECK(engine.remove(h) == NM_OK);
    CHECK(std::memcmp(code, before, sizeof(before)) == 0);
    CHECK(target(10) == 17);

    // The call starts at byte 5: the 5-byte jump stops before it, no copy of the call is made, and the trampoline jumps
    // back onto the original call. target: push rbx ; sub rsp, 0x20 ; call blocking_add7 ; add rsp, 0x20 ; pop rbx ; ret
    const uint8_t late_body[] = {0x53, 0x48, 0x83, 0xEC, 0x20, 0xE8, 0, 0, 0, 0, 0x48, 0x83, 0xC4, 0x20, 0x5B, 0xC3};
    const int64_t late_rel = static_cast<int64_t>(reinterpret_cast<uintptr_t>(&blocking_add7)) -
                             static_cast<int64_t>(reinterpret_cast<uintptr_t>(code + 10));
    CHECK(late_rel >= INT32_MIN && late_rel <= INT32_MAX);
    std::memset(code, 0xCC, 64);
    std::memcpy(code, late_body, sizeof(late_body));
    const int32_t late_rel32 = static_cast<int32_t>(late_rel);
    std::memcpy(code + 6, &late_rel32, 4);
    uint8_t late_original[sizeof(late_body)];
    std::memcpy(late_original, code, sizeof(late_original));
#if defined(_WIN32)
    FlushInstructionCache(GetCurrentProcess(), code, 4096);
#else
    __builtin___clear_cache(reinterpret_cast<char*>(code), reinterpret_cast<char*>(code) + 4096);
#endif
    CHECK(target(10) == 17);
    held = call_and_block(target, held_result);
    const nm_status_t st_late = engine.install_inline(target_addr, nullptr,
                                                      reinterpret_cast<void*>(&call_prologue_detour), &g_call_slot, &h);
    const bool late_patch = code[0] == 0xE9u && std::memcmp(code + 5, late_original + 5, sizeof(late_original) - 5) == 0;
    g_callee_block.store(0);
    held.join();
    CHECK(st_late == NM_OK);
    CHECK(late_patch);
    CHECK(held_result == 17);
    CHECK(target(10) == 1017); // detour -> trampoline (push, sub) -> jump back onto the original call
    held = call_and_block(target, held_result);
    CHECK(engine.remove(h) == NM_OK);
    CHECK(std::memcmp(code, late_original, sizeof(late_original)) == 0);
    engine.sweep_retired_now();
    g_callee_block.store(0);
    held.join();
    CHECK(held_result == 1017);
    CHECK(target(10) == 17);

    engine.sweep_retired_now();
    HookEngine::free_exec_page(code, 4096);
    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
namespace {
std::atomic<bool> entry_parked{false}, release_entry{false};
std::atomic<uint32_t> entry_active{0}, original_calls{0};

int park_phase = 0;
NM_NOINLINE void park_entry(int phase) {
    if (park_phase != phase) return;
    entry_parked.store(true);
    while (!release_entry.load()) {}
}

int NM_CALL parked_entry_detour(int x) {
    park_entry(0);
    ++entry_active;
    park_entry(1);
    const auto orig = reinterpret_cast<TailCheckFn>(std::atomic_ref<void*>(g_unanchored_slot).load());
    park_entry(2);
    const int result = orig ? orig(x) : -1;
    if (orig) ++original_calls;
    --entry_active;
    return result;
}

struct PrologueFixture {
    nativemods::HookEngine engine;
    void*    code_page = nullptr;
    uint64_t target_addr = 0;
    uint8_t  original[19] = {};
};

// Installing must fail cleanly: no hook, the target's bytes unchanged and still callable.
bool install_fails_cleanly(PrologueFixture& f) {
    nm_hook_handle_t h = NM_HOOK_INVALID;
    const nm_status_t st = f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                                   &g_unanchored_slot, &h);
    return st == NM_ERR_ALLOC_FAILED && h == NM_HOOK_INVALID && std::memcmp(f.code_page, f.original, 19) == 0 &&
           reinterpret_cast<TailCheckFn>(f.code_page)(10) == 17;
}

bool install_and_remove(PrologueFixture& f) {
    nm_hook_handle_t h = NM_HOOK_INVALID;
    if (f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour), &g_unanchored_slot,
                                &h) != NM_OK) {
        return false;
    }
    const bool hooked = std::memcmp(f.code_page, f.original, 19) != 0;
    return f.engine.remove(h) == NM_OK && hooked && std::memcmp(f.code_page, f.original, 19) == 0;
}

DWORD WINAPI wait_event_thread(void* ev) {
    WaitForSingleObject(static_cast<HANDLE>(ev), INFINITE);
    return 0;
}
} // namespace
#endif

// Every step of the prologue rewrite that can fail (VirtualProtect, thread enumeration, reading a frozen thread's
// context, moving a thread) is injected while a spinner runs the target or threads are parked in it; each must fail the
// install with the bytes untouched, no thread moved and every thread resumed, and a later install must succeed.
int test_prologue_rewrite_failures_leave_target_untouched() {
#if defined(_WIN32)
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    namespace ht = nativemods::hook_test;
    PrologueFixture f;
    f.code_page = HookEngine::alloc_exec_page(4096);
    CHECK(f.code_page != nullptr);
    make_add7_function(f.code_page);
    f.target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(f.code_page));
    std::memcpy(f.original, f.code_page, sizeof(f.original));

    std::thread spinner = start_spinner(reinterpret_cast<TailCheckFn>(f.code_page));
    bool ok = true;
    std::atomic<int>* faults[] = {&ht::fail_protect, &ht::fail_enumeration, &ht::fail_thread_context};
    for (int round = 0; round < 50 && ok; ++round) {
        for (std::atomic<int>* fault : faults) {
            fault->store(1);
            ok = ok && install_fails_cleanly(f) && fault->load() == 0;
            fault->store(0);
            wait_spinner_calls(__func__); // the spinner was resumed
            ok = ok && install_and_remove(f);
        }
    }
    g_spin_stop.store(true);
    spinner.join();
    CHECK(ok);
    CHECK(g_spin_bad.load() == 0);

    // Park at entry, before the stock load (mastery click), and after the load (draw).
    for (park_phase = 0; park_phase < 3; ++park_phase) {
        entry_parked = release_entry = false;
        original_calls = 0;
        const HookEngine::InlineBody entry{{}, {}, &entry_active};
        nm_hook_handle_t handle = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&parked_entry_detour),
                                      &g_unanchored_slot, &handle, &entry) == NM_OK);
        int result = 0;
        std::thread caller([&] { result = reinterpret_cast<TailCheckFn>(f.code_page)(10); });
        while (!entry_parked.load()) std::this_thread::yield();
        const bool retained = entry_active.load() == (park_phase == 0 ? 0u : 1u) && f.engine.remove(handle) == NM_ERR_ALLOC_FAILED;
        release_entry.store(true);
        caller.join();
        CHECK(retained && result == 17 && original_calls.load() == 1);
        CHECK(f.engine.remove(handle) == NM_OK);
    }

    // Deterministic variant: a suspended thread parked inside the stolen bytes. A failed install must leave its RIP
    // where it was; moving it into the trampoline would strand it there once the trampoline is freed.
    {
        HANDLE pev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        CHECK(pev != nullptr);
        HANDLE parked = CreateThread(nullptr, 0, &wait_event_thread, pev, CREATE_SUSPENDED, nullptr);
        CHECK(parked != nullptr);
        CONTEXT saved{};
        saved.ContextFlags = CONTEXT_FULL;
        CHECK(GetThreadContext(parked, &saved));
        CONTEXT moved = saved;
        const DWORD64 inside = static_cast<DWORD64>(f.target_addr) + 5; // a nop boundary in the stolen bytes
        moved.Rip = inside;
        CHECK(SetThreadContext(parked, &moved));
        auto rip_of_parked = [&] {
            CONTEXT c{};
            c.ContextFlags = CONTEXT_CONTROL;
            return GetThreadContext(parked, &c) ? c.Rip : DWORD64{0};
        };
        bool stayed = true;
        for (std::atomic<int>* fault : faults) {
            fault->store(1);
            stayed = stayed && install_fails_cleanly(f) && rip_of_parked() == inside;
            fault->store(0);
            f.engine.sweep_retired_now();
        }
        // A body patch cannot relocate a thread paused in the body. Neither edit may leak.
        auto* code = static_cast<uint8_t*>(f.code_page);
        std::atomic<uint32_t> active{0};
        const uint8_t first = 0x41, second = 0x42;
        const HookEngine::InlineBody body{{f.target_addr + 32, &first, 1},
                                          {f.target_addr + 64, &second, 1}, &active};
        nm_hook_handle_t body_handle = NM_HOOK_INVALID;
        auto arm = [&] {
            return f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                           &g_unanchored_slot, &body_handle, &body);
        };
        moved.Rip = f.target_addr + 64;
        CHECK(SetThreadContext(parked, &moved));
        CHECK(arm() == NM_ERR_ALLOC_FAILED);
        CHECK(code[32] == 0 && code[64] == 0 && std::memcmp(code, f.original, 19) == 0);
        CHECK(SetThreadContext(parked, &saved));
        ht::fail_protect.store(1);
        CHECK(arm() == NM_ERR_ALLOC_FAILED);
        CHECK(code[32] == 0 && code[64] == 0);
        CHECK(arm() == NM_OK);
        active.store(1);
        f.engine.remove_all();
        CHECK(code[32] == first && code[64] == second);
        CHECK(reinterpret_cast<TailCheckFn>(code)(10) == 17);
        active.store(0);
        CHECK(SetThreadContext(parked, &moved));
        CHECK(f.engine.remove(body_handle) == NM_ERR_ALLOC_FAILED);
        CHECK(code[32] == first && code[64] == second);
        moved.Rip = f.target_addr;
        CHECK(SetThreadContext(parked, &moved));
        CHECK(f.engine.remove(body_handle) == NM_OK);
        CHECK(code[32] == 0 && code[64] == 0 && std::memcmp(code, f.original, 19) == 0);
        moved.Rip = inside;
        CHECK(SetThreadContext(parked, &moved));

        // Moving fails on the second of two parked threads: the first, already moved, must be put back.
        HANDLE parked2 = CreateThread(nullptr, 0, &wait_event_thread, pev, CREATE_SUSPENDED, nullptr);
        CHECK(parked2 != nullptr);
        CONTEXT saved2{};
        saved2.ContextFlags = CONTEXT_FULL;
        CHECK(GetThreadContext(parked2, &saved2));
        CONTEXT moved2 = saved2;
        moved2.Rip = inside;
        CHECK(SetThreadContext(parked2, &moved2));
        auto rip_of_parked2 = [&] {
            CONTEXT c{};
            c.ContextFlags = CONTEXT_CONTROL;
            return GetThreadContext(parked2, &c) ? c.Rip : DWORD64{0};
        };
        for (int after : {0, 1}) {
            ht::fail_move_after.store(after);
            stayed = stayed && install_fails_cleanly(f) && ht::fail_move_after.load() == -1 &&
                     rip_of_parked() == inside && rip_of_parked2() == inside;
            ht::fail_move_after.store(-1);
            f.engine.sweep_retired_now();
        }
        CHECK(SetThreadContext(parked2, &saved2));
        ResumeThread(parked2);
        const uint64_t relocated_before = ht::threads_relocated.load();
        nm_hook_handle_t h = NM_HOOK_INVALID; // a successful install does move it (proves the thread was a candidate)
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &h) == NM_OK);
        const bool relocated = rip_of_parked() != inside && ht::threads_relocated.load() > relocated_before;
        CHECK(SetThreadContext(parked, &saved)); // back to its own start before the trampoline can go away
        CHECK(f.engine.remove(h) == NM_OK);
        SetEvent(pev);
        ResumeThread(parked);
        WaitForSingleObject(parked, INFINITE);
        WaitForSingleObject(parked2, INFINITE);
        CloseHandle(parked);
        CloseHandle(parked2);
        CloseHandle(pev);
        CHECK(stayed);
        CHECK(relocated);
    }

    // A thread NtGetNextThread cannot open (empty DACL) is skipped silently; the kernel thread list catches it.
    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(ev != nullptr);
    HANDLE hidden = CreateThread(nullptr, 0, &wait_event_thread, ev, 0, nullptr);
    CHECK(hidden != nullptr);
    SECURITY_DESCRIPTOR sd;
    CHECK(InitializeSecurityDescriptor(&sd, SECURITY_DESCRIPTOR_REVISION));
    CHECK(SetSecurityDescriptorDacl(&sd, TRUE, nullptr, FALSE));
    ACL empty_acl;
    CHECK(InitializeAcl(&empty_acl, sizeof(empty_acl), ACL_REVISION));
    CHECK(SetSecurityDescriptorDacl(&sd, TRUE, &empty_acl, FALSE));
    CHECK(SetKernelObjectSecurity(hidden, DACL_SECURITY_INFORMATION, &sd));
    const bool refused = install_fails_cleanly(f);
    SetEvent(ev);
    WaitForSingleObject(hidden, INFINITE);
    CloseHandle(hidden);
    CloseHandle(ev);
    CHECK(refused);
    CHECK(install_and_remove(f));

    f.engine.sweep_retired_now();
    HookEngine::free_exec_page(f.code_page, 4096);
#endif
    ++g_tests_passed;
    return 0;
}

// Threads the walk misses are frozen from the kernel's thread list. A thread that appears during the freeze (simulated
// by hiding from the walk a suspended thread parked inside the stolen bytes) must be suspended and moved like any
// other, and its own suspend count restored. A thread whose suspend count is already at MAXIMUM_SUSPEND_COUNT cannot be
// frozen and is not terminating, so the install must fail cleanly and log why.
int test_prologue_rewrite_late_and_unsuspendable_threads() {
#if defined(_WIN32)
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    namespace ht = nativemods::hook_test;
    PrologueFixture f;
    f.code_page = HookEngine::alloc_exec_page(4096);
    CHECK(f.code_page != nullptr);
    make_add7_function(f.code_page);
    f.target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(f.code_page));
    std::memcpy(f.original, f.code_page, sizeof(f.original));
    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(ev != nullptr);

    HANDLE late = CreateThread(nullptr, 0, &wait_event_thread, ev, CREATE_SUSPENDED, nullptr);
    CHECK(late != nullptr);
    CONTEXT saved{};
    saved.ContextFlags = CONTEXT_FULL;
    CHECK(GetThreadContext(late, &saved));
    CONTEXT parked = saved;
    const DWORD64 inside = static_cast<DWORD64>(f.target_addr) + 5; // a nop boundary in the stolen bytes
    parked.Rip = inside;
    CHECK(SetThreadContext(late, &parked));
    ht::hidden_tid.store(GetThreadId(late));
    const uint64_t relocated_before = ht::threads_relocated.load();
    nm_hook_handle_t h = NM_HOOK_INVALID;
    const nm_status_t st = f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                                   &g_unanchored_slot, &h);
    ht::hidden_tid.store(0);
    const DWORD64 late_rip = rip_of(late);
    const bool relocated = late_rip != inside && late_rip != 0 && ht::threads_relocated.load() > relocated_before;
    CHECK(SetThreadContext(late, &saved)); // back to its own start before the trampoline can go away
    if (st == NM_OK) CHECK(f.engine.remove(h) == NM_OK);
    const DWORD late_count = SuspendThread(late); // previous count: only the creation suspend
    ResumeThread(late);
    CHECK(st == NM_OK);
    CHECK(relocated);
    CHECK(late_count == 1);

    HANDLE stuck = CreateThread(nullptr, 0, &wait_event_thread, ev, CREATE_SUSPENDED, nullptr);
    CHECK(stuck != nullptr);
    int extra = 0;
    while (SuspendThread(stuck) != static_cast<DWORD>(-1) && extra < 1000) ++extra;
    const bool refused = install_fails_cleanly(f);
    const DWORD stuck_count = ResumeThread(stuck);
    for (int i = 0; i < extra; ++i) ResumeThread(stuck);
    std::string log(1 << 20, '\0');
    uint64_t next_seq = 0;
    log.resize(nativemods::logger_read_since(0, log.data(), log.size(), &next_seq));
    char expected[160];
    std::snprintf(expected, sizeof(expected), "[HOOK] Patching the prologue at 0x%llX failed",
                  static_cast<unsigned long long>(f.target_addr));
    CHECK(extra == 126); // MAXIMUM_SUSPEND_COUNT (127) minus the creation suspend
    CHECK(refused);
    CHECK(stuck_count == 127); // the failed install left its count as it was
    CHECK(log.find(std::string(expected) + ", target left as it was: SuspendThread failed on a live thread") !=
          std::string::npos);
    CHECK(install_and_remove(f));

    SetEvent(ev);
    for (HANDLE t : {late, stuck}) {
        ResumeThread(t);
        WaitForSingleObject(t, INFINITE);
        CloseHandle(t);
    }
    CloseHandle(ev);
    f.engine.sweep_retired_now();
    HookEngine::free_exec_page(f.code_page, 4096);
#endif
    ++g_tests_passed;
    return 0;
}

// Finding 5 measurement: time from the end of the freeze (all threads suspended) to their resume, per prologue rewrite with many threads alive.
int test_prologue_rewrite_freeze_time_with_many_threads() {
#if defined(_WIN32)
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    namespace ht = nativemods::hook_test;
    PrologueFixture f;
    f.code_page = HookEngine::alloc_exec_page(4096);
    CHECK(f.code_page != nullptr);
    make_add7_function(f.code_page);
    f.target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(f.code_page));
    std::memcpy(f.original, f.code_page, sizeof(f.original));

    constexpr int kThreads = 250;
    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(ev != nullptr);
    std::vector<HANDLE> threads;
    for (int i = 0; i < kThreads; ++i) {
        HANDLE t = CreateThread(nullptr, 64 * 1024, &wait_event_thread, ev, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr);
        if (t) threads.push_back(t);
    }
    bool ok = threads.size() == kThreads;
    uint64_t min_ns = UINT64_MAX, max_ns = 0, sum_ns = 0;
    uint32_t frozen = 0;
    constexpr int kRewrites = 20; // 10 installs + 10 removals
    for (int i = 0; i < kRewrites / 2 && ok; ++i) {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        ok = f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                     &g_unanchored_slot, &h) == NM_OK;
        if (!ok) break;
        for (int pass = 0; pass < 2; ++pass) {
            if (pass == 1) ok = f.engine.remove(h) == NM_OK;
            const uint64_t ns = ht::last_freeze_ns.load();
            min_ns = std::min(min_ns, ns);
            max_ns = std::max(max_ns, ns);
            sum_ns += ns;
            frozen = ht::last_frozen_threads.load();
        }
    }
    SetEvent(ev);
    for (HANDLE t : threads) {
        WaitForSingleObject(t, INFINITE);
        CloseHandle(t);
    }
    CloseHandle(ev);
    std::printf("[freeze-time] threads=%u rewrites=%d min=%.1fus avg=%.1fus max=%.1fus\n", frozen, kRewrites,
                static_cast<double>(min_ns) / 1000.0, static_cast<double>(sum_ns) / kRewrites / 1000.0,
                static_cast<double>(max_ns) / 1000.0);
    CHECK(ok);
    CHECK(frozen >= static_cast<uint32_t>(kThreads));
    f.engine.sweep_retired_now();
    HookEngine::free_exec_page(f.code_page, 4096);
#endif
    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
int test_wine_skips_thread_freeze_by_default() {
    using nativemods::HookEngine;
    namespace ht = nativemods::hook_test;
    CHECK(!ht::force_thread_freeze.load(std::memory_order_relaxed));

    PrologueFixture f;
    f.code_page = HookEngine::alloc_exec_page(4096);
    CHECK(f.code_page != nullptr);
    make_add7_function(f.code_page);
    f.target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(f.code_page));
    std::memcpy(f.original, f.code_page, sizeof(f.original));
    auto target_fn = reinterpret_cast<TailCheckFn>(f.code_page);
    CHECK(target_fn(10) == 17);

    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(ev != nullptr);
    HANDLE worker = CreateThread(nullptr, 0, &wait_event_thread, ev, 0, nullptr);
    CHECK(worker != nullptr);

    HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    const bool is_wine = ntdll != nullptr && GetProcAddress(ntdll, "wine_get_version") != nullptr;

    ht::last_frozen_threads.store(999u, std::memory_order_relaxed);
    std::atomic_ref<void*>(g_unanchored_slot).store(nullptr, std::memory_order_relaxed);
    nm_hook_handle_t h = NM_HOOK_INVALID;
    CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                  &g_unanchored_slot, &h) == NM_OK);
    const uint32_t frozen_on_install = ht::last_frozen_threads.load(std::memory_order_relaxed);
    CHECK(std::atomic_ref<void*>(g_unanchored_slot).load(std::memory_order_acquire) != nullptr);
    CHECK(std::memcmp(f.code_page, f.original, sizeof(f.original)) != 0);
    CHECK(target_fn(10) == 17);

    ht::last_frozen_threads.store(999u, std::memory_order_relaxed);
    CHECK(f.engine.remove(h) == NM_OK);
    const uint32_t frozen_on_remove = ht::last_frozen_threads.load(std::memory_order_relaxed);
    CHECK(std::memcmp(f.code_page, f.original, sizeof(f.original)) == 0);
    CHECK(target_fn(10) == 17);

    SetEvent(ev);
    WaitForSingleObject(worker, INFINITE);
    CloseHandle(worker);
    CloseHandle(ev);

    if (is_wine) {
        CHECK(frozen_on_install == 0u);
        CHECK(frozen_on_remove == 0u);
    } else {
        CHECK(frozen_on_install >= 1u);
        CHECK(frozen_on_remove >= 1u);
    }

    // InlineBody (both entry-only and body-edit) must also install, honor active-call drain, and remove cleanly
    // under Wine's default non-freezing bypass as well as on native Windows.
    {
        std::atomic<uint32_t> active{0};
        const HookEngine::InlineBody entry{{}, {}, &active};
        nm_hook_handle_t eh = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &eh, &entry) == NM_OK);
        CHECK(target_fn(10) == 17);
        active.store(1);
        CHECK(f.engine.remove(eh) == NM_ERR_ALLOC_FAILED);
        active.store(0);
        CHECK(f.engine.remove(eh) == NM_OK);
        CHECK(std::memcmp(f.code_page, f.original, sizeof(f.original)) == 0);

        auto* code = static_cast<uint8_t*>(f.code_page);
        const uint8_t b1 = 0x41, b2 = 0x42;
        const HookEngine::InlineBody body{{f.target_addr + 32, &b1, 1}, {f.target_addr + 64, &b2, 1}, &active};
        nm_hook_handle_t bh = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &bh, &body) == NM_OK);
        CHECK(code[32] == b1 && code[64] == b2);
        active.store(1);
        CHECK(f.engine.remove(bh) == NM_ERR_ALLOC_FAILED);
        CHECK(code[32] == b1 && code[64] == b2);
        active.store(0);
        CHECK(f.engine.remove(bh) == NM_OK);
        CHECK(code[32] == 0 && code[64] == 0 && std::memcmp(f.code_page, f.original, sizeof(f.original)) == 0);
    }

    // Wine/Proton partial-install recovery with body_active != nullptr and has_body_edits = true:
    // (a) mixed original/pending_patch state recovers cleanly,
    // (b) foreign byte (neither original nor pending_patch) is rejected,
    // (c) target == original_bytes with target_bytes_touched succeeds without error.
    {
        ScopedAssumeWine assume_wine;

        auto* code = static_cast<uint8_t*>(f.code_page);
        std::vector<uint8_t> orig_full(code, code + 65);
        std::atomic<uint32_t> active{0};
        const uint8_t b1 = 0x41, b2 = 0x42;
        const HookEngine::InlineBody body{{f.target_addr + 32, &b1, 1}, {f.target_addr + 64, &b2, 1}, &active};

        // (a) Mixed state: entry bytes reverted to original, body edits still present.
        nm_hook_handle_t bh = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &bh, &body) == NM_OK);
        CHECK(code[32] == b1 && code[64] == b2);
        std::memcpy(code, orig_full.data(), 16);
        CHECK(f.engine.remove(bh) == NM_OK);
        CHECK(std::memcmp(code, orig_full.data(), orig_full.size()) == 0);

        // (b) Foreign byte: must be rejected without clobbering unrelated bytes.
        bh = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &bh, &body) == NM_OK);
        code[32] = 0xEE;
        CHECK(f.engine.remove(bh) == NM_ERR_ALLOC_FAILED);
        CHECK(code[32] == 0xEE);
        code[32] = b1;
        CHECK(f.engine.remove(bh) == NM_OK);
        CHECK(std::memcmp(code, orig_full.data(), orig_full.size()) == 0);

        // (c) All bytes equal original_bytes (e.g., after a rolled-back partial install).
        bh = NM_HOOK_INVALID;
        CHECK(f.engine.install_inline(f.target_addr, nullptr, reinterpret_cast<void*>(&unanchored_detour),
                                      &g_unanchored_slot, &bh, &body) == NM_OK);
        std::memcpy(code, orig_full.data(), orig_full.size());
        CHECK(f.engine.remove(bh) == NM_OK);
        CHECK(std::memcmp(code, orig_full.data(), orig_full.size()) == 0);
    }

    f.engine.sweep_retired_now();
    HookEngine::free_exec_page(f.code_page, 4096);
    ++g_tests_passed;
    return 0;
}
#endif

namespace {
// Detour for the publish-order test: reads its original from the slot the engine published into.
std::atomic<int> g_pub_detour_hits{0};
void**           g_pub_slot = nullptr;
int pub_detour(int x) {
    g_pub_detour_hits.fetch_add(1);
    const auto orig = reinterpret_cast<TestAddFn>(std::atomic_ref<void*>(*g_pub_slot).load(std::memory_order_acquire));
    return orig ? orig(x) + 7 : -1;
}

#if defined(_WIN32)
// The out slot lives on a read-only page: the engine's store into it faults, and this handler checks that the
// hook is not live yet at that exact moment, then makes the page writable and lets the store complete.
struct PublishGuard {
    uint8_t* page = nullptr;
    bool (*not_live_yet)() = nullptr;
    int  faults = 0;
    int  live_at_publish = 0;
};
PublishGuard g_publish_guard;

LONG CALLBACK publish_guard_veh(EXCEPTION_POINTERS* ep) {
    const EXCEPTION_RECORD* rec = ep->ExceptionRecord;
    if (rec->ExceptionCode != EXCEPTION_ACCESS_VIOLATION || rec->NumberParameters < 2 || rec->ExceptionInformation[0] != 1) {
        return EXCEPTION_CONTINUE_SEARCH;
    }
    auto* addr = reinterpret_cast<uint8_t*>(rec->ExceptionInformation[1]);
    if (g_publish_guard.page == nullptr || addr < g_publish_guard.page || addr >= g_publish_guard.page + 4096) {
        return EXCEPTION_CONTINUE_SEARCH;
    }
    ++g_publish_guard.faults;
    if (!g_publish_guard.not_live_yet()) ++g_publish_guard.live_at_publish;
    DWORD old = 0;
    VirtualProtect(g_publish_guard.page, 4096, PAGE_READWRITE, &old);
    return EXCEPTION_CONTINUE_EXECUTION;
}

void* g_guard_vt[2] = {nullptr, nullptr};
TestAddFn g_guard_inline_target = nullptr;
bool vt_not_live_yet() { return reinterpret_cast<TestAddFn>(g_guard_vt[1])(10) == 20 && g_pub_detour_hits.load() == 0; }
bool inline_not_live_yet() { return g_guard_inline_target(10) == 17 && g_pub_detour_hits.load() == 0; }

void* guarded_slot_page() {
    void* page = VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    return page;
}
void arm_publish_guard(void* page, bool (*not_live_yet)()) {
    std::memset(page, 0, 4096);
    g_publish_guard.page = static_cast<uint8_t*>(page);
    g_publish_guard.not_live_yet = not_live_yet;
    g_publish_guard.faults = 0;
    g_publish_guard.live_at_publish = 0;
    DWORD old = 0;
    VirtualProtect(page, 4096, PAGE_READONLY, &old);
}
#endif
} // namespace

// The engine release-stores the original into the caller's out slot (the storage the detour reads) and only then
// links the detour. Deterministic counterpart of the stress test above: on Windows the slot sits on a read-only
// page, so the engine's store faults and a vectored handler checks at that moment that the target still reaches
// the original.
int test_hook_publish_before_live() {
    using nativemods::HookEngine;
    HookEngine engine;
#if defined(_WIN32)
    void* guard_page = guarded_slot_page();
    CHECK(guard_page != nullptr);
    void* veh = AddVectoredExceptionHandler(1, &publish_guard_veh);
    CHECK(veh != nullptr);
    void** slot = static_cast<void**>(guard_page);
#else
    void* plain_slot = nullptr;
    void** slot = &plain_slot;
#endif
    g_pub_slot = slot;

    // vtable slot
#if defined(_WIN32)
    void** vt = g_guard_vt;
    arm_publish_guard(guard_page, &vt_not_live_yet);
#else
    void* vt[2] = {nullptr, nullptr};
#endif
    vt[1] = reinterpret_cast<void*>(&vtable_orig_fn);
    g_pub_detour_hits.store(0);
    nm_hook_handle_t h = NM_HOOK_INVALID;
    CHECK(engine.install_vtable(vt, 1u, reinterpret_cast<void*>(&pub_detour), slot, &h) == NM_OK);
#if defined(_WIN32)
    CHECK(g_publish_guard.faults == 1);
    CHECK(g_publish_guard.live_at_publish == 0);
#endif
    CHECK(*slot != nullptr);
    CHECK(reinterpret_cast<TestAddFn>(vt[1])(10) == 27);
    CHECK(g_pub_detour_hits.load() == 1);
    CHECK(engine.remove(h) == NM_OK);
    CHECK(vt[1] == reinterpret_cast<void*>(&vtable_orig_fn));

    // inline: same 15-byte stolen prologue as the stress tests, then lea eax, [arg + 7] ; ret
    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    make_add7_function(code_page);
    auto target_fn = reinterpret_cast<TestAddFn>(code_page);
    CHECK(target_fn(10) == 17);
#if defined(_WIN32)
    g_guard_inline_target = target_fn;
    arm_publish_guard(guard_page, &inline_not_live_yet);
#else
    *slot = nullptr;
#endif
    g_pub_detour_hits.store(0);
    CHECK(engine.install_inline(static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page)), nullptr,
                                reinterpret_cast<void*>(&pub_detour), slot, &h) == NM_OK);
#if defined(_WIN32)
    CHECK(g_publish_guard.faults == 1);
    CHECK(g_publish_guard.live_at_publish == 0);
    g_publish_guard.page = nullptr;
    RemoveVectoredExceptionHandler(veh);
#endif
    CHECK(*slot != nullptr);
    CHECK(target_fn(10) == 24);
    CHECK(g_pub_detour_hits.load() == 1);
    CHECK(engine.remove(h) == NM_OK);
    engine.sweep_retired_now();
    CHECK(target_fn(10) == 17);
    HookEngine::free_exec_page(code_page, 4096);
#if defined(_WIN32)
    VirtualFree(guard_page, 0, MEM_RELEASE);
#endif
    ++g_tests_passed;
    return 0;
}

namespace {
int g_alloc_chain_hits = 0;
void NM_CALL alloc_chain_cb(nm_hook_context_t*, void*) { ++g_alloc_chain_hits; }
int alloc_raw_detour(int x) {
    const auto orig = reinterpret_cast<TestAddFn>(std::atomic_ref<void*>(*g_pub_slot).load(std::memory_order_acquire));
    return orig ? orig(x) + 100 : -1;
}
} // namespace

// Every allocation an install makes is failed in turn (operator new throws on the Nth call). Each install must
// then return NM_ERR_ALLOC_FAILED with nothing live (target bytes / vtable slot untouched, out slot not written),
// never let the exception out (the functions are noexcept, so an escaping one terminates the run), and the
// engine must stay usable.
int test_hook_install_alloc_failure_rolls_back() {
    using nativemods::HookEngine;
    HookEngine engine;
    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    make_add7_function(code_page);
    auto target_fn = reinterpret_cast<TestAddFn>(code_page);
    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page));
    uint8_t original[19];
    std::memcpy(original, code_page, sizeof(original));
    void* vt[2] = {nullptr, reinterpret_cast<void*>(&vtable_orig_fn)};
    void* out = nullptr;
    g_pub_slot = &out;

    for (int kind = 0; kind < 4; ++kind) {
        bool completed = false;
        int injected_failures = 0;
        for (long n = 0; n < 1000 && !completed; ++n) {
            out = nullptr;
            g_alloc_chain_hits = 0;
            nm_hook_handle_t h = NM_HOOK_INVALID;
            t_fail_alloc_in = n;
            nm_status_t st = NM_OK;
            switch (kind) {
            case 0: st = engine.install_inline(target_addr, nullptr, reinterpret_cast<void*>(&alloc_raw_detour), &out, &h); break;
            case 1: st = engine.install_vtable(vt, 1u, reinterpret_cast<void*>(&alloc_raw_detour), &out, &h); break;
            case 2: st = engine.install_inline_chain(target_addr, nullptr, NM_HOOK_PHASE_PRE, 0, &alloc_chain_cb, nullptr, &h); break;
            default: st = engine.install_vtable_chain(vt, 1u, NM_HOOK_PHASE_PRE, 0, &alloc_chain_cb, nullptr, &h); break;
            }
            const bool budget_hit = t_fail_alloc_in < 0;
            t_fail_alloc_in = -1;
            const bool is_vt = (kind == 1 || kind == 3);
            const int  expect_orig = is_vt ? 20 : 17;
            auto call = [&] { return is_vt ? reinterpret_cast<TestAddFn>(vt[1])(10) : target_fn(10); };
            if (st != NM_OK) {
                CHECK(st == NM_ERR_ALLOC_FAILED);
                CHECK(budget_hit);
                CHECK(h == NM_HOOK_INVALID);
                CHECK(out == nullptr);
                CHECK(std::memcmp(code_page, original, sizeof(original)) == 0);
                CHECK(vt[1] == reinterpret_cast<void*>(&vtable_orig_fn));
                CHECK(call() == expect_orig);
                CHECK(g_alloc_chain_hits == 0);
                ++injected_failures;
                continue;
            }
            CHECK(h != NM_HOOK_INVALID);
            if (kind < 2) {
                CHECK(out != nullptr);
                CHECK(call() == expect_orig + 100);
            } else {
                CHECK(call() == expect_orig);
                CHECK(g_alloc_chain_hits == 1);
            }
            CHECK(engine.remove(h) == NM_OK);
            engine.sweep_retired_now();
            CHECK(std::memcmp(code_page, original, sizeof(original)) == 0);
            CHECK(vt[1] == reinterpret_cast<void*>(&vtable_orig_fn));
            CHECK(call() == expect_orig);
            completed = !budget_hit; // every allocation of the install succeeded
        }
        std::printf("[alloc-failure] kind=%d injected_failures=%d\n", kind, injected_failures);
        CHECK(completed);
        CHECK(injected_failures > 0);
    }
    HookEngine::free_exec_page(code_page, 4096);
    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
namespace {
uint32_t* g_vk_export_entry = nullptr;
uint32_t  g_vk_export_orig_rva = 0;
int NM_CALL vk_test_replacement(int x) { return x; }
bool vk_export_not_redirected_yet() { return *g_vk_export_entry == g_vk_export_orig_rva; }

uint32_t* find_export_entry(HMODULE mod, const char* name) {
    const auto base = reinterpret_cast<uintptr_t>(mod);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<size_t>(dos->e_lfanew));
    const IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    if (dir.VirtualAddress == 0) return nullptr;
    const auto* exp = reinterpret_cast<const IMAGE_EXPORT_DIRECTORY*>(base + dir.VirtualAddress);
    const auto* names = reinterpret_cast<const uint32_t*>(base + exp->AddressOfNames);
    const auto* ordinals = reinterpret_cast<const uint16_t*>(base + exp->AddressOfNameOrdinals);
    auto* funcs = reinterpret_cast<uint32_t*>(base + exp->AddressOfFunctions);
    for (uint32_t i = 0; i < exp->NumberOfNames; ++i) {
        if (std::strcmp(reinterpret_cast<const char*>(base + names[i]), name) == 0) return &funcs[ordinals[i]];
    }
    return nullptr;
}
} // namespace

extern "C" __declspec(dllexport) int NM_CALL nm_test_vk_export(int x) { return x + 1; }
#endif

// The Vulkan overlay patches vkGetInstanceProcAddr in vulkan-1.dll's export table; a thread that resolves the export
// right after calls wrap_gipa, which reads real_gipa. real_gipa must therefore be stored before the entry changes.
// Same read-only-page technique as test_hook_publish_before_live, on an export of this test executable.
int test_vulkan_export_original_stored_before_redirect() {
#if defined(_WIN32)
    HMODULE self = GetModuleHandleW(nullptr);
    g_vk_export_entry = find_export_entry(self, "nm_test_vk_export");
    CHECK(g_vk_export_entry != nullptr);
    g_vk_export_orig_rva = *g_vk_export_entry;

    void* guard_page = guarded_slot_page();
    CHECK(guard_page != nullptr);
    void* veh = AddVectoredExceptionHandler(1, &publish_guard_veh);
    CHECK(veh != nullptr);
    arm_publish_guard(guard_page, &vk_export_not_redirected_yet);
    auto* real = static_cast<std::atomic<void*>*>(guard_page); // zeroed page: a null atomic<void*>
    const bool patched = nativemods::overlay::vulkan_patch_pe_export_for_test(
        self, "nm_test_vk_export", reinterpret_cast<void*>(&vk_test_replacement), *real);
    g_publish_guard.page = nullptr;
    RemoveVectoredExceptionHandler(veh);
    const uint32_t patched_rva = *g_vk_export_entry;

    // Put the export back before checking, so a failure leaves no redirected entry behind.
    DWORD old = 0;
    if (VirtualProtect(g_vk_export_entry, sizeof(uint32_t), PAGE_READWRITE, &old)) {
        *g_vk_export_entry = g_vk_export_orig_rva;
        VirtualProtect(g_vk_export_entry, sizeof(uint32_t), old, &old);
    }
    CHECK(patched);
    CHECK(patched_rva != g_vk_export_orig_rva);
    CHECK(g_publish_guard.faults == 1);
    CHECK(g_publish_guard.live_at_publish == 0);
    CHECK(real->load() == reinterpret_cast<void*>(&nm_test_vk_export));
    VirtualFree(guard_page, 0, MEM_RELEASE);
#endif
    ++g_tests_passed;
    return 0;
}

// Virtual focus redirects only the given module's USER32 imports. This test exe imports all four, so calls made
// from here must see the fake window while it is on, and the real answers again once it is off.
#if defined(_WIN32)
// Separate non-inlined callers so each call reloads the import slot instead of reusing an earlier load.
#if defined(_MSC_VER)
#define VF_NOIPA __declspec(noinline)
#else
#define VF_NOIPA __attribute__((noipa))
#endif
VF_NOIPA HWND vf_call_foreground() { return GetForegroundWindow(); }
VF_NOIPA HWND vf_call_active() { return GetActiveWindow(); }
VF_NOIPA HWND vf_call_focus() { return GetFocus(); }
VF_NOIPA BOOL vf_call_set_foreground_null() { return SetForegroundWindow(nullptr); }
#if !defined(_MSC_VER)
// The test exe's own import slot for GetFocus (named __imp_<function> by MinGW; not checked with MSVC).
extern "C" void* __imp_GetFocus;
HWND WINAPI vf_foreign_get_focus() { return reinterpret_cast<HWND>(static_cast<uintptr_t>(0x7E7E0u)); }
bool vf_store_import(void** slot, void* value) {
    DWORD old_prot = 0;
    if (!VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old_prot)) return false;
    *slot = value;
    VirtualProtect(slot, sizeof(void*), old_prot, &old_prot);
    return true;
}
#endif

// Records what reaches the game's own window procedure behind the overlay subclass.
std::vector<std::pair<UINT, WPARAM>> g_vf_seen;
LRESULT CALLBACK vf_record_proc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    if (msg == WM_ACTIVATE || msg == WM_ACTIVATEAPP || msg == WM_KILLFOCUS) {
        g_vf_seen.emplace_back(msg, wparam);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wparam, lparam);
}
WNDPROC g_vf_next = nullptr;
LRESULT CALLBACK vf_third_party_proc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    return CallWindowProcW(g_vf_next, hwnd, msg, wparam, lparam);
}
// A subclass that answers LECE's virtual-focus message itself instead of passing it on.
LRESULT CALLBACK vf_swallow_ctl_proc(HWND hwnd, UINT msg, WPARAM wparam, LPARAM lparam) {
    if (msg == WM_APP + 0x44u) return 0;
    return CallWindowProcW(g_vf_next, hwnd, msg, wparam, lparam);
}
#endif

int g_xi_calls = 0;
uint32_t g_xi_answer = nativemods::kXInputErrorNotConnected;
uint32_t xi_fake_get_state(uint32_t, void*) {
    ++g_xi_calls;
    return g_xi_answer;
}

int test_xinput_throttle_caches_not_connected_slots() {
    using namespace nativemods;
    XInputThrottle t;
    // A missing pad is asked once, then answered from the cache until the recheck time.
    CHECK(t.get_state(0, nullptr, 1000, &xi_fake_get_state) == kXInputErrorNotConnected && g_xi_calls == 1);
    CHECK(t.get_state(0, nullptr, 1000 + kXInputRecheckMs - 1, &xi_fake_get_state) == kXInputErrorNotConnected);
    CHECK(g_xi_calls == 1);
    // Each slot has its own cache.
    CHECK(t.get_state(1, nullptr, 1000, &xi_fake_get_state) == kXInputErrorNotConnected && g_xi_calls == 2);
    // A pad plugged in is found at the recheck, and a connected pad is always asked.
    g_xi_answer = 0;
    CHECK(t.get_state(0, nullptr, 1000 + kXInputRecheckMs, &xi_fake_get_state) == 0 && g_xi_calls == 3);
    CHECK(t.get_state(0, nullptr, 1000 + kXInputRecheckMs, &xi_fake_get_state) == 0 && g_xi_calls == 4);
    // Other errors are not cached; out-of-range slots always go through.
    g_xi_answer = 5;
    CHECK(t.get_state(2, nullptr, 0, &xi_fake_get_state) == 5u && t.get_state(2, nullptr, 0, &xi_fake_get_state) == 5u);
    CHECK(g_xi_calls == 6);
    g_xi_answer = kXInputErrorNotConnected;
    CHECK(t.get_state(7, nullptr, 0, &xi_fake_get_state) == kXInputErrorNotConnected);
    CHECK(t.get_state(7, nullptr, 0, &xi_fake_get_state) == kXInputErrorNotConnected && g_xi_calls == 8);
    // reset asks again.
    CHECK(t.get_state(3, nullptr, 0, &xi_fake_get_state) == kXInputErrorNotConnected && g_xi_calls == 9);
    t.reset();
    CHECK(t.get_state(3, nullptr, 0, &xi_fake_get_state) == kXInputErrorNotConnected && g_xi_calls == 10);

#if defined(_WIN32)
    // Opt-out: 0 / false / off (any case) turn it off; unset or anything else keeps it on.
    wchar_t saved_env[64] = {};
    const DWORD saved_len = GetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", saved_env, 64);
    SetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", nullptr);
    CHECK(xinput_throttle_enabled_by_env());
    for (const wchar_t* off : {L"0", L"false", L"OFF"}) {
        SetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", off);
        CHECK(!xinput_throttle_enabled_by_env());
    }
    SetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", L"1");
    CHECK(xinput_throttle_enabled_by_env());
    SetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", saved_len > 0 && saved_len < 64 ? saved_env : nullptr);

    // Live: the hooked export gives the same answers as the stock one for every slot.
    HMODULE m = LoadLibraryExW(L"xinput1_4.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (m) {
        using GetStateFn = DWORD(WINAPI*)(DWORD, void*);
        auto* fn = reinterpret_cast<GetStateFn>(reinterpret_cast<void*>(GetProcAddress(m, "XInputGetState")));
        CHECK(fn != nullptr);
        unsigned char st[16];
        DWORD before[4];
        for (DWORD i = 0; i < 4; ++i) before[i] = fn(i, st);
        {
            HookEngine hooks;
            CHECK(xinput_throttle_install(hooks));
            const uint64_t calls0 = xinput_throttle_real_calls_for_test();
            const ULONGLONG t0 = GetTickCount64();
            for (int round = 0; round < 3; ++round) {
                for (DWORD i = 0; i < 4; ++i) CHECK(fn(i, st) == before[i]);
            }
            // Within one recheck period a missing pad reaches the real export once; a connected one every round.
            if (GetTickCount64() - t0 < kXInputRecheckMs) {
                uint64_t expected = 0;
                for (DWORD i = 0; i < 4; ++i) expected += before[i] == kXInputErrorNotConnected ? 1 : 3;
                CHECK(xinput_throttle_real_calls_for_test() - calls0 == expected);
            }
        }
        for (DWORD i = 0; i < 4; ++i) CHECK(fn(i, st) == before[i]); // hook removed with the engine
        FreeLibrary(m);
    }
#endif
    std::printf("  [OK] xinput throttle\n");
    ++g_tests_passed;
    return 0;
}

int test_virtual_focus_redirects_and_restores_module_imports() {
#if defined(_WIN32)
    using namespace nativemods::overlay;
    struct Off { ~Off() { virtual_focus_disable(); } } off; // a failed CHECK must not leave the imports patched
    HMODULE self = GetModuleHandleW(nullptr);
    auto* fake = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x5A5A0u));
    CHECK(vf_call_foreground() != fake);
    CHECK(!virtual_focus_active());

    CHECK(virtual_focus_enable(self, fake) == 4u);
    CHECK(virtual_focus_enable(self, fake) == 4u); // second call patches nothing twice
    CHECK(virtual_focus_active());
    CHECK(vf_call_foreground() == fake);
    CHECK(vf_call_active() == fake);
    CHECK(vf_call_focus() == fake);
    CHECK(vf_call_set_foreground_null() == TRUE); // real call fails for a null window

    CHECK(virtual_focus_disable() == 4u);
    CHECK(!virtual_focus_active());
    CHECK(vf_call_foreground() != fake);
    CHECK(vf_call_active() != fake);
    CHECK(vf_call_focus() != fake);
    CHECK(vf_call_set_foreground_null() == FALSE);
    CHECK(virtual_focus_disable() == 0u);
    CHECK(virtual_focus_enable(nullptr, fake) == 0u);
    CHECK(!virtual_focus_active());

    // Enabling again for another window answers with the new one.
    auto* other = reinterpret_cast<HWND>(static_cast<uintptr_t>(0x6B6B0u));
    CHECK(virtual_focus_enable(self, fake) == 4u);
    CHECK(virtual_focus_enable(self, other) == 4u);
    CHECK(vf_call_focus() == other);

    // Deactivation messages for the game window are rewritten or swallowed; other windows are left alone.
    std::uintptr_t wp = FALSE;
    CHECK(!virtual_focus_filter_message(other, WM_ACTIVATEAPP, &wp) && wp == TRUE);
    wp = 0x00010000u | WA_INACTIVE;
    CHECK(virtual_focus_filter_message(other, WM_ACTIVATE, &wp));
    wp = WA_ACTIVE;
    CHECK(!virtual_focus_filter_message(other, WM_ACTIVATE, &wp) && wp == WA_ACTIVE);
    wp = 0;
    CHECK(virtual_focus_filter_message(other, WM_KILLFOCUS, &wp));
    CHECK(!virtual_focus_filter_message(fake, WM_KILLFOCUS, &wp));
    wp = FALSE;
    CHECK(!virtual_focus_filter_message(fake, WM_ACTIVATEAPP, &wp) && wp == FALSE);

#if !defined(_MSC_VER)
    // A slot someone re-hooked after us is kept on disable; our wrapper behind it forwards once off.
    void* const ours = __imp_GetFocus;
    void* const theirs = reinterpret_cast<void*>(&vf_foreign_get_focus);
    CHECK(vf_store_import(&__imp_GetFocus, theirs));
    CHECK(virtual_focus_disable() == 3u);
    CHECK(__imp_GetFocus == theirs);
    CHECK(reinterpret_cast<HWND(WINAPI*)()>(ours)() != other); // forwards to the real GetFocus
    CHECK(vf_store_import(&__imp_GetFocus, ours));
    // Our wrapper is back in the slot: a later enable reuses it and disable restores it.
    CHECK(virtual_focus_enable(self, fake) == 4u);
    CHECK(vf_call_focus() == fake);
#endif
    virtual_focus_disable();
    CHECK(vf_call_focus() != fake);

    // Destroying the window turns virtual focus off; a module without the imports leaves it off.
    CHECK(virtual_focus_enable(self, fake) == 4u);
    virtual_focus_window_destroyed(other);
    CHECK(virtual_focus_active());
    virtual_focus_window_destroyed(fake);
    CHECK(!virtual_focus_active());
    CHECK(vf_call_foreground() != fake);
    CHECK(virtual_focus_enable(GetModuleHandleW(L"kernel32.dll"), fake) == 0u);
    CHECK(!virtual_focus_active());

    // Through the overlay's window subclass on a real (hidden) window of this thread.
    WNDCLASSW wc{};
    wc.lpfnWndProc = vf_record_proc;
    wc.hInstance = self;
    wc.lpszClassName = L"LeceVirtualFocusTest";
    CHECK(RegisterClassW(&wc) != 0 || GetLastError() == ERROR_CLASS_ALREADY_EXISTS);
    HWND win = CreateWindowExW(0, wc.lpszClassName, L"", WS_OVERLAPPED, 0, 0, 64, 64, nullptr, nullptr, self, nullptr);
    CHECK(win != nullptr);
    HWND win2 = CreateWindowExW(0, wc.lpszClassName, L"", WS_OVERLAPPED, 0, 0, 64, 64, nullptr, nullptr, self, nullptr);
    CHECK(win2 != nullptr);
    struct Win {
        HWND h, h2;
        ~Win() {
            OverlayRuntime::instance().detach_window();
            OverlayRuntime::instance().reset_for_tests();
            DestroyWindow(h);
            DestroyWindow(h2);
        }
    } win_guard{win, win2};
    auto& rt = OverlayRuntime::instance();
    rt.attach_window(win);
    g_vf_seen.clear();
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    CHECK(virtual_focus_active());
    CHECK(vf_call_foreground() == win);
    // Turning it on tells the game at once that it is the active app.
    CHECK(g_vf_seen.size() == 1u && g_vf_seen[0].first == static_cast<UINT>(WM_ACTIVATEAPP) && g_vf_seen[0].second == TRUE);
    g_vf_seen.clear();
    SendMessageW(win, WM_ACTIVATE, WA_INACTIVE, 0);
    SendMessageW(win, WM_KILLFOCUS, 0, 0);
    SendMessageW(win, WM_ACTIVATEAPP, FALSE, 0);
    CHECK(g_vf_seen.size() == 1u && g_vf_seen[0].first == static_cast<UINT>(WM_ACTIVATEAPP) && g_vf_seen[0].second == TRUE);
    CHECK(rt.set_window_mode(6, 0, 0) == NM_ERR_INVALID_ARG);
    g_vf_seen.clear();
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0) == NM_OK);
    CHECK(!virtual_focus_active());
    // The hidden test window is never the real foreground: off delivers the deactivation it missed, synchronously.
    // WM_ACTIVATEAPP(FALSE) only when another process has the foreground (a console owned by this exe counts as ours).
    {
        DWORD fg_pid = 0;
        HWND fg = GetForegroundWindow();
        if (fg) GetWindowThreadProcessId(fg, &fg_pid);
        const bool other_app = !fg || fg_pid != GetCurrentProcessId();
        CHECK(g_vf_seen.size() == (other_app ? 2u : 1u));
        CHECK(g_vf_seen[0].first == static_cast<UINT>(WM_ACTIVATE) && LOWORD(g_vf_seen[0].second) == WA_INACTIVE);
        if (other_app) CHECK(g_vf_seen[1].first == static_cast<UINT>(WM_ACTIVATEAPP) && g_vf_seen[1].second == FALSE);
    }
    // From another thread the request is sent to the window thread and waited for. `before_pump` runs on this
    // (window) thread once the other thread is blocked in its send.
    auto from_other_thread = [&](int32_t mode, auto before_pump) {
        {
            // A thread that hasn't read its queue for a while looks hung to SMTO_ABORTIFHUNG (slow, loaded runs).
            MSG pm;
            while (PeekMessageW(&pm, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&pm);
        }
        std::atomic<int> result{-1000};
        std::thread caller([&] { result = rt.set_window_mode(mode, 0, 0); });
        for (int i = 0; i < 5000 && HIWORD(GetQueueStatus(QS_SENDMESSAGE)) == 0 && result.load() == -1000; ++i) {
            MsgWaitForMultipleObjects(0, nullptr, FALSE, 1, QS_SENDMESSAGE);
        }
        before_pump();
        MSG m;
        while (result.load() == -1000) {
            MsgWaitForMultipleObjects(0, nullptr, FALSE, 50, QS_ALLINPUT);
            while (PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&m);
        }
        caller.join();
        return result.load();
    };
    CHECK(from_other_thread(NM_OVERLAY_WIN_VIRTUAL_FOCUS, [] {}) == NM_OK);
    CHECK(vf_call_foreground() == win);
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0) == NM_OK);
    CHECK(!virtual_focus_active());
    // A request overtaken by a newer one (here: off on the window thread) reports a failure; the newer one wins.
    nm_status_t newer = NM_ERR_INVALID_ARG;
    CHECK(from_other_thread(NM_OVERLAY_WIN_VIRTUAL_FOCUS, [&] {
              newer = rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0);
          }) == NM_ERR_NOT_INITIALIZED);
    CHECK(newer == NM_OK);
    CHECK(!virtual_focus_active());
    // An off whose send times out (window thread busy past 2 s) fails, but is still applied once the thread pumps.
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    CHECK(virtual_focus_active());
    {
        // Join the caller without pumping messages so SendMessageTimeoutW deterministically times out and posts
        // kWmLeceVirtualFocus before the window thread pumps again.
        MSG pm;
        while (PeekMessageW(&pm, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&pm);
        std::atomic<int> timeout_result{-1000};
        std::thread caller([&] { timeout_result = rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0); });
        caller.join();
        CHECK(timeout_result.load() == NM_ERR_NOT_INITIALIZED);
        CHECK(virtual_focus_active());
        MSG m;
        while (PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&m);
        CHECK(!virtual_focus_active());
    }
    // A subclass above ours that doesn't pass our message on: off from another thread still ends virtual focus.
    g_vf_next = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(win, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(vf_swallow_ctl_proc)));
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK); // window thread: applied directly
    CHECK(virtual_focus_active());
    // An on that overtakes the unanswered off wins: the off reports a failure and leaves it on.
    nm_status_t newer_on = NM_ERR_INVALID_ARG;
    CHECK(from_other_thread(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, [&] {
              newer_on = rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0);
          }) == NM_ERR_NOT_INITIALIZED);
    CHECK(newer_on == NM_OK);
    CHECK(virtual_focus_active());
    g_vf_seen.clear();
    CHECK(from_other_thread(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, [] {}) == NM_OK);
    CHECK(!virtual_focus_active());
    {
        MSG m;
        while (PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&m);
    }
    // The game window is told it lost the activation (posted from the caller's thread), and that the app did when
    // another process has the foreground.
    {
        DWORD fg_pid = 0;
        HWND fg = GetForegroundWindow();
        if (fg) GetWindowThreadProcessId(fg, &fg_pid);
        const bool other_app = !fg || fg_pid != GetCurrentProcessId();
        CHECK(g_vf_seen.size() == (other_app ? 2u : 1u));
        CHECK(g_vf_seen[0].first == static_cast<UINT>(WM_ACTIVATE) && LOWORD(g_vf_seen[0].second) == WA_INACTIVE);
        if (other_app) CHECK(g_vf_seen[1].first == static_cast<UINT>(WM_ACTIVATEAPP) && g_vf_seen[1].second == FALSE);
    }
    // Unanswered on fails; virtual_focus_wanted_ stays true afterwards (every later step stores its own request first).
    CHECK(from_other_thread(NM_OVERLAY_WIN_VIRTUAL_FOCUS, [] {}) == NM_ERR_NOT_INITIALIZED);
    CHECK(!virtual_focus_active());
    SetWindowLongPtrW(win, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(g_vf_next));
    g_vf_seen.clear();
    SendMessageW(win, WM_KILLFOCUS, 0, 0);
    CHECK(g_vf_seen.size() == 1u); // off: the game sees real focus changes again
    // Subclassing another window ends virtual focus: it would keep answering with the old one.
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    rt.attach_window(win2);
    CHECK(!virtual_focus_active());
    CHECK(vf_call_foreground() != win);
    rt.attach_window(win);
    // Detaching the subclass ends virtual focus too: nothing could turn it off afterwards.
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    rt.detach_window();
    CHECK(!virtual_focus_active());
    CHECK(vf_call_foreground() != win);
    // A request still queued for a window we no longer subclass changes nothing, even while one is wanted.
    CHECK(rt.handle_virtual_focus_message(win) == 0u);
    CHECK(!virtual_focus_active());
    rt.attach_window(win2);
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    CHECK(rt.handle_virtual_focus_message(win) == 0u);
    CHECK(vf_call_foreground() == win2);
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0) == NM_OK);
    CHECK(!virtual_focus_active());
    // A third-party subclass above ours keeps our entry (and overlay_wndproc) in the chain after detach; a request
    // after that (e.g. after shutdown) must still not turn it on.
    rt.attach_window(win);
    g_vf_next = reinterpret_cast<WNDPROC>(SetWindowLongPtrW(win, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(vf_third_party_proc)));
    rt.detach_window();
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_ERR_NOT_INITIALIZED);
    CHECK(!virtual_focus_active());
    CHECK(vf_call_foreground() != win);
    SetWindowLongPtrW(win, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(g_vf_next)); // our proc on top again
    // Attaching again to that window (its entry was kept) makes it ours again.
    rt.attach_window(win);
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS, 0, 0) == NM_OK);
    CHECK(vf_call_foreground() == win);
    CHECK(rt.set_window_mode(NM_OVERLAY_WIN_VIRTUAL_FOCUS_OFF, 0, 0) == NM_OK);
    CHECK(!virtual_focus_active());
#endif
    ++g_tests_passed;
    return 0;
}

int test_multichain_expected_bytes_longer_than_stolen() {
    using nativemods::HookEngine;
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // Synthesize a function whose exact stolen_len is 15 bytes (12x NOP + 3B `mov rax, rax`),
    // followed by 4 live unpatched tail bytes (`lea eax, [arg0 + 7] ; ret`), mirroring
    // frame.ingame_state_leave (15B stolen prologue, 16B+ expectedBytes).
    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    auto* code = static_cast<uint8_t*>(code_page);
    std::memset(code, 0x90, 12);
    code[12] = 0x48u; // mov rax, rax (3 bytes -> total stolen_len == 15)
    code[13] = 0x89u;
    code[14] = 0xC0u;
#if defined(_WIN32)
    // lea eax, [rcx + 7] ; ret
    code[15] = 0x8Du; code[16] = 0x41u; code[17] = 0x07u; code[18] = 0xC3u;
    const char* kFullHex         = "9090909090909090909090904889c08d4107c3";
    const char* kWildcardCross   = "9090909090909090909090904889????4107c3";
    const char* kBadPrefixByte0  = "9190909090909090909090904889c08d4107c3";
    const char* kBadPrefixByte14 = "9090909090909090909090904889c18d4107c3";
    const char* kBadTailByte15   = "9090909090909090909090904889c08e4107c3";
    const char* kBadTailByte18   = "9090909090909090909090904889c08d4107c2";
    const char* kBadHexTail      = "9090909090909090909090904889c08d4107zz";
    FlushInstructionCache(GetCurrentProcess(), code_page, 4096);
#else
    // lea eax, [rdi + 7] ; ret
    code[15] = 0x8Du; code[16] = 0x47u; code[17] = 0x07u; code[18] = 0xC3u;
    const char* kFullHex         = "9090909090909090909090904889c08d4707c3";
    const char* kWildcardCross   = "9090909090909090909090904889????4707c3";
    const char* kBadPrefixByte0  = "9190909090909090909090904889c08d4707c3";
    const char* kBadPrefixByte14 = "9090909090909090909090904889c18d4707c3";
    const char* kBadTailByte15   = "9090909090909090909090904889c08e4707c3";
    const char* kBadTailByte18   = "9090909090909090909090904889c08d4707c2";
    const char* kBadHexTail      = "9090909090909090909090904889c08d4707zz";
    __builtin___clear_cache(static_cast<char*>(code_page), static_cast<char*>(code_page) + 4096);
#endif

    CHECK(HookEngine::compute_stolen_length(code, HookEngine::kAbsJumpSize) == 15u);
    auto target_fn = reinterpret_cast<TailCheckFn>(code_page);
    CHECK(target_fn(10) == 17);

    const uint64_t target_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page));
    auto pre_cb = [](nm_hook_context_t* ctx, void*) { ctx->args[0] += 3; };
    auto post_cb1 = [](nm_hook_context_t* ctx, void*) { ctx->return_value += 100; };
    auto post_cb2 = [](nm_hook_context_t* ctx, void*) { ctx->return_value += 20; };

    nm_hook_handle_t h1 = NM_HOOK_INVALID;
    nm_hook_handle_t h2 = NM_HOOK_INVALID;
    nm_hook_handle_t h3 = NM_HOOK_INVALID;
    nm_hook_handle_t h_bad = NM_HOOK_INVALID;
    nm_hook_handle_t h_raw = NM_HOOK_INVALID;

    // 1st chain hook attaches cleanly with 19-byte expected_hex (> 15B stolen_len)
    CHECK(nm_install_inline_chain_hook(target_addr, kFullHex, NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &h1) == NM_OK);
    CHECK(h1 != NM_HOOK_INVALID);

    // 2nd chain hook on already-chained target with same 19-byte expected_hex MUST succeed!
    CHECK(nm_install_inline_chain_hook(target_addr, kFullHex, NM_HOOK_PHASE_POST, 0, post_cb1, nullptr, &h2) == NM_OK);
    CHECK(h2 != NM_HOOK_INVALID);

    // 3rd chain hook with wildcards straddling the stolen/tail boundary (bytes 14 & 15) MUST succeed!
    CHECK(nm_install_inline_chain_hook(target_addr, kWildcardCross, NM_HOOK_PHASE_POST, 1, post_cb2, nullptr, &h3) == NM_OK);
    CHECK(h3 != NM_HOOK_INVALID);

    // Real mismatches in either saved prefix [0..14] or live unpatched tail [15..18] MUST be rejected!
    CHECK(nm_install_inline_chain_hook(target_addr, kBadPrefixByte0, NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_BYTE_MISMATCH);
    CHECK(nm_install_inline_chain_hook(target_addr, kBadPrefixByte14, NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_BYTE_MISMATCH);
    CHECK(nm_install_inline_chain_hook(target_addr, kBadTailByte15, NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_BYTE_MISMATCH);
    CHECK(nm_install_inline_chain_hook(target_addr, kBadTailByte18, NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_BYTE_MISMATCH);
    // Malformed hex on already-chained target MUST return NM_ERR_INVALID_ARG
    CHECK(nm_install_inline_chain_hook(target_addr, "909", NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_INVALID_ARG);
    CHECK(nm_install_inline_chain_hook(target_addr, kBadHexTail, NM_HOOK_PHASE_POST, 2, post_cb2, nullptr, &h_bad) == NM_ERR_INVALID_ARG);

    // Raw inline detour attaching to the same already-chained target with 19-byte expected_hex MUST also succeed
    void* raw_tramp = nullptr;
    g_tail_check_raw_hits.store(0, std::memory_order_relaxed);
    CHECK(nm_install_inline_hook_at(target_addr, kFullHex, reinterpret_cast<void*>(&tail_check_raw_detour), &raw_tramp, &h_raw) == NM_OK);
    CHECK(raw_tramp != nullptr && h_raw != NM_HOOK_INVALID);
    g_tail_check_tramp.store(reinterpret_cast<TailCheckFn>(raw_tramp), std::memory_order_release);

    // End-to-end call: ((10 + 3) + 7) + 100 + 20 + 1000 = 1140
    CHECK(target_fn(10) == 1140);
    CHECK(g_tail_check_raw_hits.load(std::memory_order_relaxed) == 1);

    CHECK(nm_remove_hook(h_raw) == NM_OK);
    CHECK(nm_remove_hook(h3) == NM_OK);
    CHECK(nm_remove_hook(h2) == NM_OK);
    CHECK(nm_remove_hook(h1) == NM_OK);
    g_tail_check_tramp.store(nullptr, std::memory_order_release);
    CHECK(target_fn(10) == 17);

    CHECK(nm_shutdown() == NM_OK);
    HookEngine::free_exec_page(code_page, 4096);
    ++g_tests_passed;
    return 0;
}

int test_ten_arg_raw_inline_detour() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    const uint64_t args[10] = {
        0x1000000000000001ull,
        0x2000000000000002ull,
        0x3000000000000003ull,
        0x4000000000000004ull,
        0x0000000500000005ull,
        0x0000000600000006ull,
        0x0000000700000007ull,
        0x0000000800000008ull,
        0x0000000900000009ull,
        0x0000000A0000000Aull,
    };
    const uint64_t expected_ret =
        args[0] * 1ull + args[1] * 3ull + args[2] * 7ull + args[3] * 11ull +
        args[4] * 13ull + args[5] * 17ull + args[6] * 19ull + args[7] * 23ull +
        args[8] * 29ull + args[9] * 31ull;

    volatile TenArgTestFn call_fn = &ten_arg_target_fn;
    std::memset(g_ten_arg_orig_seen, 0, sizeof(g_ten_arg_orig_seen));
    std::memset(g_ten_arg_detour_seen, 0, sizeof(g_ten_arg_detour_seen));
    g_ten_arg_detour_calls.store(0, std::memory_order_relaxed);
    g_ten_arg_post_guarded_ran.store(false, std::memory_order_relaxed);
    g_ten_arg_trampoline.store(nullptr, std::memory_order_release);

    // Baseline unhooked call
    CHECK(call_fn(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8], args[9]) == expected_ret);
    for (int i = 0; i < 10; ++i) {
        CHECK(g_ten_arg_orig_seen[i] == args[i]);
    }

    // Install typed 10-arg raw inline detour
    void* tramp = nullptr;
    nm_hook_handle_t handle = NM_HOOK_INVALID;
    CHECK(nm_install_inline_hook_at(
              static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&ten_arg_target_fn)),
              nullptr,
              reinterpret_cast<void*>(&ten_arg_detour_fn),
              &tramp,
              &handle) == NM_OK);
    CHECK(tramp != nullptr && handle != NM_HOOK_INVALID);
    g_ten_arg_trampoline.store(reinterpret_cast<TenArgTestFn>(tramp), std::memory_order_release);

    std::memset(g_ten_arg_orig_seen, 0, sizeof(g_ten_arg_orig_seen));
    std::memset(g_ten_arg_detour_seen, 0, sizeof(g_ten_arg_detour_seen));

    // Hooked call MUST forward all 10 arguments (including stack args a4..a9) and preserve 64-bit return value!
    const uint64_t hooked_ret = call_fn(
        args[0], args[1], args[2], args[3], args[4],
        args[5], args[6], args[7], args[8], args[9]);
    CHECK(hooked_ret == expected_ret);
    CHECK(g_ten_arg_detour_calls.load(std::memory_order_relaxed) == 1);
    CHECK(g_ten_arg_post_guarded_ran.load(std::memory_order_acquire));
    for (int i = 0; i < 10; ++i) {
        CHECK(g_ten_arg_detour_seen[i] == args[i]);
        CHECK(g_ten_arg_orig_seen[i] == args[i]);
    }

    // Uninstall restores original cleanly
    CHECK(nm_remove_hook(handle) == NM_OK);
    g_ten_arg_trampoline.store(nullptr, std::memory_order_release);
    std::memset(g_ten_arg_orig_seen, 0, sizeof(g_ten_arg_orig_seen));
    CHECK(call_fn(args[0], args[1], args[2], args[3], args[4], args[5], args[6], args[7], args[8], args[9]) == expected_ret);
    CHECK(g_ten_arg_detour_calls.load(std::memory_order_relaxed) == 1);
    for (int i = 0; i < 10; ++i) {
        CHECK(g_ten_arg_orig_seen[i] == args[i]);
    }

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_phase4_prologues_hookengine_safety() {
    using nativemods::EmbeddedSymbol;
    using nativemods::HookEngine;
    using nativemods::find_symbol;

    const char* hooked_syms[] = {
        "ui.tab_container_select",
        "ui.combobox_on_selection_changed",
        "ui.control_listbox_set_selected_index",
        "ui.item_popup_rebuild",
        "ui.item_popup_build_sections",
        "items.compute_affinity_bitset",
        "ui.stash_get_affinity_targets",
        "ui.parser_parse_property",
        "ui.control_release_or_destroy",
    };

    for (const char* name : hooked_syms) {
        const EmbeddedSymbol* sym = find_symbol(NM_BUILD_3_29_3D_328228, name);
        CHECK(sym != nullptr);
        CHECK(sym->rva != 0);
        CHECK(sym->expected_bytes_hex != nullptr);
        const size_t hex_len = std::strlen(sym->expected_bytes_hex);
        CHECK(hex_len == 32u); // 16B verified prologue
        uint8_t buf[64] = {};
        std::memset(buf, 0x90, sizeof(buf)); // pad tail with NOPs for kMaxScan=64 safety under ASan
        for (size_t i = 0; i < 16u; ++i) {
            auto nib = [](char c) -> uint8_t {
                if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
                if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
                return static_cast<uint8_t>(c - 'A' + 10);
            };
            buf[i] = static_cast<uint8_t>((nib(sym->expected_bytes_hex[i * 2]) << 4) |
                                          nib(sym->expected_bytes_hex[i * 2 + 1]));
        }
        const size_t stolen = HookEngine::compute_stolen_length(buf, 14u);
        CHECK(stolen >= 14u && stolen <= 16u);
    }

    ++g_tests_passed;
    return 0;
}

int test_phase4_rich_ui_tooltips_and_stash_affinity() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. Rich UI argument validation & synthetic platform checks
    void* ctrl = nullptr;
    CHECK(nm_ui_create_control(-1, nullptr, "bad", &ctrl) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control(99, nullptr, "bad", &ctrl) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control(NM_UI_CTRL_FRAME, nullptr, "f", nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control(NM_UI_CTRL_TAB_CONTAINER, nullptr, "tabs", &ctrl) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    // Generic by-name creation export (plain export, no ABI table slot): validation & synthetic guard
    uint8_t fake_parent[64] = {};
    void* named_ctrl = reinterpret_cast<void*>(0x1);
    CHECK(nm_ui_create_control_by_name(nullptr, "ImageButton", "img", &named_ctrl) == NM_ERR_INVALID_ARG);
    CHECK(named_ctrl == nullptr);
    named_ctrl = reinterpret_cast<void*>(0x1);
    CHECK(nm_ui_create_control_by_name(fake_parent, nullptr, "img", &named_ctrl) == NM_ERR_INVALID_ARG);
    CHECK(named_ctrl == nullptr);
    CHECK(nm_ui_create_control_by_name(fake_parent, "", "img", &named_ctrl) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control_by_name(fake_parent, "   ", "img", &named_ctrl) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control_by_name(fake_parent, "ImageButton", "img", nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_create_control_by_name(fake_parent, "ImageButton", "img", &named_ctrl) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(named_ctrl == nullptr);

    // Native font binding export (plain export, no ABI table slot): validation & synthetic guard
    CHECK(nm_ui_set_font(nullptr, "Fonts.Normal", 24u) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_font(fake_parent, nullptr, 0u) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_font(fake_parent, "", 0u) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_font(fake_parent, "Fonts.Normal", 24u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_font(fake_parent, nullptr, 24u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    // Runtime side style / text measurement / button state images: validation & synthetic guards
    float probe_w = 123.0f;
    float probe_h = 456.0f;
    CHECK(nm_ui_measure_text(nullptr, "x", &probe_w, &probe_h) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_measure_text(fake_parent, nullptr, &probe_w, &probe_h) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_measure_text(fake_parent, "x", nullptr, &probe_h) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_measure_text(fake_parent, "x", &probe_w, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_measure_text(fake_parent, "x", &probe_w, &probe_h) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(probe_w == 0.0f && probe_h == 0.0f);
    CHECK(nm_ui_set_control_color(nullptr, NM_UI_COLOR_BACKGROUND, 0xFFFFFFFFu) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_control_color(fake_parent, -1, 0xFFFFFFFFu) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_control_color(fake_parent, NM_UI_COLOR_GLOW + 1, 0xFFFFFFFFu) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_control_color(fake_parent, NM_UI_COLOR_BACKGROUND, 0x11223344u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_control_color(fake_parent, NM_UI_COLOR_BORDER, 0xFFEEDDCCu) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_button_state_image(nullptr, NM_UI_BUTTON_IMAGE_NORMAL, "x") == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_button_state_image(fake_parent, -1, "x") == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_button_state_image(fake_parent, 3, "x") == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_button_state_image(fake_parent, 0, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_button_state_image(fake_parent, NM_UI_BUTTON_IMAGE_HOVER, "Art/2DArt/UIImages/Test") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_text_align(nullptr, NM_UI_TEXT_ALIGN_MIDDLE_RIGHT) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_text_align(fake_parent, -1) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_text_align(fake_parent, 9) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_text_align(fake_parent, NM_UI_TEXT_ALIGN_MIDDLE_RIGHT) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    // Runtime background/border sprites, auto-size, and TextBox placeholder exports: validation & synthetic guards
    CHECK(nm_ui_set_background_texture(nullptr, "Art/x") == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_background_texture(fake_parent, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_background_texture(fake_parent, "") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_background_texture(fake_parent, "Art/2DArt/UIImages/Mods/bg") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    const char* fake_border_paths[1] = {"Art/2DArt/UIImages/Mods/border"};
    CHECK(nm_ui_set_border_sprites(nullptr, fake_border_paths, 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_border_sprites(fake_parent, nullptr, 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_border_sprites(fake_parent, fake_border_paths, 3) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_border_sprites(fake_parent, fake_border_paths, 9) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_border_sprites(fake_parent, nullptr, 0) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_border_sprites(fake_parent, fake_border_paths, 1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_set_auto_size(nullptr, 1, 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_set_auto_size(fake_parent, 1, 0) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_ui_textbox_set_empty_text(nullptr, "Search") == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_textbox_set_empty_text(fake_parent, nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_ui_textbox_set_empty_text(fake_parent, "Search") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    uint8_t fake_scroll[64] = {};
    void* scroll_content = nullptr;
    CHECK(nm_ui_scrollable_get_content(fake_scroll, &scroll_content) == NM_OK);
    CHECK(scroll_content == fake_scroll);

    // TabContainer / ComboBox / ListBox subscriptions + nm_ui_unsubscribe
    uint8_t fake_tab[32] = {};
    uint8_t fake_combo[32] = {};
    uint8_t fake_lb[32] = {};
    struct UiEvtState {
        void*   last_ctrl = nullptr;
        int32_t last_val = -999;
        int     count = 0;
    } ui_st{};
    auto on_ui_int = [](void* c, int32_t val, void* ud) {
        auto* s = static_cast<UiEvtState*>(ud);
        s->last_ctrl = c;
        s->last_val = val;
        ++s->count;
    };
    uint64_t tab_sub = 0, combo_sub = 0, lb_sub = 0;
    CHECK(nm_ui_tab_container_subscribe_changed(fake_tab, on_ui_int, &ui_st, &tab_sub) == NM_OK);
    CHECK(nm_ui_combobox_subscribe_changed(fake_combo, on_ui_int, &ui_st, &combo_sub) == NM_OK);
    CHECK(nm_ui_listbox_subscribe_changed(fake_lb, on_ui_int, &ui_st, &lb_sub) == NM_OK);
    CHECK(tab_sub != 0 && combo_sub != 0 && lb_sub != 0);

    nativemods::Phase4Services helper;
    helper.dispatch_ui_int_event(NM_UI_CTRL_TAB_CONTAINER, fake_tab, 2);
    CHECK(ui_st.count == 1 && ui_st.last_ctrl == fake_tab && ui_st.last_val == 2);
    helper.dispatch_ui_int_event(NM_UI_CTRL_COMBOBOX, fake_combo, 5);
    CHECK(ui_st.count == 2 && ui_st.last_ctrl == fake_combo && ui_st.last_val == 5);
    helper.dispatch_ui_int_event(NM_UI_CTRL_LISTBOX, fake_lb, 7);
    CHECK(ui_st.count == 3 && ui_st.last_ctrl == fake_lb && ui_st.last_val == 7);

    // Unified nm_ui_unsubscribe removes Phase 4 rich UI subscriptions cleanly
    CHECK(nm_ui_unsubscribe(tab_sub) == NM_OK);
    CHECK(nm_ui_unsubscribe(combo_sub) == NM_OK);
    CHECK(nm_ui_unsubscribe(lb_sub) == NM_OK);
    helper.dispatch_ui_int_event(NM_UI_CTRL_TAB_CONTAINER, fake_tab, 3);
    CHECK(ui_st.count == 3);

    // 2. Tooltip augmentation plumbing (normal hover & Alt-held rebuild)
    struct TipState {
        void*       popup = nullptr;
        std::string item_path;
        int32_t     alt_held = -1;
        int         calls = 0;
    } tip_st{};
    auto on_tip = [](void* popup, const nm_item_snapshot_t* item, int32_t alt_held, void* ud) {
        auto* s = static_cast<TipState*>(ud);
        s->popup = popup;
        s->item_path = item ? item->metadata_path : "";
        s->alt_held = alt_held;
        ++s->calls;
    };
    CHECK(nm_tooltip_set_item_augment_callback(on_tip, &tip_st) == NM_OK);
    nm_item_snapshot_t snap{};
    snap.present = 1;
    std::snprintf(snap.metadata_path, sizeof(snap.metadata_path), "%s", "Metadata/Items/Currency/CurrencyRerollRare");
    uint8_t fake_popup[32] = {};
    nm_dispatch_tooltip_augment(fake_popup, &snap, 0);
    CHECK(tip_st.calls == 1 && tip_st.popup == fake_popup && tip_st.alt_held == 0);
    CHECK(tip_st.item_path == "Metadata/Items/Currency/CurrencyRerollRare");
    nm_dispatch_tooltip_augment(fake_popup, &snap, 1);
    CHECK(tip_st.calls == 2 && tip_st.alt_held == 1);
    CHECK(nm_tooltip_set_item_augment_callback(nullptr, nullptr) == NM_OK);
    nm_dispatch_tooltip_augment(fake_popup, &snap, 1);
    CHECK(tip_st.calls == 2);

    // 3. Stash affinity router (bitset bits 0..21 clamping + OVERRIDE / APPEND targets)
    auto on_aff = [](const nm_item_snapshot_t* /*item*/, int32_t stash_kind, nm_affinity_route_result_t* out, void* /*ud*/) -> int32_t {
        if (stash_kind == -1) {
            out->stock_affinity_bitmask = (1u << 4) | (1u << 21) | (1u << 28); // bit 28 must be masked out!
            return 1;
        }
        out->action = (stash_kind == 0) ? NM_AFFINITY_ACTION_OVERRIDE : NM_AFFINITY_ACTION_APPEND;
        out->target_count = 2;
        out->targets[0] = nm_affinity_target_t{42u, 0xFEu, 0u};
        out->targets[1] = nm_affinity_target_t{99u, 0xFFu, 0u};
        return 1;
    };
    CHECK(nm_affinity_set_router_callback(on_aff, nullptr) == NM_OK);

    nm_affinity_route_result_t bit_res{};
    CHECK(nm_dispatch_affinity_route(&snap, -1, &bit_res) == 1);
    uint8_t bitset7[7] = {0x01u, 0x00u, 0xC0u, 0x55u, 0xAAu, 0x11u, 0x22u};
    nativemods::Phase4Services::apply_affinity_bitset_mask(bitset7, bit_res.stock_affinity_bitmask);
    CHECK(bitset7[0] == (0x01u | 0x10u)); // bit 0 preserved + bit 4 set
    CHECK(bitset7[1] == 0x00u);
    CHECK(bitset7[2] == (0xC0u | 0x20u)); // upper 2 bits preserved + bit 21 set
    CHECK(bitset7[3] == 0x55u && bitset7[6] == 0x22u); // locker bytes untouched!

    nm_affinity_route_result_t over_res{};
    CHECK(nm_dispatch_affinity_route(&snap, 0, &over_res) == 1);
    std::vector<nm_affinity_target_t> targets = {{1u, 3u, 0u}};
    nativemods::Phase4Services::apply_affinity_targets(targets, over_res);
    CHECK(targets.size() == 2u && targets[0].tab_index == 42u && targets[1].tab_index == 99u);

    nm_affinity_route_result_t app_res{};
    CHECK(nm_dispatch_affinity_route(&snap, 1, &app_res) == 1);
    nativemods::Phase4Services::apply_affinity_targets(targets, app_res);
    CHECK(targets.size() == 4u && targets[2].tab_index == 42u && targets[3].tab_index == 99u);

    CHECK(nm_affinity_set_router_callback(nullptr, nullptr) == NM_OK);
    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_phase4_geal_rulesets_and_custom_ui_registries() {
    using nativemods::Phase4Services;
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    // 1. GEAL Builtin registration, invocation, duplicate rejection, and safe post-unload indirection no-op
    struct GealState {
        int         calls = 0;
        uint32_t    last_eid = 0;
        std::string last_args;
    } geal_st{};
    auto geal_cb = [](uint32_t eid, const char* args_json, char* out, size_t cap, size_t* out_len, void* ud) -> nm_status_t {
        auto* s = static_cast<GealState*>(ud);
        ++s->calls;
        s->last_eid = eid;
        s->last_args = args_json ? args_json : "";
        const char* reply = "42";
        const size_t n = std::strlen(reply);
        if (out_len) *out_len = n;
        if (out && cap > n) {
            std::memcpy(out, reply, n + 1);
        }
        return NM_OK;
    };

    uint64_t g_handle = 0;
    CHECK(nm_geal_register_builtin("MyCustomFn", 0, 4, 1, geal_cb, &geal_st, &g_handle) == NM_OK);
    CHECK(g_handle != 0);
    uint64_t g_dup = 0;
    CHECK(nm_geal_register_builtin("mycustomfn", 0, 4, 1, geal_cb, &geal_st, &g_dup) == NM_ERR_ALREADY_EXISTS);

    size_t g_slot = 0;
    uint64_t g_gen = 0;
    CHECK(Phase4Services::get_geal_builtin_slot_for_handle(g_handle, g_slot, g_gen));

    char res_buf[64] = {};
    size_t res_len = 0;
    CHECK(nm_geal_invoke_function(777u, "MyCustomFn", "[10, \"hi\"]", res_buf, sizeof(res_buf), &res_len) == NM_OK);
    CHECK(res_len == 2u && std::strcmp(res_buf, "42") == 0);
    CHECK(geal_st.calls == 1 && geal_st.last_eid == 777u && geal_st.last_args == "[10, \"hi\"]");
    // Buffer-too-small check
    char tiny[2] = {};
    CHECK(nm_geal_invoke_function(777u, "MyCustomFn", "[]", tiny, sizeof(tiny), &res_len) == NM_ERR_BUFFER_TOO_SMALL);
    CHECK(res_len == 2u);

    // Unregister and verify retained FuncWrapper indirection slot safely no-ops without calling managed cb!
    CHECK(nm_geal_unregister_builtin(g_handle) == NM_OK);
    CHECK(nm_geal_unregister_builtin(g_handle) == NM_ERR_NOT_FOUND);
    const int calls_before_stale = geal_st.calls;
    std::string stale_out = "untouched";
    CHECK(Phase4Services::invoke_geal_indirection_slot(g_slot, g_gen, 999u, "[]", stale_out) == NM_OK);
    CHECK(geal_st.calls == calls_before_stale);
    CHECK(stale_out.empty());

    // 2. Native Ruleset free-slot census (68 occupied, 107 free; 0xA0 OCCUPIED, 0xAE FREE) & 9-slot proxy dispatch
    uint32_t free_count = 0;
    uint32_t occupied_count = 0;
    for (uint32_t id = 0; id < NM_RULESET_SLOT_COUNT; ++id) {
        if (Phase4Services::is_stock_ruleset_slot_occupied(id)) ++occupied_count;
        else ++free_count;
    }
    CHECK(occupied_count == 68u && free_count == 107u);
    CHECK(Phase4Services::is_stock_ruleset_slot_occupied(0xA0u));
    CHECK(!Phase4Services::is_stock_ruleset_slot_occupied(NM_RULESET_FIRST_FREE_NATIVE_ID));

    struct RsState {
        int      created = 0;
        uint32_t entered_eid = 0;
        std::string script_ev;
        float    frame_dt = 0.0f;
        float    tick_dt = 0.0f;
        std::vector<uint8_t> last_payload;
        int      left = 0;
    } rs_st{};
    nm_native_ruleset_callbacks_t rs_cbs{};
    rs_cbs.struct_size = sizeof(rs_cbs);
    rs_cbs.on_created = [](uint32_t, void*, void* ud) { ++static_cast<RsState*>(ud)->created; };
    rs_cbs.on_area_entered = [](uint32_t, uint32_t eid, void* ud) { static_cast<RsState*>(ud)->entered_eid = eid; };
    rs_cbs.on_script_event = [](uint32_t, uint32_t, const char* name, void* ud) { static_cast<RsState*>(ud)->script_ev = name ? name : ""; };
    rs_cbs.on_frame = [](uint32_t, float dt, void* ud) { static_cast<RsState*>(ud)->frame_dt = dt; };
    rs_cbs.on_tick = [](uint32_t, float dt, void* ud) { static_cast<RsState*>(ud)->tick_dt = dt; };
    rs_cbs.on_ruleset_update = [](uint32_t, const uint8_t* p, uint32_t len, void* ud) {
        auto* s = static_cast<RsState*>(ud);
        s->last_payload.assign(p, p + len);
    };
    rs_cbs.on_area_left = [](uint32_t, void* ud) { ++static_cast<RsState*>(ud)->left; };

    uint64_t rs_bad = 0;
    // CRITICAL #128/#132: 0xA0 is occupied on 3.29.3d and MUST be rejected with NM_ERR_ALREADY_EXISTS!
    CHECK(nm_ruleset_register_native(0xA0u, &rs_cbs, &rs_st, &rs_bad) == NM_ERR_ALREADY_EXISTS);
    CHECK(nm_ruleset_register_native(NM_RULESET_SLOT_COUNT, &rs_cbs, &rs_st, &rs_bad) == NM_ERR_INVALID_ARG);

    uint64_t rs_handle = 0;
    CHECK(nm_ruleset_register_native(NM_RULESET_FIRST_FREE_NATIVE_ID, &rs_cbs, &rs_st, &rs_handle) == NM_OK);
    CHECK(rs_handle != 0);
    CHECK(nm_ruleset_register_native(NM_RULESET_FIRST_FREE_NATIVE_ID, &rs_cbs, &rs_st, &rs_bad) == NM_ERR_ALREADY_EXISTS);

    // Exercise ALL 9 ClientRuleset vtable slots on a proxy instance
    uint8_t fake_ic[16] = {};
    void* proxy = Phase4Services::create_ruleset_proxy_for_slot(NM_RULESET_FIRST_FREE_NATIVE_ID, fake_ic);
    CHECK(proxy != nullptr);
    void** vtbl = *reinterpret_cast<void***>(proxy);
    CHECK(vtbl != nullptr);

    using Slot0DtorFn = void*(NM_CALL*)(void*, uint32_t);
    using Slot1Fn     = void(NM_CALL*)(void*);
    using Slot2Fn     = void(NM_CALL*)(void*, void*);
    using Slot3Fn     = void(NM_CALL*)(void*, void*, const void*);
    using Slot4Fn     = void(NM_CALL*)(void*, float);
    using Slot5Fn     = void(NM_CALL*)(void*, float);
    using Slot6Fn     = uint32_t(NM_CALL*)(void*);
    using Slot7Fn     = void(NM_CALL*)(void*);
    using Slot8Fn     = void(NM_CALL*)(void*, const Phase4Services::NativeRulesetBufferView*);

    reinterpret_cast<Slot1Fn>(vtbl[1])(proxy);
    CHECK(rs_st.created == 1);

    uint8_t fake_player[0x90] = {};
    const uint32_t player_id = 0x1234u;
    std::memcpy(fake_player + 0x88u, &player_id, sizeof(player_id));
    reinterpret_cast<Slot2Fn>(vtbl[2])(proxy, fake_player);
    CHECK(rs_st.entered_eid == 0x1234u);

    struct FakeMsvcStr { char buf[16]; uint64_t sz; uint64_t cap; } ev_str{};
    std::memcpy(ev_str.buf, "HarvestReady", 12);
    ev_str.sz = 12;
    ev_str.cap = 15;
    reinterpret_cast<Slot3Fn>(vtbl[3])(proxy, fake_player, &ev_str);
    CHECK(rs_st.script_ev == "HarvestReady");

    reinterpret_cast<Slot4Fn>(vtbl[4])(proxy, 0.016f);
    CHECK(std::fabs(rs_st.frame_dt - 0.016f) < 1e-6f);
    reinterpret_cast<Slot5Fn>(vtbl[5])(proxy, 0.033f);
    CHECK(std::fabs(rs_st.tick_dt - 0.033f) < 1e-6f);
    CHECK(reinterpret_cast<Slot6Fn>(vtbl[6])(proxy) == 0x50u); // MUST return 0x50!
    reinterpret_cast<Slot7Fn>(vtbl[7])(proxy);

    const uint8_t pkt_bytes[5] = {0xAA, 0xBB, 0xCC, 0xDD, 0xEE};
    Phase4Services::NativeRulesetBufferView bv{pkt_bytes, sizeof(pkt_bytes), 1u};
    reinterpret_cast<Slot8Fn>(vtbl[8])(proxy, &bv);
    CHECK(rs_st.last_payload.size() == 4u && rs_st.last_payload[0] == 0xBB && rs_st.last_payload[3] == 0xEE);

    // Unregister while proxy is still alive: subsequent OnFrame & dtor MUST safely no-op without calling mod!
    CHECK(nm_ruleset_unregister_native(rs_handle) == NM_OK);
    rs_st.frame_dt = 0.0f;
    reinterpret_cast<Slot4Fn>(vtbl[4])(proxy, 0.5f);
    CHECK(rs_st.frame_dt == 0.0f);
    reinterpret_cast<Slot0DtorFn>(vtbl[0])(proxy, 1u); // deletes proxy cleanly (ASan verified!)
    CHECK(rs_st.left == 0);

    // 3. Custom UI Control Kind lifecycle & MSVC RB-tree unlink invariants
    struct CustomUiState {
        std::string created_kind;
        std::string prop_k;
        std::string prop_v;
        int         destroyed = 0;
    } cui_st{};
    nm_custom_ui_control_callbacks_t cui_cbs{};
    cui_cbs.struct_size = sizeof(cui_cbs);
    cui_cbs.on_created = [](const char* kind, void*, void* ud) { static_cast<CustomUiState*>(ud)->created_kind = kind ? kind : ""; };
    cui_cbs.on_property = [](void*, const char* k, const char* v, void* ud) {
        auto* s = static_cast<CustomUiState*>(ud);
        s->prop_k = k ? k : "";
        s->prop_v = v ? v : "";
    };
    cui_cbs.on_destroyed = [](void*, void* ud) { ++static_cast<CustomUiState*>(ud)->destroyed; };

    uint64_t cui_handle = 0;
    CHECK(nm_ui_register_custom_control_kind("GrowthGauge", &cui_cbs, &cui_st, &cui_handle) == NM_OK);
    uint64_t cui_dup = 0;
    CHECK(nm_ui_register_custom_control_kind("growthgauge", &cui_cbs, &cui_st, &cui_dup) == NM_ERR_ALREADY_EXISTS);

    uint8_t fake_frame[32] = {};
    Phase4Services::simulate_custom_ui_created("GrowthGauge", fake_frame);
    CHECK(cui_st.created_kind == "GrowthGauge");
    CHECK(Phase4Services::simulate_custom_ui_property(fake_frame, "fill_ratio", "0.75"));
    CHECK(cui_st.prop_k == "fill_ratio" && cui_st.prop_v == "0.75");
    CHECK(Phase4Services::simulate_custom_ui_destroyed(fake_frame));
    CHECK(cui_st.destroyed == 1);
    CHECK(!Phase4Services::simulate_custom_ui_property(fake_frame, "fill_ratio", "0.99"));
    CHECK(nm_ui_unregister_custom_control_kind(cui_handle) == NM_OK);
    CHECK(nm_ui_unregister_custom_control_kind(cui_handle) == NM_ERR_NOT_FOUND);

    // MSVC RB-tree unlink test (5-node valid RB tree -> unlink root, leaf, interior -> size==0)
    Phase4Services::MsvcRbNodeHeader head{};
    head.color = 1u;
    head.isnil = 1u;
    Phase4Services::MsvcRbNodeHeader n1{}, n2{}, n3{}, n4{}, n5{};
    /*        n3 (B)
     *       /      \
     *     n2 (B)   n4 (B)
     *     /          \
     *   n1 (R)       n5 (R)
     */
    auto init_node = [&](Phase4Services::MsvcRbNodeHeader& n, Phase4Services::MsvcRbNodeHeader* p,
                         Phase4Services::MsvcRbNodeHeader* l, Phase4Services::MsvcRbNodeHeader* r, uint8_t color) {
        n.parent = p; n.left = l; n.right = r; n.color = color; n.isnil = 0;
    };
    init_node(n3, &head, &n2, &n4, 1u);
    init_node(n2, &n3, &n1, &head, 1u);
    init_node(n1, &n2, &head, &head, 0u);
    init_node(n4, &n3, &head, &n5, 1u);
    init_node(n5, &n4, &head, &head, 0u);
    head.parent = &n3;
    head.left = &n1;
    head.right = &n5;
    Phase4Services::MsvcRbTreeHeader tree{&head, 5u};

    CHECK(Phase4Services::rb_tree_unlink_node(&tree, &n3));
    CHECK(tree.size == 4u && head.left == &n1 && head.right == &n5 && head.parent->color == 1u);
    CHECK(Phase4Services::rb_tree_unlink_node(&tree, &n1));
    CHECK(tree.size == 3u && head.left == &n2);
    CHECK(Phase4Services::rb_tree_unlink_node(&tree, &n5));
    CHECK(tree.size == 2u && head.right == &n4);
    CHECK(Phase4Services::rb_tree_unlink_node(&tree, &n2));
    CHECK(tree.size == 1u && head.parent == &n4 && head.left == &n4 && head.right == &n4);
    CHECK(Phase4Services::rb_tree_unlink_node(&tree, &n4));
    CHECK(tree.size == 0u && head.parent == &head && head.left == &head && head.right == &head);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

struct alignas(16) MockGealBuiltinEntry {
    const wchar_t* name;
    void*          factory;
};
static_assert(sizeof(MockGealBuiltinEntry) == 16u, "MockGealBuiltinEntry must be 16 bytes");
static_assert(alignof(MockGealBuiltinEntry) == 16u, "MockGealBuiltinEntry must be 16-byte aligned");

struct MockGealRegCapture {
    int            calls = 0;
    uintptr_t      last_begin = 0;
    uintptr_t      last_end = 0;
    bool           all_16b_aligned = true;
    std::wstring   last_name;
    void*          last_factory = nullptr;
};

MockGealRegCapture g_mock_geal_reg_cap{};

void NM_CALL mock_geal_builtin_register_entry(const void* begin, const void* end) {
    ++g_mock_geal_reg_cap.calls;
    const uintptr_t b = reinterpret_cast<uintptr_t>(begin);
    const uintptr_t e = reinterpret_cast<uintptr_t>(end);
    g_mock_geal_reg_cap.last_begin = b;
    g_mock_geal_reg_cap.last_end = e;
    if ((b % 16u) != 0u) {
        g_mock_geal_reg_cap.all_16b_aligned = false;
    }

#if (defined(__x86_64__) || defined(_M_X64)) && (defined(__GNUC__) || defined(__clang__))
    // Mirror Game.exe 3.29.3d geal.builtin_register_entry (0x141de9858 / 0x141de9870):
    // `movaps xmm0, XMMWORD PTR [rdi]` traps #GP (0xC0000005 / SIGSEGV) unless begin % 16 == 0!
    __asm__ volatile("movaps (%0), %%xmm0" : : "r"(begin) : "xmm0");
#endif

    if (begin && (e - b) == sizeof(MockGealBuiltinEntry)) {
        const auto* entry = static_cast<const MockGealBuiltinEntry*>(begin);
        g_mock_geal_reg_cap.last_name = entry->name ? std::wstring(entry->name) : std::wstring{};
        g_mock_geal_reg_cap.last_factory = entry->factory;
    }
}

int test_phase4_geal_builtin_register_alignment() {
    using nativemods::EmbeddedSymbol;
    using nativemods::GameAllocator;
    using nativemods::HookEngine;
    using nativemods::Phase4Services;
    using nativemods::find_symbol;

    g_mock_geal_reg_cap = MockGealRegCapture{};

#if defined(_WIN32)
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    const EmbeddedSymbol* reg_sym = find_symbol(NM_BUILD_3_29_3D_328228, "geal.builtin_register_entry");
    CHECK(reg_sym != nullptr && reg_sym->rva != 0);

    const EmbeddedSymbol* table_sym = find_symbol(NM_BUILD_3_29_3D_328228, "geal.builtin_factory_table");
    CHECK(table_sym && table_sym->rva > reg_sym->rva);
    // Reserve the mock image so both registration and removal see only fixture memory.
    // Leave the factory table unavailable until the retry.
    auto* image = static_cast<uint8_t*>(VirtualAlloc(nullptr, table_sym->rva + 4096, MEM_RESERVE, PAGE_NOACCESS));
    CHECK(image != nullptr);
    auto* stub = image + reg_sym->rva;
    CHECK(VirtualAlloc(stub, 12, MEM_COMMIT, PAGE_EXECUTE_READWRITE) != nullptr);
    const uint64_t mock_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&mock_geal_builtin_register_entry));
    stub[0] = 0x48u; // mov rax, imm64
    stub[1] = 0xB8u;
    std::memcpy(stub + 2, &mock_addr, sizeof(mock_addr));
    stub[10] = 0xFFu; // jmp rax
    stub[11] = 0xE0u;
    FlushInstructionCache(GetCurrentProcess(), stub, 12);
    const uint64_t fake_base = reinterpret_cast<uintptr_t>(image);

    Phase4Services svc;
    HookEngine hooks;
    GameAllocator alloc;
    svc.install_live_hooks(NM_BUILD_3_29_3D_328228, fake_base, hooks, alloc);

    auto dummy_cb = [](uint32_t, const char*, char*, size_t, size_t*, void*) -> nm_status_t {
        return NM_OK;
    };

    uint64_t h1 = 0;
    CHECK(svc.geal_register_builtin("GardenRipen", 0, 2, 0, dummy_cb, nullptr, &h1) == NM_OK);
    CHECK(h1 != 0);
    CHECK(g_mock_geal_reg_cap.calls == 1);
    CHECK(g_mock_geal_reg_cap.all_16b_aligned);
    CHECK((g_mock_geal_reg_cap.last_begin % 16u) == 0u);
    CHECK((g_mock_geal_reg_cap.last_end - g_mock_geal_reg_cap.last_begin) == 16u);
    CHECK(g_mock_geal_reg_cap.last_name == L"GardenRipen");
    CHECK(g_mock_geal_reg_cap.last_factory != nullptr);

    MockGealBuiltinEntry entries[2]{{L"GardenRipen", g_mock_geal_reg_cap.last_factory}, {}};

    // Register a second builtin from a slightly shifted stack frame to stress stack alignment
    auto reg_shifted = [&](uint64_t* out_h) -> nm_status_t {
        volatile uint8_t pad[24] = {};
        pad[0] = 1u;
        (void)pad[0];
        return svc.geal_register_builtin("MaxwellDance", 0, 1, 0, dummy_cb, nullptr, out_h);
    };
    uint64_t h2 = 0;
    CHECK(reg_shifted(&h2) == NM_OK);
    CHECK(h2 != 0);
    CHECK(g_mock_geal_reg_cap.calls == 2);
    CHECK(g_mock_geal_reg_cap.all_16b_aligned);
    CHECK((g_mock_geal_reg_cap.last_begin % 16u) == 0u);
    CHECK((g_mock_geal_reg_cap.last_end - g_mock_geal_reg_cap.last_begin) == 16u);
    CHECK(g_mock_geal_reg_cap.last_name == L"MaxwellDance");
    CHECK(g_mock_geal_reg_cap.last_factory != nullptr);

    entries[1] = {L"MaxwellDance", g_mock_geal_reg_cap.last_factory};
    CHECK(svc.geal_unregister_builtin(h2) == NM_ERR_GAME_EXCEPTION);
    CHECK(!svc.reset(&hooks));
    struct MockTable { MockGealBuiltinEntry *begin, *end, *cap; };
    auto* table = reinterpret_cast<MockTable*>(image + table_sym->rva);
    CHECK(VirtualAlloc(table, sizeof(*table), MEM_COMMIT, PAGE_READWRITE) != nullptr);
    *table = {entries, entries + 2, entries + 2};
    CHECK(svc.geal_unregister_builtin(h2) == NM_OK);
    CHECK(table->end == entries + 1);
    CHECK(svc.reset(&hooks));
    CHECK(table->end == entries);
    CHECK(svc.geal_unregister_builtin(h1) == NM_ERR_NOT_FOUND);
    CHECK(VirtualFree(image, 0, MEM_RELEASE));
    CHECK(nm_shutdown() == NM_OK);
#else
    (void)find_symbol;
    struct alignas(16) RegCtx {
        MockGealBuiltinEntry entry;
        uint64_t             reg_addr;
    };
    static_assert(alignof(RegCtx) == 16u, "RegCtx must be 16-byte aligned");
    static_assert(offsetof(RegCtx, entry) % 16u == 0u, "RegCtx::entry must be 16-byte aligned");
    int dummy_factory = 0;
    RegCtx rctx{
        MockGealBuiltinEntry{L"GardenRipen", &dummy_factory},
        static_cast<uint64_t>(reinterpret_cast<uintptr_t>(&mock_geal_builtin_register_entry)),
    };
    using RegFn = void(NM_CALL*)(const void*, const void*);
    reinterpret_cast<RegFn>(static_cast<uintptr_t>(rctx.reg_addr))(&rctx.entry, &rctx.entry + 1);
    CHECK(g_mock_geal_reg_cap.calls == 1);
    CHECK(g_mock_geal_reg_cap.all_16b_aligned);
    CHECK((g_mock_geal_reg_cap.last_begin % 16u) == 0u);
    CHECK((g_mock_geal_reg_cap.last_end - g_mock_geal_reg_cap.last_begin) == 16u);
    CHECK(g_mock_geal_reg_cap.last_name == L"GardenRipen");
    CHECK(g_mock_geal_reg_cap.last_factory == &dummy_factory);
#endif

    ++g_tests_passed;
    return 0;
}

int test_phase5_prologues_and_address_table() {
    using nativemods::HookEngine;

    constexpr uint64_t kRebased = 0x7ff650000000ull;
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3D_328228,
              kRebased,
              0x4d9a000u,
              "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d") == NM_OK);

    nm_host_info_t host{};
    CHECK(nm_get_host_info(&host) == NM_OK);
    CHECK(host.symbol_count == 639u);

    uint32_t off_count = 0;
    const nativemods::EmbeddedOffset* offs = nativemods::get_offset_table(NM_BUILD_3_29_3D_328228, off_count);
    CHECK(offs != nullptr);
    CHECK(off_count == 569u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.tab_container.tab_entry_stride")->offset == 0x90u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.tab_container.tab_entry_bg_color")->offset == 0x20u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.tab_container.tab_entry_fg_color")->offset == 0x24u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.tab_container.tab_button_bg_color")->offset == 0x330u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.tab_container.tab_button_fg_color")->offset == 0x334u);

    // Verify all 16 new Phase 5 offsets resolve to exact verified values.
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.stack.size")->offset == 0x18u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.stack.static_ptr")->offset == 0x10u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.stack_static.tab_max")->offset == 0x20u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.stack_static.inv13_max")->offset == 0x24u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "items.stack_static.inv_max")->offset == 0x28u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.inv_item_view.cell_side")->offset == 0x588u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.inv_item_view.socket_overlay")->offset == 0x578u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.item_view.cell_side")->offset == 0x35cu);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.item_view.width")->offset == 0x360u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.item_view.height")->offset == 0x364u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.item_view.socket_overlay")->offset == 0x370u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.socket_overlay.cols")->offset == 0x420u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.socket_overlay.cell_side")->offset == 0x424u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.socket_overlay.entity")->offset == 0x430u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.socket_overlay.sockets_comp")->offset == 0x438u);
    CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.socket_element.cell_side")->offset == 0x280u);

    // Every vtable and data symbol across all 455 symbols MUST have expected_bytes_hex == nullptr.
    for (uint32_t i = 0; i < host.symbol_count; ++i) {
        nm_symbol_info_t s{};
        CHECK(nm_get_symbol_at(i, &s) == NM_OK);
        if (s.kind == NM_SYM_VTABLE || s.kind == NM_SYM_DATA) {
            CHECK(s.expected_bytes_hex == nullptr);
        }
    }

    // Verify all 4 new Phase 5 vtables resolve cleanly with expected_bytes_hex == nullptr.
    const std::pair<const char*, uint64_t> p5_vtables[] = {
        {"items.vtable_stack",       0x363f638ull},
        {"ui.vtable_socket_overlay", 0x3483208ull},
        {"ui.vtable_socket_element", 0x3482068ull},
        {"ui.vtable_item_view",      0x3485388ull},
    };
    for (const auto& [name, rva] : p5_vtables) {
        nm_symbol_info_t s{};
        CHECK(nm_lookup_symbol(name, &s) == NM_OK);
        CHECK(s.kind == NM_SYM_VTABLE);
        CHECK(s.rva == rva);
        CHECK(s.expected_bytes_hex == nullptr);
    }

    // Verify key Phase 5 TargetChain-hooked prologues decode cleanly >= 14B via HookEngine::compute_stolen_length.
    auto hex_to_bytes = [](const char* hex) -> std::vector<uint8_t> {
        std::vector<uint8_t> out;
        const size_t n = std::strlen(hex) / 2u;
        out.reserve(n);
        for (size_t i = 0; i < n; ++i) {
            auto nib = [](char c) -> uint8_t {
                if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
                if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
                return static_cast<uint8_t>(c - 'A' + 10);
            };
            out.push_back(static_cast<uint8_t>((nib(hex[i * 2]) << 4) | nib(hex[i * 2 + 1])));
        }
        return out;
    };

    const std::pair<const char*, size_t> p5_hook_prologues[] = {
        {"items.stack_deserialise",         15u},
        {"items.stack_serialise",           14u},
        {"items.item_deserialise",          14u},
        {"items.item_deserialise_framed",   15u},
        {"ui.format_stack_count",           15u},
        {"ui.split_window_show",            15u},
        {"network.write_split_stack_0x7c",  16u},
        {"items.sockets_get_count",         16u},
        {"ui.socket_overlay_ctor",          15u},
        {"ui.socket_overlay_set_cell_side", 14u},
        {"ui.socket_overlay_rebuild",       14u},
        {"ui.socket_overlay_layout",        15u},
        {"ui.socket_overlay_hit_test",      15u},
        {"ui.socket_element_draw",          15u},
    };
    for (const auto& [sym_name, expected_stolen] : p5_hook_prologues) {
        nm_symbol_info_t s{};
        CHECK(nm_lookup_symbol(sym_name, &s) == NM_OK);
        CHECK(s.kind == NM_SYM_CODE);
        CHECK(s.expected_bytes_hex != nullptr);
        std::vector<uint8_t> bytes = hex_to_bytes(s.expected_bytes_hex);
        // Pad tail with safe NOPs beyond 16B signature window if needed for full insn decode
        bytes.resize(32u, 0x90u);
        const size_t stolen = HookEngine::compute_stolen_length(bytes.data(), HookEngine::kAbsJumpSize);
        CHECK(stolen == expected_stolen);
    }

    // Also confirm 3.29.3c resolves Phase 5 symbols with ASLR-safe vtable expectedBytes == nullptr.
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3C_328126,
              kRebased,
              0x4d9a000u,
              "01a22facf36886b39bca74793c0d8c7295b1495f1625b4ebc7b23c2de32a70cf") == NM_OK);
    CHECK(nm_get_host_info(&host) == NM_OK);
    CHECK(host.symbol_count == 639u);
    nm_symbol_info_t sym3c{};
    CHECK(nm_lookup_symbol("items.stack_deserialise", &sym3c) == NM_OK);
    CHECK(sym3c.rva == 0x23fb5f0ull && sym3c.status == NM_SYM_STATUS_STATIC_VERIFIED);
    CHECK(nm_lookup_symbol("ui.vtable_socket_overlay", &sym3c) == NM_OK);
    CHECK(sym3c.rva == 0x3483288ull && sym3c.expected_bytes_hex == nullptr);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_phase5_u32_stack_wire_format_and_override() {
    using nativemods::Phase5Services;

    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);

    // Toggle flags via C ABI and verify reset on nm_shutdown / re-init
    CHECK(nm_stack_set_u32_wire_enabled(1) == NM_OK);
    CHECK(nm_stack_set_format_millions_enabled(1) == NM_OK);
    CHECK(nm_ui_set_compact_sockets_enabled(1) == NM_OK);
    CHECK(nm_shutdown() == NM_OK);
    CHECK(nm_stack_set_u32_wire_enabled(1) == NM_ERR_NOT_INITIALIZED);

    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);

    // 1. Stack::Deserialise 0xFFFF + LE u32 wire sentinel tests
    alignas(8) uint8_t fake_stack[0x20] = {};
    constexpr size_t kSizeOff = 0x18u;

    // 1a. Disabled mode: vanilla passthrough even if stream starts with 0xFFFF + u32(1000000)
    {
        const uint8_t wire[6] = {0xFFu, 0xFFu, 0x40u, 0x42u, 0x0Fu, 0x00u}; // 0xFFFF + LE 1,000,000
        Phase5Services::StackWireStream st{wire, sizeof(wire), 0u};
        uint32_t initial = 7u;
        std::memcpy(fake_stack + kSizeOff, &initial, sizeof(initial));
        CHECK(!Phase5Services::try_deserialise_u32_stack_wire(false, fake_stack, kSizeOff, &st));
        CHECK(st.pos == 0u);
        uint32_t after = 0u;
        std::memcpy(&after, fake_stack + kSizeOff, sizeof(after));
        CHECK(after == 7u);
    }

    // 1b. Enabled mode on normal vanilla value (<= 65534): returns false for vanilla passthrough
    {
        const uint8_t wire[2] = {0xFEu, 0xFFu}; // 65534
        Phase5Services::StackWireStream st{wire, sizeof(wire), 0u};
        CHECK(!Phase5Services::try_deserialise_u32_stack_wire(true, fake_stack, kSizeOff, &st));
        CHECK(st.pos == 0u);
    }

    // 1c. Enabled mode on 0xFFFF + LE u32(65535) (boundary value!)
    {
        const uint8_t wire[6] = {0xFFu, 0xFFu, 0xFFu, 0xFFu, 0x00u, 0x00u};
        Phase5Services::StackWireStream st{wire, sizeof(wire), 0u};
        CHECK(Phase5Services::try_deserialise_u32_stack_wire(true, fake_stack, kSizeOff, &st));
        CHECK(st.pos == 6u);
        uint32_t val = 0u;
        std::memcpy(&val, fake_stack + kSizeOff, sizeof(val));
        CHECK(val == 65535u);
    }

    // 1d. Enabled mode on 0xFFFF + LE u32(1,000,000) at non-zero offset with trailing bytes
    {
        const uint8_t wire[10] = {0xAAu, 0xBBu, 0xFFu, 0xFFu, 0x40u, 0x42u, 0x0Fu, 0x00u, 0xCCu, 0xDDu};
        Phase5Services::StackWireStream st{wire, sizeof(wire), 2u};
        CHECK(Phase5Services::try_deserialise_u32_stack_wire(true, fake_stack, kSizeOff, &st));
        CHECK(st.pos == 8u);
        uint32_t val = 0u;
        std::memcpy(&val, fake_stack + kSizeOff, sizeof(val));
        CHECK(val == 1000000u);
    }

    // 1e. Short-buffer guard: 0xFFFF with fewer than 6 bytes remaining MUST NOT read OOB or advance pos!
    for (uint64_t trunc_len = 2u; trunc_len < 6u; ++trunc_len) {
        const uint8_t wire[5] = {0xFFu, 0xFFu, 0x40u, 0x42u, 0x0Fu};
        Phase5Services::StackWireStream st{wire, trunc_len, 0u};
        uint32_t before = 123u;
        std::memcpy(fake_stack + kSizeOff, &before, sizeof(before));
        CHECK(!Phase5Services::try_deserialise_u32_stack_wire(true, fake_stack, kSizeOff, &st));
        CHECK(st.pos == 0u);
        uint32_t after = 0u;
        std::memcpy(&after, fake_stack + kSizeOff, sizeof(after));
        CHECK(after == 123u);
    }

    // 1f. pos > size guard
    {
        const uint8_t wire[6] = {0xFFu, 0xFFu, 0x01u, 0x00u, 0x00u, 0x00u};
        Phase5Services::StackWireStream st{wire, 4u, 6u};
        CHECK(!Phase5Services::try_deserialise_u32_stack_wire(true, fake_stack, kSizeOff, &st));
    }

    // 2. ui.format_stack_count millions formatting
    std::string fmt;
    CHECK(!Phase5Services::format_stack_count_millions(0u, fmt));
    CHECK(!Phase5Services::format_stack_count_millions(9999u, fmt));
    CHECK(!Phase5Services::format_stack_count_millions(999999u, fmt));
    CHECK(Phase5Services::format_stack_count_millions(1000000u, fmt) && fmt == "1M");
    CHECK(Phase5Services::format_stack_count_millions(1099999u, fmt) && fmt == "1M");
    CHECK(Phase5Services::format_stack_count_millions(1200000u, fmt) && fmt == "1.2M");
    CHECK(Phase5Services::format_stack_count_millions(1299999u, fmt) && fmt == "1.2M");
    CHECK(Phase5Services::format_stack_count_millions(12345678u, fmt) && fmt == "12.3M");
    CHECK(Phase5Services::format_stack_count_millions(100000000u, fmt) && fmt == "100M");
    CHECK(Phase5Services::format_stack_count_millions(0xFFFFFFFFu, fmt) && fmt == "4294.9M" && fmt.size() <= 7u);

    // 3. Sideband Stack+0x18 override
    CHECK(Phase5Services::apply_stack_override_to_component(fake_stack, kSizeOff, 1000000u));
    uint32_t overridden = 0u;
    std::memcpy(&overridden, fake_stack + kSizeOff, sizeof(overridden));
    CHECK(overridden == 1000000u);
    CHECK(!Phase5Services::apply_stack_override_to_component(nullptr, kSizeOff, 100u));
    CHECK(!Phase5Services::apply_stack_override_to_component(fake_stack, kSizeOff, 0u));
    CHECK(nm_stack_set_entity_override(0u, 100u) == NM_ERR_INVALID_ARG);
    CHECK(nm_stack_set_entity_override(42u, 0u) == NM_ERR_INVALID_ARG);
    CHECK(nm_stack_set_entity_override(42u, 1000000u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_phase5_compact_sockets_and_world_vfx() {
    using nativemods::Phase5Services;

    // 1. Compact socket layout solver (vanilla no-op vs 6-socket on 2x2 / 1x3 / 1x1)
    {
        const auto stock_2x2 = Phase5Services::compute_compact_socket_layout(2, 2, 4);
        CHECK(!stock_2x2.compacted && stock_2x2.cols == 2u && std::fabs(stock_2x2.scale - 1.0f) < 1e-5f);

        const auto stock_2x3 = Phase5Services::compute_compact_socket_layout(2, 3, 6);
        CHECK(!stock_2x3.compacted && stock_2x3.cols == 2u && std::fabs(stock_2x3.scale - 1.0f) < 1e-5f);

        const auto compact_2x2_6 = Phase5Services::compute_compact_socket_layout(2, 2, 6);
        CHECK(compact_2x2_6.compacted && compact_2x2_6.cols == 3u && compact_2x2_6.rows == 2u);
        CHECK(std::fabs(compact_2x2_6.scale - (2.0f / 3.0f)) < 1e-5f);

        const auto compact_2x2_5 = Phase5Services::compute_compact_socket_layout(2, 2, 5);
        CHECK(compact_2x2_5.compacted && compact_2x2_5.cols == 3u && compact_2x2_5.rows == 2u);
        CHECK(std::fabs(compact_2x2_5.scale - (2.0f / 3.0f)) < 1e-5f);

        const auto compact_1x3_6 = Phase5Services::compute_compact_socket_layout(1, 3, 6);
        CHECK(compact_1x3_6.compacted && compact_1x3_6.cols == 2u && compact_1x3_6.rows == 3u);
        CHECK(std::fabs(compact_1x3_6.scale - 0.5f) < 1e-5f);

        const auto compact_1x3_4 = Phase5Services::compute_compact_socket_layout(1, 3, 4);
        CHECK(compact_1x3_4.compacted && compact_1x3_4.cols == 1u && compact_1x3_4.rows == 4u);
        CHECK(std::fabs(compact_1x3_4.scale - 0.75f) < 1e-5f);
    }

    // 2. XMM1 float packing (#163 note #1: low 32 bits IEEE-754 float, NEVER double cast!)
    {
        const uint64_t packed = Phase5Services::pack_xmm_f32(52.0f);
        CHECK((packed >> 32) == 0ull);
        CHECK(static_cast<uint32_t>(packed & 0xFFFFFFFFull) == 0x42500000u);
        CHECK(std::fabs(Phase5Services::unpack_xmm_f32(packed) - 52.0f) < 1e-5f);
    }

    // 3. Anti-double-scaling on repeated Rebuild + SetCellSide + full restore on n <= w*h or disable (#163 note #2)
    {
        uint32_t cols = 2u;
        float cell_side = 78.0f;

        // First Rebuild on 2x2 item with 6 sockets -> cols=3, cell_side=52.0f
        CHECK(Phase5Services::apply_socket_overlay_rebuild_pre(true, 2, 2, 6, 78.0f, cols, cell_side));
        CHECK(cols == 3u);
        CHECK(std::fabs(cell_side - 52.0f) < 1e-4f);

        // Repeated Rebuild MUST NOT double-scale (remains 52.0f, not 34.67f!)
        CHECK(Phase5Services::apply_socket_overlay_rebuild_pre(true, 2, 2, 6, 78.0f, cols, cell_side));
        CHECK(cols == 3u);
        CHECK(std::fabs(cell_side - 52.0f) < 1e-4f);

        // SetCellSide packs 52.0f into low 32 bits of xmm1_bits
        uint64_t xmm1 = Phase5Services::pack_xmm_f32(78.0f);
        CHECK(Phase5Services::apply_socket_overlay_set_cell_side_pre(true, 2, 2, 6, 78.0f, cols, xmm1));
        CHECK(cols == 3u);
        CHECK((xmm1 >> 32) == 0ull);
        CHECK(std::fabs(Phase5Services::unpack_xmm_f32(xmm1) - 52.0f) < 1e-4f);

        // Restore when item changes to n <= item_w * item_h (4 sockets on 2x2)
        CHECK(!Phase5Services::apply_socket_overlay_rebuild_pre(true, 2, 2, 4, 78.0f, cols, cell_side));
        CHECK(cols == 2u);
        CHECK(std::fabs(cell_side - 78.0f) < 1e-4f);

        // Compact again, then restore when compact_enabled is toggled OFF
        CHECK(Phase5Services::apply_socket_overlay_rebuild_pre(true, 1, 3, 6, 78.0f, cols, cell_side));
        CHECK(cols == 2u && std::fabs(cell_side - 39.0f) < 1e-4f);
        CHECK(!Phase5Services::apply_socket_overlay_set_cell_side_pre(false, 1, 3, 6, 78.0f, cols, xmm1));
        CHECK(cols == 1u);
        CHECK(std::fabs(Phase5Services::unpack_xmm_f32(xmm1) - 78.0f) < 1e-4f);
    }

    // 4. world_play_effect & world_create_client_object_ex (validation + transform + path normalization)
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);

        CHECK(nm_world_play_effect(0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_play_effect(0u, "") == NM_ERR_INVALID_ARG);
        CHECK(nm_world_play_effect(0u, "   ") == NM_ERR_INVALID_ARG);
        CHECK(nm_world_play_effect(0u, "Metadata/Effects/Spells/fireball/fireball.ot") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        uint64_t handle = 123u;
        CHECK(nm_world_create_client_object_ex(nullptr, 1.0f, 2.0f, 3.0f, 0.5f, 1.5f, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_create_client_object_ex("", 1.0f, 2.0f, 3.0f, 0.5f, 1.5f, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_create_client_object_ex("Metadata/Test.ot", 1.0f, 2.0f, 3.0f, 0.5f, -1.0f, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_create_client_object_ex("Metadata/Test.ot", 1.0f, 2.0f, 3.0f, 0.5f, 1.5f, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_create_client_object_ex("Metadata/Test.ot", 100.0f, 200.0f, 10.0f, 1.57f, 2.0f, &handle) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(handle == 0u);

        CHECK(Phase5Services::normalize_effect_path("  \\Metadata\\Effects\\Test.ot  ") == "Metadata/Effects/Test.ot");
        CHECK(Phase5Services::looks_like_metadata_path("Metadata/Effects/Test.ot"));
        CHECK(!Phase5Services::looks_like_metadata_path("PlayBurstEffect"));

        // Verify Positioned + Render transform math (rotation at +0x29C, scale on Render bounds +0x12C)
        alignas(16) uint8_t fake_pos[0x2C0] = {};
        alignas(16) uint8_t fake_render[0x140] = {};
        const float init_bounds[3] = {10.0f, 20.0f, 30.0f};
        std::memcpy(fake_render + 0x12Cu, init_bounds, sizeof(init_bounds));

        CHECK(Phase5Services::apply_client_object_transform(
            fake_pos, 0x294u, 0x298u, 0x29Cu, 0x2B8u, 0x2BCu, 0x2B4u,
            fake_render, 0x120u, 0x12Cu,
            250.0f, 500.0f, 12.5f, 1.5707963f, 2.0f));

        int32_t gx = 0, gy = 0;
        float rot = 0.0f, wx = 0.0f, wy = 0.0f, wz = 0.0f;
        float rpos[3] = {}, rbounds[3] = {};
        std::memcpy(&gx, fake_pos + 0x294u, sizeof(gx));
        std::memcpy(&gy, fake_pos + 0x298u, sizeof(gy));
        std::memcpy(&rot, fake_pos + 0x29Cu, sizeof(rot));
        std::memcpy(&wx, fake_pos + 0x2B8u, sizeof(wx));
        std::memcpy(&wy, fake_pos + 0x2BCu, sizeof(wy));
        std::memcpy(&wz, fake_pos + 0x2B4u, sizeof(wz));
        std::memcpy(rpos, fake_render + 0x120u, sizeof(rpos));
        std::memcpy(rbounds, fake_render + 0x12Cu, sizeof(rbounds));

        CHECK(gx == 23 && gy == 46);
        CHECK(std::fabs(rot - 1.5707963f) < 1e-5f);
        CHECK(std::fabs(wx - 250.0f) < 1e-4f && std::fabs(wy - 500.0f) < 1e-4f && std::fabs(wz - 12.5f) < 1e-4f);
        CHECK(std::fabs(rpos[0] - 250.0f) < 1e-4f && std::fabs(rpos[1] - 500.0f) < 1e-4f && std::fabs(rpos[2] - 12.5f) < 1e-4f);
        CHECK(std::fabs(rbounds[0] - 20.0f) < 1e-4f && std::fabs(rbounds[1] - 40.0f) < 1e-4f && std::fabs(rbounds[2] - 60.0f) < 1e-4f);

        CHECK(nm_shutdown() == NM_OK);
    }

    ++g_tests_passed;
    return 0;
}

int test_object_type_path_and_slot_guards() {
    using nativemods::Phase2Services;

    // 1. Canonicalization & strict non-.ot rejection
    {
        std::string key, ot_file;
        CHECK(Phase2Services::canonicalize_object_type_path("Metadata/Pet/Mods/Maxwell/MaxwellPet", key, ot_file));
        CHECK(key == "Metadata/Pet/Mods/Maxwell/MaxwellPet");
        CHECK(ot_file == "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot");

        CHECK(Phase2Services::canonicalize_object_type_path("  \\Metadata\\Pet\\Mods\\Maxwell\\MaxwellPet.ot  ", key, ot_file));
        CHECK(key == "Metadata/Pet/Mods/Maxwell/MaxwellPet");
        CHECK(ot_file == "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot");

        CHECK(Phase2Services::canonicalize_object_type_path("///Metadata/Effects/Spells/fireball/fireball.OT", key, ot_file));
        CHECK(key == "Metadata/Effects/Spells/fireball/fireball");
        CHECK(ot_file == "Metadata/Effects/Spells/fireball/fireball.ot");

        // Dots in directory segments are allowed as long as the last segment is extensionless or ".ot".
        CHECK(Phase2Services::canonicalize_object_type_path("Metadata/Mods/v1.2/CustomEffect.Ot", key, ot_file));
        CHECK(key == "Metadata/Mods/v1.2/CustomEffect");
        CHECK(ot_file == "Metadata/Mods/v1.2/CustomEffect.ot");

        // All non-.ot extensions and malformed paths MUST be rejected!
        const char* bad_paths[] = {
            nullptr,
            "",
            "   ",
            "/",
            "\\",
            "Metadata/Pet/Mods/Maxwell/",
            "Metadata//Pet/MaxwellPet",
            "Metadata/../Pet/MaxwellPet",
            "Metadata/./Pet/MaxwellPet",
            ".ot",
            "Metadata/.ot",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.AO",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao.ot",
            "Metadata/Effects/Spells/breach/breach_ring.epk",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.pet",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.act",
            "Art/Textures/Maxwell.dds",
            "Art/Models/Maxwell.fmt",
            "Art/Models/Maxwell.smd",
            "Art/Models/Maxwell.ast",
            "Art/Models/Maxwell.mat",
            "Art/Models/Maxwell.sm",
            "Art/Models/Maxwell.amd",
            "Audio/Mods/Maxwell/stock_market.ogg",
            "Audio/Mods/Maxwell/click.wav",
            "Art/UI/MaxwellPanel.ui",
            "Data/Pet.datc64",
        };
        for (const char* bad : bad_paths) {
            CHECK(!Phase2Services::canonicalize_object_type_path(bad, key, ot_file));
            CHECK(key.empty() && ot_file.empty());
        }
    }

    // 2. C ABI entry points reject non-.ot paths with NM_ERR_INVALID_ARG up front
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);

        uint64_t handle = 0xDEADBEEFull;
        const char* bad_assets[] = {
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.ao",
            "Metadata/Effects/Spells/breach/breach_ring.epk",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.pet",
            "Metadata/Pet/Mods/Maxwell/MaxwellPet.act",
            "Art/Textures/Icon.dds",
            "Audio/Mods/Maxwell/stock_market.ogg",
        };
        for (const char* bad : bad_assets) {
            CHECK(nm_world_create_client_object(bad, 1.0f, 2.0f, 3.0f, &handle) == NM_ERR_INVALID_ARG);
            CHECK(handle == 0u);
            handle = 0xDEADBEEFull;
            CHECK(nm_world_create_client_object_ex(bad, 1.0f, 2.0f, 3.0f, 0.0f, 1.0f, &handle) == NM_ERR_INVALID_ARG);
            CHECK(handle == 0u);
            // world_play_effect accepts .ao via world.effect_task_vtable (reaching platform guard on Linux/synthetic),
            // while still rejecting every other asset extension (.epk/.pet/.act/.dds/.ogg) with NM_ERR_INVALID_ARG.
            const bool is_effect = std::string_view(bad).ends_with(".ao");
            CHECK(nm_world_play_effect(67108870u, bad) == (is_effect ? NM_ERR_NOT_SUPPORTED_ON_PLATFORM : NM_ERR_INVALID_ARG));
        }

        // Bare GEAL function name (no '/' or '.') still passes pre-validation and reaches platform check.
        CHECK(nm_world_play_effect(67108870u, "PlayBurstEffect") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        // 3. ObjectTypeSlot validation (guards against 0-component / abstract / failed slots before EntityManager)
        CHECK(!Phase2Services::validate_object_type_slot(nullptr));

        alignas(8) uint8_t fake_slot[0x50] = {};
        alignas(8) uint8_t fake_ot_data[0xA0] = {};
        void* fake_factories[2] = {reinterpret_cast<void*>(0x1000), reinterpret_cast<void*>(0x2000)};

        // load_state == 0 (unloaded lazy slot after existence verified) -> allowed
        CHECK(Phase2Services::validate_object_type_slot(fake_slot));

        // load_state == 3 (failed load w/ stored exception) -> rejected
        uint32_t state = 3u;
        std::memcpy(fake_slot + 0x40u, &state, sizeof(state));
        CHECK(!Phase2Services::validate_object_type_slot(fake_slot));

        // load_state == 2 with null ot_data -> rejected
        state = 2u;
        std::memcpy(fake_slot + 0x40u, &state, sizeof(state));
        CHECK(!Phase2Services::validate_object_type_slot(fake_slot));

        // load_state == 2 with valid ot_data pointer but 0 components (begin == end) -> rejected!
        void* ot_data_ptr = fake_ot_data;
        std::memcpy(fake_slot + 0x28u, &ot_data_ptr, sizeof(ot_data_ptr));
        uintptr_t comp_begin = reinterpret_cast<uintptr_t>(&fake_factories[0]);
        uintptr_t comp_end = comp_begin; // 0 components
        std::memcpy(fake_ot_data + 0x10u, &comp_begin, sizeof(comp_begin));
        std::memcpy(fake_ot_data + 0x18u, &comp_end, sizeof(comp_end));
        CHECK(!Phase2Services::validate_object_type_slot(fake_slot));

        // load_state == 2 with 2 components & is_abstract == 0 -> accepted!
        comp_end = reinterpret_cast<uintptr_t>(&fake_factories[2]);
        std::memcpy(fake_ot_data + 0x18u, &comp_end, sizeof(comp_end));
        CHECK(Phase2Services::validate_object_type_slot(fake_slot));

        // load_state == 2 with 2 components & is_abstract == 1 -> rejected!
        uint8_t is_abstract = 1u;
        std::memcpy(fake_ot_data + 0x88u, &is_abstract, sizeof(is_abstract));
        CHECK(!Phase2Services::validate_object_type_slot(fake_slot));
        is_abstract = 0u;
        std::memcpy(fake_ot_data + 0x88u, &is_abstract, sizeof(is_abstract));

        // 4. Full pre-flight + spawn pipeline: proves .ao/.epk -> NM_ERR_INVALID_ARG (0 game calls),
        //    missing .ot -> NM_ERR_NOT_FOUND (0 GetObjectType/create calls), empty slot -> NM_ERR_INVALID_ARG
        //    (0 create calls), and existing .ot -> canonical extensionless key + clean spawn!
        uint64_t ov_tok = 0;
        const char* kOverlayPath = "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot";
        auto ov_cb = [](const char* path, uint8_t** out_data, size_t* out_size, void*) -> nm_status_t {
            if (!path || (std::strcmp(path, "metadata/pet/mods/maxwell/maxwellpet.ot") != 0 &&
                          std::strcmp(path, "Metadata/Pet/Mods/Maxwell/MaxwellPet.ot") != 0)) {
                return NM_ERR_NOT_FOUND;
            }
            static const char kBody[] = "version 2\nextends \"Metadata/Pet/Pet\"\n";
            auto* copy = new uint8_t[sizeof(kBody) - 1u];
            std::memcpy(copy, kBody, sizeof(kBody) - 1u);
            *out_data = copy;
            *out_size = sizeof(kBody) - 1u;
            return NM_OK;
        };
        auto ov_free = [](uint8_t* p, void*) { delete[] p; };
        CHECK(nm_register_file_overlay(ov_cb, ov_free, nullptr, &ov_tok) == NM_OK);
        CHECK(nm_set_file_overlay_known_paths(ov_tok, &kOverlayPath, 1u) == NM_OK);

        struct MockSpawnState {
            int         overlay_calls = 0;
            int         fs_calls = 0;
            int         get_ot_calls = 0;
            int         create_calls = 0;
            bool        fs_has_file = false;
            void*       slot_to_return = nullptr;
            void*       ent_to_return = nullptr;
            std::string last_ot_file;
            std::string last_canonical_key;
        } mock{};
        uint8_t dummy_ent[16] = {};
        mock.slot_to_return = fake_slot;
        mock.ent_to_return = dummy_ent;

        Phase2Services::ClientObjectSpawnOps ops{};
        ops.has_overlay_file = [](const std::string& ot_file, void* ud) -> bool {
            auto* m = static_cast<MockSpawnState*>(ud);
            ++m->overlay_calls;
            m->last_ot_file = ot_file;
            size_t sz = 0;
            return nm_has_file_overlay(ot_file.c_str(), &sz) == NM_OK;
        };
        ops.fs_exists = [](const std::string& ot_file, void* ud) -> bool {
            auto* m = static_cast<MockSpawnState*>(ud);
            ++m->fs_calls;
            m->last_ot_file = ot_file;
            return m->fs_has_file;
        };
        ops.get_object_type = [](const std::string& key, void* ud) -> void* {
            auto* m = static_cast<MockSpawnState*>(ud);
            ++m->get_ot_calls;
            m->last_canonical_key = key;
            return m->slot_to_return;
        };
        ops.create_client_object = [](void* /*slot*/, void* ud) -> void* {
            auto* m = static_cast<MockSpawnState*>(ud);
            ++m->create_calls;
            return m->ent_to_return;
        };
        ops.user_data = &mock;

        void* spawned = nullptr;

        // 4a. Non-.ot (.ao / .epk) rejected with NM_ERR_INVALID_ARG; NEVER touches overlay/fs/GetObjectType/create!
        CHECK(Phase2Services::spawn_client_object_guarded("Metadata/Pet/Mods/Maxwell/MaxwellPet.ao", ops, &spawned) == NM_ERR_INVALID_ARG);
        CHECK(Phase2Services::spawn_client_object_guarded("Metadata/Effects/Spells/breach/breach_ring.epk", ops, &spawned) == NM_ERR_INVALID_ARG);
        CHECK(spawned == nullptr);
        CHECK(mock.overlay_calls == 0 && mock.fs_calls == 0 && mock.get_ot_calls == 0 && mock.create_calls == 0);

        // 4b. Missing .ot returns NM_ERR_NOT_FOUND; NEVER touches GetObjectType or world.create_client_object!
        CHECK(Phase2Services::spawn_client_object_guarded("Metadata/Effects/DoesNotExist.ot", ops, &spawned) == NM_ERR_NOT_FOUND);
        CHECK(spawned == nullptr);
        CHECK(mock.overlay_calls == 1 && mock.fs_calls == 1 && mock.last_ot_file == "Metadata/Effects/DoesNotExist.ot");
        CHECK(mock.get_ot_calls == 0 && mock.create_calls == 0);

        // 4c. Existing overlay .ot with 0-component slot rejected BEFORE create_client_object!
        comp_end = comp_begin;
        std::memcpy(fake_ot_data + 0x18u, &comp_end, sizeof(comp_end));
        CHECK(Phase2Services::spawn_client_object_guarded("\\Metadata\\Pet\\Mods\\Maxwell\\MaxwellPet.ot", ops, &spawned) == NM_ERR_INVALID_ARG);
        CHECK(spawned == nullptr);
        CHECK(mock.get_ot_calls == 1 && mock.last_canonical_key == "Metadata/Pet/Mods/Maxwell/MaxwellPet");
        CHECK(mock.create_calls == 0);

        // 4d. Existing overlay .ot with valid loaded ObjectTypeSlot spawns cleanly with extensionless key!
        comp_end = reinterpret_cast<uintptr_t>(&fake_factories[2]);
        std::memcpy(fake_ot_data + 0x18u, &comp_end, sizeof(comp_end));
        CHECK(Phase2Services::spawn_client_object_guarded("\\Metadata\\Pet\\Mods\\Maxwell\\MaxwellPet.OT", ops, &spawned) == NM_OK);
        CHECK(spawned == dummy_ent);
        CHECK(mock.get_ot_calls == 2 && mock.last_canonical_key == "Metadata/Pet/Mods/Maxwell/MaxwellPet");
        CHECK(mock.create_calls == 1);

        CHECK(nm_unregister_file_overlay(ov_tok) == NM_OK);
        CHECK(nm_shutdown() == NM_OK);
    }

    ++g_tests_passed;
    return 0;
}

int test_abi_070_area_transition_alloc_life_and_quest_flags() {
    using nativemods::Phase2Services;

    // 1. Exact ABI 0.7.0 struct layouts & tail slot offsets (preserved intact in ABI 0.9.0+)
    CHECK(NM_ABI_VERSION >= 0x00000700u);
    CHECK(sizeof(nm_abi_table_t) >= 1208u);
    CHECK(offsetof(nm_abi_table_t, world_get_player_allocation_key) == 8u + 145u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_world_item_allocation) == 8u + 146u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_entity_life_pools) == 8u + 147u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_has_player_quest_flag) == 8u + 148u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_list_player_quest_flags) == 8u + 149u * 8u);
    CHECK(sizeof(nm_area_info_t) == 352u);
    CHECK(offsetof(nm_area_info_t, hash16) == 0x14u);
    CHECK(offsetof(nm_area_info_t, transition_type) == 0x16u);
    CHECK(offsetof(nm_area_info_t, reserved) == 0x17u);
    CHECK(sizeof(nm_world_item_allocation_t) == 32u);
    CHECK(offsetof(nm_world_item_allocation_t, remaining_ms) == 0x14u);
    CHECK(offsetof(nm_world_item_allocation_t, is_permanently_allocated) == 0x18u);
    CHECK(offsetof(nm_world_item_allocation_t, is_allocated_to_other) == 0x19u);
    CHECK(offsetof(nm_world_item_allocation_t, is_allocated_to_local) == 0x1Au);
    CHECK(offsetof(nm_world_item_allocation_t, is_dropped_fresh) == 0x1Bu);
    CHECK(sizeof(nm_life_pool_t) == 28u);
    CHECK(offsetof(nm_life_pool_t, recharge_delay_sec) == 0x18u);
    CHECK(sizeof(nm_life_pools_t) == 96u);
    CHECK(offsetof(nm_life_pools_t, life) == 0x08u);
    CHECK(offsetof(nm_life_pools_t, mana) == 0x24u);
    CHECK(offsetof(nm_life_pools_t, energy_shield) == 0x40u);
    CHECK(offsetof(nm_life_pools_t, reserved2) == 0x5Cu);

    // 2. Verify all 21 new offsets exist with identical values in both 3.29.3d and 3.29.3c
    {
        uint32_t off_count_3d = 0u, off_count_3c = 0u;
        CHECK(nativemods::get_offset_table(NM_BUILD_3_29_3D_328228, off_count_3d) != nullptr && off_count_3d == 569u);
        CHECK(nativemods::get_offset_table(NM_BUILD_3_29_3C_327984, off_count_3c) != nullptr && off_count_3c == 569u);
        struct ExpectedOff {
            const char* name;
            size_t      offset;
        };
        const ExpectedOff expected[] = {
            {"components.player.allocation_key", 0x188u},
            {"components.player.quest_flags", 0x1B8u},
            {"components.player.league_quest_flags", 0x1D0u},
            {"items.world_item.allocation_duration_ms", 0x44u},
            {"items.world_item.permanently_allocated", 0x52u},
            {"components.life.hp_pool", 0x178u},
            {"components.life.mana_pool", 0x1C8u},
            {"components.life.es_pool", 0x210u},
            {"components.life.hp_flat_reserved", 0x188u},
            {"components.life.hp_reserved_permyriad", 0x18Cu},
            {"components.life.hp_recharge_delay", 0x1B8u},
            {"components.life.mana_flat_reserved", 0x1D8u},
            {"components.life.mana_reserved_permyriad", 0x1DCu},
            {"components.life.mana_recharge_delay", 0x208u},
            {"components.life.es_flat_reserved", 0x220u},
            {"components.life.es_reserved_permyriad", 0x224u},
            {"components.life.es_recharge_delay", 0x250u},
            {"components.life.corpse_usable", 0x26Au},
            {"components.life.prevent_corpse_sinking", 0x26Bu},
            {"network.instance_client.instance_details", 0xC298u},
            {"network.instance_details.transition_type", 0x84u},
        };
        for (const auto& e : expected) {
            const auto* o3d = nativemods::find_offset(NM_BUILD_3_29_3D_328228, e.name);
            const auto* o3c = nativemods::find_offset(NM_BUILD_3_29_3C_327984, e.name);
            CHECK(o3d != nullptr && o3d->offset == e.offset);
            CHECK(o3c != nullptr && o3c->offset == e.offset);
        }
    }

    // 3. AreaInfo.transition_type via InstanceClient+0xc298 -> InstanceDetails+0x84
    {
        const wchar_t* area_id_w = L"MapWorldsBeach";
        const wchar_t* area_name_w = L"Beach";
        alignas(8) uint8_t fake_row[0x160] = {};
        std::memcpy(fake_row + 0x00u, &area_id_w, sizeof(area_id_w));
        std::memcpy(fake_row + 0x08u, &area_name_w, sizeof(area_name_w));

        std::vector<uint8_t> fake_world(0xA00u, 0);
        const void* row_ptr = fake_row;
        std::memcpy(fake_world.data() + 0xB0u, &row_ptr, sizeof(row_ptr));

        std::vector<uint8_t> fake_ic(0xD000u, 0);
        alignas(8) uint8_t fake_details[0x100] = {};

        // Null instance_client -> transition_type == 0
        nm_area_info_t info{};
        CHECK(Phase2Services::read_area_info_from_structs(fake_world.data(), nullptr, info));
        CHECK(info.transition_type == 0u);

        // Null InstanceDetails* at +0xc298 -> transition_type == 0
        CHECK(Phase2Services::read_area_info_from_structs(fake_world.data(), fake_ic.data(), info));
        CHECK(info.transition_type == 0u);

        // Valid InstanceDetails* for every documented transition type (0,1,2,4,5,7)
        const void* details_ptr = fake_details;
        std::memcpy(fake_ic.data() + 0xC298u, &details_ptr, sizeof(details_ptr));
        const uint8_t types[] = {0u, 1u, 2u, 4u, 5u, 7u};
        for (uint8_t tt : types) {
            fake_details[0x84u] = tt;
            CHECK(Phase2Services::read_area_info_from_structs(fake_world.data(), fake_ic.data(), info));
            CHECK(info.transition_type == tt);
            CHECK(info.reserved == 0u);
        }
    }

    // 4. WorldItem allocation: FFA, timed local/other, wrap-safe tick rollover, permanent, fresh drop
    {
        auto make_wi = [](uint32_t owner, uint32_t raw_dur, uint32_t expire, uint8_t fresh, uint8_t perm) {
            std::vector<uint8_t> buf(0x60u, 0);
            std::memcpy(buf.data() + 0x40u, &owner, 4u);
            std::memcpy(buf.data() + 0x44u, &raw_dur, 4u);
            std::memcpy(buf.data() + 0x48u, &expire, 4u);
            buf[0x50u] = fresh;
            buf[0x52u] = perm;
            return buf;
        };

        nm_world_item_allocation_t alloc{};

        // 4a. FFA (owner == 0), even if stale permanent flag byte is set
        auto wi_ffa = make_wi(0u, 0u, 10000u, 1u, 1u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_ffa.data(), 42u, 777u, 5000u, alloc));
        CHECK(alloc.entity_id == 42u);
        CHECK(alloc.owner_allocation_key == 0u);
        CHECK(alloc.local_player_allocation_key == 777u);
        CHECK(alloc.remaining_ms == 0);
        CHECK(alloc.is_permanently_allocated == 1u);
        CHECK(alloc.is_allocated_to_other == 0u);
        CHECK(alloc.is_allocated_to_local == 0u);
        CHECK(alloc.is_dropped_fresh == 1u);

        // 4b. Timed allocation to other player (also strips bit 31 from duration_ms)
        auto wi_other = make_wi(999u, 0x80001388u, 15000u, 1u, 0u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_other.data(), 43u, 777u, 12000u, alloc));
        CHECK(alloc.duration_ms == 5000u);
        CHECK(alloc.expire_tick_ms == 15000u);
        CHECK(alloc.remaining_ms == 3000);
        CHECK(alloc.is_permanently_allocated == 0u);
        CHECK(alloc.is_allocated_to_other == 1u);
        CHECK(alloc.is_allocated_to_local == 0u);

        // 4c. Timed allocation to local player
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_other.data(), 43u, 999u, 12000u, alloc));
        CHECK(alloc.remaining_ms == 3000);
        CHECK(alloc.is_allocated_to_other == 0u);
        CHECK(alloc.is_allocated_to_local == 1u);

        // 4d. Expired timed allocation -> remaining_ms == 0, neither local nor other
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_other.data(), 43u, 777u, 15000u, alloc));
        CHECK(alloc.remaining_ms == 0);
        CHECK(alloc.is_allocated_to_other == 0u);
        CHECK(alloc.is_allocated_to_local == 0u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_other.data(), 43u, 777u, 20000u, alloc));
        CHECK(alloc.remaining_ms == 0);
        CHECK(alloc.is_allocated_to_other == 0u);

        // 4e. Wrap-safe 32-bit GetTickCount() rollover!
        auto wi_wrap = make_wi(999u, 5000u, 0x00000200u, 0u, 0u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_wrap.data(), 44u, 777u, 0xFFFFFF00u, alloc));
        CHECK(alloc.remaining_ms == 768);
        CHECK(alloc.is_allocated_to_other == 1u);
        CHECK(alloc.is_allocated_to_local == 0u);

        // Just past wraparound: now = 0x00000201 -> expired
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_wrap.data(), 44u, 777u, 0x00000201u, alloc));
        CHECK(alloc.remaining_ms == 0);
        CHECK(alloc.is_allocated_to_other == 0u);

        // 4f. Permanent allocation active even when expire_tick_ms is in the past; remaining_ms == 0
        auto wi_perm = make_wi(999u, 0u, 1000u, 0u, 1u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_perm.data(), 45u, 777u, 999999u, alloc));
        CHECK(alloc.is_permanently_allocated == 1u);
        CHECK(alloc.remaining_ms == 0);
        CHECK(alloc.is_allocated_to_other == 1u);
        CHECK(alloc.is_allocated_to_local == 0u);
        CHECK(Phase2Services::read_world_item_allocation_from_structs(wi_perm.data(), 45u, 999u, 999999u, alloc));
        CHECK(alloc.is_allocated_to_other == 0u);
        CHECK(alloc.is_allocated_to_local == 1u);
    }

    // 5. LifePool reservation rounding (exact 0x1401f2340 parity) & full Life struct read
    {
        CHECK(Phase2Services::compute_life_pool_total_reserved(1000, 0, 5000) == 500);
        CHECK(Phase2Services::compute_life_pool_total_reserved(1001, 0, 5000) == 501);    // ceil(500.5) = 501
        CHECK(Phase2Services::compute_life_pool_total_reserved(100, 10, 1) == 11);        // 10 + ceil(0.01) = 11
        CHECK(Phase2Services::compute_life_pool_total_reserved(1000, 200, 0) == 200);
        CHECK(Phase2Services::compute_life_pool_total_reserved(1001, 100, -150) == 85);   // 100 + ceil(-15.015) = 85
        CHECK(Phase2Services::compute_life_pool_total_reserved(0, 0, 5000) == 0);

        std::vector<uint8_t> fake_life(0x280u, 0);
        auto write_pool = [&](size_t base, int32_t cur, int32_t max_v, int32_t flat, int32_t perm, float delay) {
            std::memcpy(fake_life.data() + base + 0x10u, &flat, 4u);
            std::memcpy(fake_life.data() + base + 0x14u, &perm, 4u);
            std::memcpy(fake_life.data() + base + 0x2Cu, &max_v, 4u);
            std::memcpy(fake_life.data() + base + 0x30u, &cur, 4u);
            std::memcpy(fake_life.data() + base + 0x40u, &delay, 4u);
        };

        write_pool(0x178u, 3200, 5001, 100, 3500, 0.0f);   // HP: 100 + ceil(5001 * 0.35 = 1750.35) = 1851; unres = 3150
        write_pool(0x1C8u, 80,   1000, 50,  9600, 0.0f);   // Mana: 50 + 960 = 1010 > 1000 -> unres clamped to 0
        write_pool(0x210u, 1200, 2500, 0,   0,    1.75f);  // ES: delay 1.75s
        fake_life[0x26Au] = 1u;                            // corpse_usable
        fake_life[0x26Bu] = 0u;                            // prevent_corpse_sinking

        nm_life_pools_t pools{};
        CHECK(Phase2Services::read_life_pools_from_struct(fake_life.data(), 1234u, pools));
        CHECK(pools.entity_id == 1234u);
        CHECK(pools.corpse_usable == 1u);
        CHECK(pools.prevent_corpse_sinking == 0u);
        CHECK(pools.life.current == 3200 && pools.life.maximum == 5001);
        CHECK(pools.life.flat_reserved == 100 && pools.life.reserved_permyriad == 3500);
        CHECK(pools.life.total_reserved == 1851 && pools.life.unreserved_max == 3150);
        CHECK(pools.mana.current == 80 && pools.mana.maximum == 1000);
        CHECK(pools.mana.total_reserved == 1010 && pools.mana.unreserved_max == 0);
        CHECK(pools.energy_shield.current == 1200 && pools.energy_shield.maximum == 2500);
        CHECK(pools.energy_shield.total_reserved == 0 && pools.energy_shield.unreserved_max == 2500);
        CHECK(std::fabs(pools.energy_shield.recharge_delay_sec - 1.75f) < 1e-6f);
    }

    // 6. 9-byte unaligned packed QuestFlags (+0x1b8) & LeagueQuestFlags (+0x1d0)
    {
        auto append_block = [](std::vector<uint8_t>& raw, uint8_t block_idx, uint64_t mask) {
            const size_t pos = raw.size();
            raw.resize(pos + 9u);
            raw[pos] = block_idx;
            std::memcpy(raw.data() + pos + 1u, &mask, sizeof(mask));
        };

        // Offset by +1 byte inside storage so even block 0's u64 is deliberately unaligned!
        std::vector<uint8_t> storage(1u, 0xCCu);
        append_block(storage, 0u, (1ull << 0u) | (1ull << 63u));  // flags 0, 63
        append_block(storage, 1u, (1ull << 0u) | (1ull << 5u));   // flags 64, 69
        append_block(storage, 5u, (1ull << 10u));                 // flag 330
        append_block(storage, 255u, (1ull << 63u));               // flag 16383 (max)

        std::vector<uint8_t> fake_player(0x200u, 0);
        const uint8_t* vec_begin = storage.data() + 1u;
        const uint8_t* vec_end = storage.data() + storage.size();
        std::memcpy(fake_player.data() + 0x1B8u, &vec_begin, sizeof(vec_begin));
        std::memcpy(fake_player.data() + 0x1C0u, &vec_end, sizeof(vec_end));

        // HasFlag positive & negative & boundary checks
        int32_t has = -1;
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 1u, &has) == NM_OK && has == 0);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 63u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 64u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 69u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 330u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 16383u, &has) == NM_OK && has == 1);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 16384u, &has) == NM_OK && has == 0);
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0xFFFFFFFFu, &has) == NM_OK && has == 0);

        // Count-only query (out_flag_ids == nullptr)
        uint32_t count = 99u, total = 99u;
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, nullptr, 0u, &count, &total) == NM_OK);
        CHECK(count == 0u && total == 6u);

        // Truncated capacity
        uint32_t partial[3] = {};
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, partial, 3u, &count, &total) == NM_OK);
        CHECK(count == 3u && total == 6u);
        CHECK(partial[0] == 0u && partial[1] == 63u && partial[2] == 64u);

        // Full list (strictly ascending)
        uint32_t full[8] = {};
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, full, 8u, &count, &total) == NM_OK);
        CHECK(count == 6u && total == 6u);
        CHECK(full[0] == 0u && full[1] == 63u && full[2] == 64u &&
              full[3] == 69u && full[4] == 330u && full[5] == 16383u);

        // Unsorted & duplicate blocks at LeagueQuestFlags (+0x1d0) -> still returned sorted ascending & deduplicated!
        std::vector<uint8_t> unsorted;
        append_block(unsorted, 2u, 1ull << 3u);  // 131
        append_block(unsorted, 0u, 1ull << 4u);  // 4
        append_block(unsorted, 2u, 1ull << 1u);  // 129
        const uint8_t* u_begin = unsorted.data();
        const uint8_t* u_end = unsorted.data() + unsorted.size();
        std::memcpy(fake_player.data() + 0x1D0u, &u_begin, sizeof(u_begin));
        std::memcpy(fake_player.data() + 0x1D8u, &u_end, sizeof(u_end));
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1D0u, full, 8u, &count, &total) == NM_OK);
        CHECK(count == 3u && total == 3u);
        CHECK(full[0] == 4u && full[1] == 129u && full[2] == 131u);

        // Empty vector (nullptr, nullptr) -> NM_OK, 0 flags
        const uint8_t* null_ptr = nullptr;
        std::memcpy(fake_player.data() + 0x1B8u, &null_ptr, sizeof(null_ptr));
        std::memcpy(fake_player.data() + 0x1C0u, &null_ptr, sizeof(null_ptr));
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0u, &has) == NM_OK && has == 0);
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, full, 8u, &count, &total) == NM_OK);
        CHECK(count == 0u && total == 0u);

        // Malformed vector guards:
        // (a) Non-multiple-of-9 byte length
        const uint8_t* bad_end = vec_begin + 10u;
        std::memcpy(fake_player.data() + 0x1B8u, &vec_begin, sizeof(vec_begin));
        std::memcpy(fake_player.data() + 0x1C0u, &bad_end, sizeof(bad_end));
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0u, &has) == NM_ERR_GAME_EXCEPTION);
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, full, 8u, &count, &total) == NM_ERR_GAME_EXCEPTION);

        // (b) end < begin
        const uint8_t* rev_end = vec_begin - 9u;
        std::memcpy(fake_player.data() + 0x1C0u, &rev_end, sizeof(rev_end));
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0u, &has) == NM_ERR_GAME_EXCEPTION);
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, full, 8u, &count, &total) == NM_ERR_GAME_EXCEPTION);

        // (c) blocks > 256 (257 blocks = 2313 bytes)
        std::vector<uint8_t> oversized(257u * 9u, 0u);
        const uint8_t* ov_begin = oversized.data();
        const uint8_t* ov_end = oversized.data() + oversized.size();
        std::memcpy(fake_player.data() + 0x1B8u, &ov_begin, sizeof(ov_begin));
        std::memcpy(fake_player.data() + 0x1C0u, &ov_end, sizeof(ov_end));
        CHECK(Phase2Services::read_player_quest_flag_from_vector(fake_player.data(), 0x1B8u, 0u, &has) == NM_ERR_GAME_EXCEPTION);
        CHECK(Phase2Services::list_player_quest_flags_from_vector(
                  fake_player.data(), 0x1B8u, full, 8u, &count, &total) == NM_ERR_GAME_EXCEPTION);
    }

    // 7. C ABI entry-point argument validation & synthetic platform guards
    {
        uint32_t key = 0u;
        nm_world_item_allocation_t alloc{};
        nm_life_pools_t pools{};
        int32_t has = 0;
        uint32_t cnt = 0u, tot = 0u;

        // Before initialization -> NM_ERR_NOT_INITIALIZED
        CHECK(nm_world_get_player_allocation_key(0u, &key) == NM_ERR_NOT_INITIALIZED);
        CHECK(nm_world_get_world_item_allocation(1u, &alloc) == NM_ERR_NOT_INITIALIZED);
        CHECK(nm_world_get_entity_life_pools(0u, &pools) == NM_ERR_NOT_INITIALIZED);
        CHECK(nm_world_has_player_quest_flag(0u, 1u, 0, &has) == NM_ERR_NOT_INITIALIZED);
        CHECK(nm_world_list_player_quest_flags(0u, 0, nullptr, 0u, &cnt, &tot) == NM_ERR_NOT_INITIALIZED);

        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);

        // Null output args -> NM_ERR_INVALID_ARG
        CHECK(nm_world_get_player_allocation_key(0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_world_item_allocation(1u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_entity_life_pools(0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_has_player_quest_flag(0u, 1u, 0, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_player_quest_flags(0u, 0, nullptr, 0u, nullptr, &tot) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_player_quest_flags(0u, 0, nullptr, 0u, &cnt, nullptr) == NM_ERR_INVALID_ARG);

        // Valid args on synthetic build -> NM_ERR_NOT_SUPPORTED_ON_PLATFORM
        CHECK(nm_world_get_player_allocation_key(0u, &key) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_world_item_allocation(1u, &alloc) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_entity_life_pools(0u, &pools) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_has_player_quest_flag(0u, 1u, 0, &has) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_player_quest_flags(0u, 0, nullptr, 0u, &cnt, &tot) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

        CHECK(nm_shutdown() == NM_OK);
    }

    ++g_tests_passed;
    return 0;
}

int test_abi_080_overlay_runtime() {
    using namespace nativemods::overlay;

    // 1. Exact ABI 0.8.0 struct sizes & slot offsets (preserved intact in ABI 0.9.0+)
    CHECK(NM_ABI_VERSION >= 0x00000800u);
    CHECK(sizeof(nm_abi_table_t) >= 1304u);
    CHECK(sizeof(nm_overlay_state_t) == 64u);
    CHECK(sizeof(nm_overlay_config_t) == 32u);
    CHECK(offsetof(nm_abi_table_t, overlay_get_state) == 8u + 150u * 8u);
    CHECK(offsetof(nm_abi_table_t, overlay_send_input) == 8u + 161u * 8u);

    const nm_abi_table_t* tbl = nullptr;
    CHECK(nm_get_abi_table(&tbl) == NM_OK && tbl != nullptr);
    CHECK(tbl->overlay_get_state != nullptr);
    CHECK(tbl->overlay_set_visible != nullptr);
    CHECK(tbl->overlay_set_config != nullptr);
    CHECK(tbl->overlay_submit_frame != nullptr);
    CHECK(tbl->overlay_poll_events != nullptr);
    CHECK(tbl->overlay_upload_texture != nullptr);
    CHECK(tbl->overlay_destroy_texture != nullptr);
    CHECK(tbl->overlay_request_screenshot != nullptr);
    CHECK(tbl->overlay_read_screenshot != nullptr);
    CHECK(tbl->overlay_read_logs != nullptr);
    CHECK(tbl->overlay_set_window_mode != nullptr);
    CHECK(tbl->overlay_send_input != nullptr);

    // 2. Auto quarter-step scale parity (1080p -> 1.0, 1440p -> 1.25, 2160p -> 2.0, 720p -> 1.0)
    CHECK(OverlayRuntime::compute_auto_scale(720u) == 1.0f);
    CHECK(OverlayRuntime::compute_auto_scale(1080u) == 1.0f);
    CHECK(OverlayRuntime::compute_auto_scale(1440u) == 1.25f);
    CHECK(OverlayRuntime::compute_auto_scale(2160u) == 2.0f);

    // 3. Synthetic init lifecycle: state, config, visibility event emission, log ring, textures, screenshot
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x1000000u, nullptr) == NM_OK);
    OverlayRuntime::instance().reset_for_tests();

    nm_overlay_state_t st{};
    CHECK(nm_overlay_get_state(&st) == NM_OK);
    CHECK(st.struct_size == 64u);
    CHECK(st.backend == NM_OVERLAY_BACKEND_NONE);
    CHECK(st.visible == 0u);

    CHECK(nm_overlay_set_visible(1) == NM_OK);
    CHECK(nm_overlay_get_state(&st) == NM_OK && st.visible == 1u);

    uint8_t ev_buf[256] = {};
    uint32_t ev_len = 0;
    CHECK(nm_overlay_poll_events(ev_buf, sizeof(ev_buf), &ev_len) == NM_OK);
    CHECK(ev_len == 9u); // 8B header + 1B visible payload
    CHECK(ev_buf[0] == static_cast<uint8_t>(EvtKind::VisibilityChanged));
    CHECK(ev_buf[8] == 1u);

    // Reject bad magic on submit_frame
    const uint8_t bad_cmd[8] = {1, 2, 3, 4, 0, 0, 0, 0};
    CHECK(nm_overlay_submit_frame(bad_cmd, sizeof(bad_cmd), 1u) == NM_ERR_INVALID_ARG);

    // Build a valid LOV1 frame with BeginWindow -> Text -> BeginPlot -> PlotLine -> EndPlot -> EndWindow
    std::vector<uint8_t> cmd;
    auto push_val = [&](const auto& v) {
        const auto* p = reinterpret_cast<const uint8_t*>(&v);
        cmd.insert(cmd.end(), p, p + sizeof(v));
    };
    auto push_hdr = [&](CmdOp op) {
        push_val(static_cast<uint8_t>(op));
        push_val(uint8_t{0});
        push_val(uint16_t{0});
    };
    auto push_str = [&](const char* s) {
        const uint16_t n = static_cast<uint16_t>(std::strlen(s));
        push_val(n);
        cmd.insert(cmd.end(), reinterpret_cast<const uint8_t*>(s), reinterpret_cast<const uint8_t*>(s) + n);
    };

    push_val(kCmdMagic);
    push_val(uint32_t{6});
    push_hdr(CmdOp::BeginWindow);
    const size_t win_skip_off = cmd.size();
    push_val(uint32_t{0}); // patch later
    push_val(uint32_t{101});
    push_val(uint32_t{0});
    push_val(uint8_t{1});
    push_str("TestOverlay##1");

    push_hdr(CmdOp::Text);
    push_str("Hello 100% literal %s text");

    push_hdr(CmdOp::BeginPlot);
    const size_t plot_skip_off = cmd.size();
    push_val(uint32_t{0});
    push_val(200.0f);
    push_val(100.0f);
    push_val(uint32_t{0});
    push_val(uint8_t{1});
    push_val(0.0);
    push_val(20.0);
    push_str("FrameMs##p");
    push_str("Sample");
    push_str("ms");

    push_hdr(CmdOp::PlotLine);
    push_val(uint32_t{0xFF66D966u});
    push_val(uint8_t{1});
    push_val(uint32_t{3});
    push_val(0.0f);
    push_val(1.0f);
    push_val(8.0f);
    push_val(12.5f);
    push_val(9.2f);
    push_str("dt");

    push_hdr(CmdOp::EndPlot);
    const uint32_t plot_end = static_cast<uint32_t>(cmd.size());
    std::memcpy(cmd.data() + plot_skip_off, &plot_end, sizeof(plot_end));

    push_hdr(CmdOp::EndWindow);
    const uint32_t win_end = static_cast<uint32_t>(cmd.size());
    std::memcpy(cmd.data() + win_skip_off, &win_end, sizeof(win_end));

    CHECK(nm_overlay_submit_frame(cmd.data(), static_cast<uint32_t>(cmd.size()), 1u) == NM_OK);

    // Headless replay with ImGui + ImPlot + truncated-buffer safety
    uint32_t ops = 0;
    CHECK(OverlayRuntime::instance().execute_commands_headless(1600u, 900u, cmd.data(), static_cast<uint32_t>(cmd.size()), &ops));
    CHECK(ops >= 4u);
    // Truncated stream must never crash or leave ImGui stacks unbalanced
    CHECK(OverlayRuntime::instance().execute_commands_headless(1600u, 900u, cmd.data(), static_cast<uint32_t>(cmd.size() / 2u), &ops));

    // Interleaved nested scopes truncated mid-stream must unwind strictly LIFO (BeginChild -> BeginTable -> PushId -> BeginGroup -> BeginCanvas)
    {
        std::vector<uint8_t> nested;
        auto nv = [&](const auto& v) {
            const auto* p = reinterpret_cast<const uint8_t*>(&v);
            nested.insert(nested.end(), p, p + sizeof(v));
        };
        auto nh = [&](CmdOp op) { nv(static_cast<uint8_t>(op)); nv(uint8_t{0}); nv(uint16_t{0}); };
        auto ns = [&](const char* s) {
            const uint16_t n = static_cast<uint16_t>(std::strlen(s));
            nv(n);
            nested.insert(nested.end(), reinterpret_cast<const uint8_t*>(s), reinterpret_cast<const uint8_t*>(s) + n);
        };
        nv(kCmdMagic); nv(uint32_t{8});
        nh(CmdOp::BeginWindow); nv(uint32_t{9999}); nv(uint32_t{201}); nv(uint32_t{0}); nv(uint8_t{0}); ns("NestedLifo##n");
        nh(CmdOp::BeginChild);  nv(uint32_t{9999}); nv(uint32_t{202}); nv(300.0f); nv(200.0f); nv(uint32_t{0}); nv(uint32_t{0}); ns("ch##n");
        nh(CmdOp::BeginTable);  nv(uint32_t{9999}); nv(uint32_t{203}); nv(int32_t{2}); nv(uint32_t{0}); nv(0.0f); nv(0.0f); ns("tb##n");
        nh(CmdOp::TableNextRow); nv(uint32_t{0}); nv(0.0f);
        nh(CmdOp::TableNextColumn);
        nh(CmdOp::PushId); nv(uint32_t{42});
        nh(CmdOp::BeginGroup);
        nh(CmdOp::BeginCanvas); nv(uint32_t{9999}); nv(uint32_t{204}); nv(120.0f); nv(80.0f); nv(uint32_t{0xFF000000u});
        // Intentionally omit ALL End* opcodes to exercise full LIFO unwind.
        CHECK(OverlayRuntime::instance().execute_commands_headless(1600u, 900u, nested.data(), static_cast<uint32_t>(nested.size()), &ops));
        CHECK(ops == 8u);
        // Canvas size-change event should have been emitted once without hover.
        uint8_t cev[256] = {};
        uint32_t clen = 0;
        CHECK(nm_overlay_poll_events(cev, sizeof(cev), &clen) == NM_OK && clen >= 8u);
        CHECK(cev[0] == static_cast<uint8_t>(EvtKind::CanvasInput));
    }

    // InputText fixed-capacity & UTF-8 boundary truncation (strips CallbackResize, never overflows on >max_len)
    {
        std::vector<uint8_t> itcmd;
        auto iv = [&](const auto& v) {
            const auto* p = reinterpret_cast<const uint8_t*>(&v);
            itcmd.insert(itcmd.end(), p, p + sizeof(v));
        };
        auto ih = [&](CmdOp op) { iv(static_cast<uint8_t>(op)); iv(uint8_t{0}); iv(uint16_t{0}); };
        auto is = [&](const char* s) {
            const uint16_t n = static_cast<uint16_t>(std::strlen(s));
            iv(n);
            itcmd.insert(itcmd.end(), reinterpret_cast<const uint8_t*>(s), reinterpret_cast<const uint8_t*>(s) + n);
        };
        iv(kCmdMagic); iv(uint32_t{3});
        ih(CmdOp::BeginWindow); iv(uint32_t{9999}); iv(uint32_t{301}); iv(uint32_t{0}); iv(uint8_t{0}); is("InputWin##i");
        ih(CmdOp::InputText);
        iv(uint32_t{302});
        iv(uint32_t{1u << 18}); // ImGuiInputTextFlags_CallbackResize attempt from caller must be stripped
        iv(uint16_t{4});        // max_len = 4 bytes
        iv(uint8_t{1});         // force_set = 1
        is("##in_utf8");
        is("hint");
        is("abc\xE2\x82\xACxyz0123456789"); // euro sign spans bytes 3..5; must clamp cleanly to 3 bytes
        ih(CmdOp::EndWindow);
        CHECK(OverlayRuntime::instance().execute_commands_headless(1600u, 900u, itcmd.data(), static_cast<uint32_t>(itcmd.size()), &ops));
        CHECK(ops == 3u);

        // build_frame sequence dedup + empty submit clearing ghost frame
        CHECK(nm_overlay_submit_frame(itcmd.data(), static_cast<uint32_t>(itcmd.size()), 77u) == NM_OK);
        CHECK(OverlayRuntime::instance().build_frame(1600u, 900u, 1.0f / 60.0f, nullptr) != nullptr);
        CHECK(OverlayRuntime::instance().build_frame(1600u, 900u, 1.0f / 60.0f, nullptr) != nullptr);
        CHECK(nm_overlay_submit_frame(nullptr, 0u, 78u) == NM_OK);
        CHECK(OverlayRuntime::instance().build_frame(1600u, 900u, 1.0f / 60.0f, nullptr) == nullptr);
    }

    // Golden LOV1 byte vector (matches managed OverlayAndControlPlane150Tests.GoldenLov1Bytes_MatchesNativeLayout):
    // BeginWindow(id=1, flags=0, closable=0, title="G") + Text("hi") + EndWindow
    {
        const uint8_t golden[] = {
            0x4C, 0x4F, 0x56, 0x31, 0x03, 0x00, 0x00, 0x00, // "LOV1", count=3
            0x10, 0x00, 0x00, 0x00,                         // BeginWindow (0x10)
            0x28, 0x00, 0x00, 0x00,                         // skip_to = 40 (after EndWindow)
            0x01, 0x00, 0x00, 0x00,                         // id = 1
            0x00, 0x00, 0x00, 0x00,                         // flags = 0
            0x00,                                           // closable = 0
            0x01, 0x00, 'G',                                // "G"
            0x40, 0x00, 0x00, 0x00,                         // Text (0x40)
            0x02, 0x00, 'h', 'i',                           // "hi"
            0x11, 0x00, 0x00, 0x00,                         // EndWindow (0x11)
        };
        CHECK(sizeof(golden) == 40u);
        CHECK(OverlayRuntime::instance().execute_commands_headless(800u, 600u, golden, static_cast<uint32_t>(sizeof(golden)), &ops));
        CHECK(ops == 3u);
    }

    // Texture upload coalescing + destroy
    const uint8_t px[16] = {255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255};
    CHECK(nm_overlay_upload_texture(7u, 2u, 2u, px) == NM_OK);
    CHECK(nm_overlay_upload_texture(7u, 2u, 2u, px) == NM_OK);
    auto tex_ops = OverlayRuntime::instance().take_pending_textures();
    CHECK(tex_ops.size() == 1u && !tex_ops[0].destroy && tex_ops[0].texture_id == 7u);
    CHECK(nm_overlay_destroy_texture(7u) == NM_OK);
    tex_ops = OverlayRuntime::instance().take_pending_textures();
    CHECK(tex_ops.size() == 1u && tex_ops[0].destroy);

    // Screenshot request + completion round-trip
    uint64_t shot_id = 0;
    CHECK(nm_overlay_request_screenshot(1, &shot_id) == NM_OK && shot_id > 0u);
    uint32_t sw = 0, sh = 0, slen = 0;
    CHECK(nm_overlay_read_screenshot(shot_id, &sw, &sh, nullptr, 0u, &slen) == NM_ERR_NOT_FOUND);
    ScreenshotRequest req{};
    CHECK(OverlayRuntime::instance().try_take_screenshot_request(req) && req.request_id == shot_id && req.include_overlay);
    OverlayRuntime::instance().complete_screenshot(shot_id, 2u, 2u, std::vector<uint8_t>(px, px + 16), true);
    CHECK(nm_overlay_read_screenshot(shot_id, &sw, &sh, nullptr, 0u, &slen) == NM_ERR_BUFFER_TOO_SMALL);
    CHECK(sw == 2u && sh == 2u && slen == 16u);
    uint8_t shot_out[16] = {};
    CHECK(nm_overlay_read_screenshot(shot_id, &sw, &sh, shot_out, sizeof(shot_out), &slen) == NM_OK);
    CHECK(std::memcmp(shot_out, px, 16u) == 0);

    // Log ring read
    nativemods::logger_logf("INFO", "overlay_test_marker_080");
    char log_buf[8192] = {};
    uint32_t log_len = 0;
    uint64_t next_seq = 0;
    CHECK(nm_overlay_read_logs(0u, log_buf, sizeof(log_buf), &log_len, &next_seq) == NM_OK);
    CHECK(log_len > 0u && next_seq > 0u);

    // Config non-compounding scale clamp
    nm_overlay_config_t cfg{};
    cfg.struct_size = sizeof(cfg);
    cfg.toggle_vk = 0x2Du;
    cfg.snapshot_vk = 0x24u;
    cfg.scale_override = 10.0f; // clamps to 4.0
    cfg.opaque_background = 1u;
    cfg.enabled = 1u;
    CHECK(nm_overlay_set_config(&cfg) == NM_OK);
    CHECK(OverlayRuntime::instance().execute_commands_headless(1920u, 1080u, cmd.data(), static_cast<uint32_t>(cmd.size()), &ops));
    CHECK(nm_overlay_get_state(&st) == NM_OK && st.effective_scale == 4.0f);

    CHECK(nativemods::overlay::run_overlay_160_selftests() == 0);

    OverlayRuntime::instance().reset_for_tests();
    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

namespace {
// A call of the game's that reads an environment's two fog heights, then does `after`.
struct FogCall {
    float height[2] = {300.0f, -5000.0f};
    float from_camera[2] = {1.0f, 0.0f};
    const nativemods::FogLayer layers[2] = {{&height[0], &from_camera[0]}, {&height[1], &from_camera[1]}};
    float seen[2] = {};
    void (*after)(void*) = nullptr;

    static void run(void* raw) {
        auto* c = static_cast<FogCall*>(raw);
        std::memcpy(c->seen, c->height, sizeof(c->seen));
        if (c->after) c->after(c);
    }
};

#if defined(_WIN32) && !defined(_MSC_VER) && defined(__x86_64__)
void raise_msvc_throw(void*) {
    const ULONG_PTR args[4] = {0x19930520, 0, 0, reinterpret_cast<ULONG_PTR>(GetModuleHandleW(nullptr))};
    RaiseException(NM_MSVC_CXX_EXCEPTION_CODE, 0, 4, args);
}

extern "C" long CALLBACK nm_test_catch_all(EXCEPTION_POINTERS*, void*) { return EXCEPTION_EXECUTE_HANDLER; }

// Catches the way the game's own handlers do, by unwinding the frames in between.
NM_TEST_NOINLINE bool game_catches(void (*fn)(void*), void* ctx) {
    volatile bool caught = true;
    __try1(nm_test_catch_all)
    fn(ctx);
    caught = false;
    __except1
    return caught;
}
#endif
} // namespace

int test_abi_090_stage1_services() {
    using nativemods::FogLayer;
    using nativemods::HookEngine;
    using nativemods::LiveAudioManager;
    using nativemods::Phase4Services;
    using nativemods::Phase5Services;
    using nativemods::Phase6Services;

    // 1. Exact ABI 0.9.0 Stage 1 struct sizes, flag bits, and tail slot offsets (slots 162..200)
    CHECK(NM_ABI_VERSION == 0x00000C00u);
    CHECK(sizeof(nm_abi_table_t) == 1936u);
    CHECK(NM_PANEL_ESCAPE_MENU == (1u << 17));
    CHECK(sizeof(nm_inventory_info_t) == 24u);
    CHECK(sizeof(nm_item_extra_t) == 32u);
    CHECK(sizeof(nm_stash_tab_info_t) == 160u);
    CHECK(sizeof(nm_world_entity_extra_t) == 168u);
    CHECK(sizeof(nm_world_label_state_t) == 32u);
    CHECK(sizeof(nm_screens_panels_ex_t) == 112u);
    CHECK(sizeof(nm_camera_state_ex_t) == 240u);
    CHECK(sizeof(nm_camera_override_t) == 32u);
    CHECK(sizeof(nm_item_filter_entry_t) == 400u);
    CHECK(offsetof(nm_abi_table_t, ui_picture_set_texture_ex) == 8u + 162u * 8u);
    CHECK(offsetof(nm_abi_table_t, audio_play_ogg_3d) == 8u + 176u * 8u);
    CHECK(offsetof(nm_abi_table_t, inv_get_info) == 8u + 179u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_entity_extra) == 8u + 185u * 8u);
    CHECK(offsetof(nm_abi_table_t, screens_get_panel_handles) == 8u + 188u * 8u);
    CHECK(offsetof(nm_abi_table_t, chat_add_local) == 8u + 189u * 8u);
    CHECK(offsetof(nm_abi_table_t, camera_get_state_ex) == 8u + 190u * 8u);
    CHECK(offsetof(nm_abi_table_t, filter_list_installed) == 8u + 192u * 8u);
    CHECK(offsetof(nm_abi_table_t, stats_set_changed_callback) == 8u + 196u * 8u);
    CHECK(offsetof(nm_abi_table_t, lookup_offset) == 8u + 199u * 8u);
    CHECK(offsetof(nm_abi_table_t, lookup_constant) == 8u + 200u * 8u);

    // 2. Stage 1 pure bugfix helpers: tooltip RGBA rich-text markup, JSON array split, .ao-only effect validation
    {
        CHECK(Phase4Services::format_label_rich_text_color("Hello", 0u) == "Hello");
        CHECK(Phase4Services::format_label_rich_text_color("Chaos +5", 0xFF8800FFu) == "<rgb(255, 136, 0)>{Chaos +5}");
        CHECK(Phase4Services::format_label_rich_text_color("<rgb(1, 2, 3)>{Already}", 0x102030FFu) == "<rgb(1, 2, 3)>{Already}");
        CHECK(Phase4Services::format_label_rich_text_color(nullptr, 0xFFFFFFFFu).empty());
        CHECK(Phase6Services::strip_rgb_markup("<rgb(255, 136, 0)>{Chaos +5}") == "Chaos +5");
        CHECK(Phase6Services::strip_rgb_markup("Plain text") == "Plain text");
        CHECK(Phase6Services::strip_rgb_markup("<rgb(1,2,3)>{a} and <rgb(4,5,6)>{b}") == "a and b");

        std::vector<std::string> args;
        Phase4Services::split_json_array_elements("[42, \"hello, world\", true, {\"a\":[1,2]}, \"esc\\\"q\"]", args);
        CHECK(args.size() == 5u);
        CHECK(args[0] == "42");
        CHECK(args[1] == "\"hello, world\"");
        CHECK(args[2] == "true");
        CHECK(args[3] == "{\"a\":[1,2]}");
        CHECK(args[4] == "\"esc\\\"q\"");
        Phase4Services::split_json_array_elements("[]", args);
        CHECK(args.empty());
        Phase4Services::split_json_array_elements(nullptr, args);
        CHECK(args.empty());

        CHECK(!Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/breach/breach_ring.epk"));
        CHECK(!Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/breach/BREACH_RING.EPK"));
        CHECK(Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/fireball/fireball.ao"));
        CHECK(Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/FIREBALL/FIREBALL.AO"));
        CHECK(!Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/fireball/fireball.ot"));
        CHECK(!Phase5Services::is_effect_asset_path("Metadata/Effects/Spells/../../bad.ao"));
        CHECK(!Phase5Services::is_effect_asset_path("PlayBurstEffect"));
        CHECK(!Phase5Services::is_effect_asset_path(""));
        // The managed SimulatedNativeBridge test checks the same paths.
        CHECK(Phase5Services::is_effect_asset_path(
            Phase5Services::normalize_effect_path(" \\Metadata\\Effects\\Aura.AO\r\n")));
        for (const char* bad : {".ao", "dir/.ao", "dir/a.ao/", "./a.ao", "../a.ao", "a//b.ao", "a.ao\xC2\xA0"}) {
            CHECK(!Phase5Services::is_effect_asset_path(Phase5Services::normalize_effect_path(bad)));
        }
    }

    // 3. 3D Spatial Audio attenuation & C ABI playback/listener updates
    {
        CHECK(std::fabs(LiveAudioManager::compute_3d_attenuation(1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 100.0f, 500.0f) - 1.0f) < 1e-4f);
        CHECK(std::fabs(LiveAudioManager::compute_3d_attenuation(0.8f, 300.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 100.0f, 500.0f) - 0.4f) < 1e-4f);
        CHECK(std::fabs(LiveAudioManager::compute_3d_attenuation(0.8f, 600.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 100.0f, 500.0f) - 0.0f) < 1e-4f);

        // Gram-Schmidt orthogonalization for pitched camera forward + world-up (#41 review item #6)
        {
            float fx = 0.0f, fy = 0.70710678f, fz = -0.70710678f;
            float ux = 0.0f, uy = 0.0f,        uz = 1.0f;
            LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
            const float flen = std::sqrt(fx * fx + fy * fy + fz * fz);
            const float ulen = std::sqrt(ux * ux + uy * uy + uz * uz);
            const float dot  = fx * ux + fy * uy + fz * uz;
            CHECK(std::fabs(flen - 1.0f) < 1e-5f);
            CHECK(std::fabs(ulen - 1.0f) < 1e-5f);
            CHECK(std::fabs(dot) < 1e-5f);

            // Collinear fwd & up fallback produces valid unit orthogonal basis
            fx = 0.0f; fy = 0.0f; fz = 1.0f;
            ux = 0.0f; uy = 0.0f; uz = 1.0f;
            LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
            CHECK(std::fabs(fx * ux + fy * uy + fz * uz) < 1e-5f);
            CHECK(std::fabs(std::sqrt(ux * ux + uy * uy + uz * uz) - 1.0f) < 1e-5f);

            // Large finite forward vector (> 1.84e19f) must not overflow length squared to +Inf.
            fx = 1e20f; fy = 0.0f; fz = 0.0f;
            ux = 0.0f;  uy = 0.0f; uz = 1.0f;
            LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
            CHECK(std::isfinite(fx) && std::isfinite(fy) && std::isfinite(fz));
            CHECK(std::fabs(fx - 1.0f) < 1e-5f);
            CHECK(std::fabs(fy) < 1e-5f);
            CHECK(std::fabs(fz) < 1e-5f);
            CHECK(std::fabs(uz - 1.0f) < 1e-5f);

            // Large unnormalized up vector nearly collinear with fwd must normalize cleanly before Gram-Schmidt.
            fx = 0.0f; fy = 0.0f; fz = 1.0f;
            ux = 0.0f; uy = 1e10f; uz = 1e20f;
            LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
            CHECK(std::isfinite(ux) && std::isfinite(uy) && std::isfinite(uz));
            CHECK(std::fabs(fx * ux + fy * uy + fz * uz) < 1e-5f);
            CHECK(std::fabs(std::sqrt(ux * ux + uy * uy + uz * uz) - 1.0f) < 1e-5f);

            // Non-axis-aligned near-collinear inputs (|dot| > 0.99f) hit the perpendicular fallback axis
            // instead of losing orthogonality to float32 cancellation.
            {
                const float inv_s3 = 1.0f / std::sqrt(3.0f);
                fx = inv_s3; fy = inv_s3; fz = inv_s3;
                ux = 1.0f + 5e-6f; uy = 1.0f; uz = 1.0f;
                LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
                CHECK(std::isfinite(ux) && std::isfinite(uy) && std::isfinite(uz));
                CHECK(std::fabs(fx * ux + fy * uy + fz * uz) < 1e-5f);
                CHECK(std::fabs(std::sqrt(ux * ux + uy * uy + uz * uz) - 1.0f) < 1e-5f);
            }

            // Large finite coordinates in compute_3d_attenuation must compute in double and return 0.0f.
            CHECK(LiveAudioManager::compute_3d_attenuation(1.0f, 3e38f, 0.0f, 0.0f, -3e38f, 0.0f, 0.0f, 10.0f, 1200.0f) == 0.0f);
            CHECK(LiveAudioManager::compute_3d_attenuation(1.0f, 1e20f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 10.0f, 1200.0f) == 0.0f);
            // Overflow guard on mn * 10 when max_distance == 0.
            CHECK(LiveAudioManager::compute_3d_attenuation(1.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f,
                  std::numeric_limits<float>::max() * 0.5f, 0.0f) == 1.0f);

            // Zero and near-collinear `up` inputs must fall back to PoE's Z-down world_up = (0, 0, -1).
            {
                fx = 1.0f; fy = 0.0f; fz = 0.0f;
                ux = 0.0f; uy = 0.0f; uz = 0.0f;
                LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
                CHECK(std::fabs(ux) < 1e-5f && std::fabs(uy) < 1e-5f && std::fabs(uz + 1.0f) < 1e-5f);

                fx = 1.0f; fy = 0.0f; fz = 0.0f;
                ux = 1.0f; uy = 0.001f; uz = 0.0f;
                LiveAudioManager::orthogonalize_listener_axes(fx, fy, fz, ux, uy, uz);
                CHECK(std::fabs(ux) < 1e-5f && std::fabs(uy) < 1e-5f && std::fabs(uz + 1.0f) < 1e-5f);
            }

            // Subnormal max_distance = denorm_min() must never underflow min to 0 or produce min == max.
            {
                const float dmin = std::numeric_limits<float>::denorm_min();
                float mn = 0.0f, mx = 0.0f;
                LiveAudioManager::resolve_play_3d_distances(0.0f, dmin, mn, mx);
                CHECK(mn > 0.0f && mn == dmin);
                CHECK(mx > mn && mx == std::nextafter(dmin, std::numeric_limits<float>::infinity()));
                // Direct callers passing min >= max must also get strict mn < mx.
                LiveAudioManager::resolve_play_3d_distances(500.0f, 100.0f, mn, mx);
                CHECK(mn > 0.0f && mn < mx && mx == 100.0f);
                CHECK(LiveAudioManager::compute_3d_attenuation(1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, dmin) == 1.0f);
                CHECK(LiveAudioManager::compute_3d_attenuation(1.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f, dmin) == 0.0f);
            }

            // min_distance = FLT_MAX, max_distance = 0.0f must maintain mn < mx.
            {
                const float fmax = std::numeric_limits<float>::max();
                float mn = 0.0f, mx = 0.0f;
                LiveAudioManager::resolve_play_3d_distances(fmax, 0.0f, mn, mx);
                CHECK(mn < mx);
                CHECK(mx == fmax);
            }

            // set_channel_3d_attributes distance update with max_distance == 0 and min > existing max keeps min < max.
            // Position-only update (min == 0, max == 0) must preserve existing distances unchanged.
            {
                float new_min = 0.0f, new_max = 0.0f;
                CHECK(LiveAudioManager::resolve_channel_3d_distances(100.0f, 400.0f, 0.0f, 0.0f, new_min, new_max));
                CHECK(new_min == 100.0f && new_max == 400.0f);
                CHECK(LiveAudioManager::resolve_channel_3d_distances(500.0f, 400.0f, 0.0f, 0.0f, new_min, new_max));
                CHECK(new_min == 500.0f && new_max == 400.0f);
                CHECK(LiveAudioManager::resolve_channel_3d_distances(100.0f, 400.0f, 500.0f, 0.0f, new_min, new_max));
                CHECK(new_min == 500.0f);
                CHECK(new_min < new_max);
                CHECK(LiveAudioManager::resolve_channel_3d_distances(100.0f, 400.0f, 500.0f, 200.0f, new_min, new_max) == false);
            }

#if defined(_WIN32)
            // Failed Channel_Set3DAttributes must leave ActiveTrack state unchanged (commit-last)
            // and restore any prior global g_fmod.Channel_Set3DAttributes pointer.
            {
                LiveAudioManager mgr_fail;
                const int32_t th = mgr_fail.seed_native_3d_track_for_tests(10.0f, 20.0f, 30.0f, 50.0f, 200.0f);
                const auto prev_fn = LiveAudioManager::set_channel_3d_attr_fn_for_tests(
                    +[](void*, const void*, const void*) -> int32_t { return 30; /* FMOD_ERR_INVALID_HANDLE */ });
                struct RestoreAttrFn {
                    LiveAudioManager::ChannelSet3DAttrTestFn prev;
                    ~RestoreAttrFn() { (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(prev); }
                } restore{prev_fn};
                CHECK(mgr_fail.set_channel_3d_attributes(th, 99.0f, 88.0f, 77.0f, 0.0f, 0.0f) == NM_ERR_INVALID_ARG);
                // Changed non-zero distances on a fake track must not dereference tr.fmod_channel via Channel_Set3DMinMaxDistance.
                CHECK(mgr_fail.set_channel_3d_attributes(th, 99.0f, 88.0f, 77.0f, 75.0f, 300.0f) == NM_ERR_INVALID_ARG);
                float gx = 0, gy = 0, gz = 0, gmin = 0, gmax = 0;
                CHECK(mgr_fail.get_track_3d_for_tests(th, gx, gy, gz, gmin, gmax));
                CHECK(gx == 10.0f && gy == 20.0f && gz == 30.0f);
                CHECK(gmin == 50.0f && gmax == 200.0f);
                // Without a test override active, calling set_channel_3d_attributes on a fake track must not crash or dereference tr.fmod_channel.
                (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(nullptr);
                CHECK(mgr_fail.set_channel_3d_attributes(th, 15.0f, 25.0f, 35.0f, 0.0f, 0.0f) == NM_OK);
                mgr_fail.reset();
            }

            // On a real-path track (is_fake_for_tests = false), failed Channel_Set3DAttributes must roll back
            // Channel_Set3DMinMaxDistance to the previous (min_dist, max_dist) and leave ActiveTrack unchanged.
            {
                static int g_dist_calls = 0;
                static float g_dist_min[4] = {};
                static float g_dist_max[4] = {};
                g_dist_calls = 0;
                LiveAudioManager mgr_rb;
                const int32_t rh = mgr_rb.seed_native_3d_track_for_tests(10.0f, 20.0f, 30.0f, 50.0f, 200.0f, false);
                const auto prev_dist = LiveAudioManager::set_channel_3d_minmax_fn_for_tests(
                    +[](void*, float mn, float mx) -> int32_t {
                        if (g_dist_calls < 4) {
                            g_dist_min[g_dist_calls] = mn;
                            g_dist_max[g_dist_calls] = mx;
                        }
                        ++g_dist_calls;
                        return 0;
                    });
                const auto prev_attr = LiveAudioManager::set_channel_3d_attr_fn_for_tests(
                    +[](void*, const void*, const void*) -> int32_t { return 30; /* FMOD_ERR_INVALID_HANDLE */ });
                struct RestoreHooks {
                    LiveAudioManager::ChannelSet3DMinMaxDistTestFn prev_dist;
                    LiveAudioManager::ChannelSet3DAttrTestFn prev_attr;
                    ~RestoreHooks() {
                        (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(prev_attr);
                        (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(prev_dist);
                    }
                } restore_hooks{prev_dist, prev_attr};
                CHECK(mgr_rb.set_channel_3d_attributes(rh, 99.0f, 88.0f, 77.0f, 75.0f, 300.0f) == NM_ERR_INVALID_ARG);
                CHECK(g_dist_calls == 2);
                CHECK(g_dist_min[0] == 75.0f && g_dist_max[0] == 300.0f);
                CHECK(g_dist_min[1] == 50.0f && g_dist_max[1] == 200.0f);
                float gx = 0, gy = 0, gz = 0, gmin = 0, gmax = 0;
                CHECK(mgr_rb.get_track_3d_for_tests(rh, gx, gy, gz, gmin, gmax));
                CHECK(gx == 10.0f && gy == 20.0f && gz == 30.0f);
                CHECK(gmin == 50.0f && gmax == 200.0f);
                mgr_rb.reset();
            }

            // When rollback of Channel_Set3DMinMaxDistance also fails after Channel_Set3DAttributes fails,
            // cached (min_dist, max_dist) must reflect what FMOD last accepted so a subsequent call with the
            // old distances sees min_max_changed == true and restores FMOD.
            {
                static int g_rb_fail_dist_calls = 0;
                static float g_rb_fail_min[4] = {};
                static float g_rb_fail_max[4] = {};
                static int32_t g_rb_fail_attr_rc = 30;
                g_rb_fail_dist_calls = 0;
                g_rb_fail_attr_rc = 30;
                LiveAudioManager mgr_rb_fail;
                const int32_t rh = mgr_rb_fail.seed_native_3d_track_for_tests(10.0f, 20.0f, 30.0f, 50.0f, 200.0f, false);
                const auto prev_dist = LiveAudioManager::set_channel_3d_minmax_fn_for_tests(
                    +[](void*, float mn, float mx) -> int32_t {
                        const int idx = g_rb_fail_dist_calls++;
                        if (idx < 4) {
                            g_rb_fail_min[idx] = mn;
                            g_rb_fail_max[idx] = mx;
                        }
                        return idx == 1 ? 30 : 0; // forward succeeds, rollback fails, later restore succeeds
                    });
                const auto prev_attr = LiveAudioManager::set_channel_3d_attr_fn_for_tests(
                    +[](void*, const void*, const void*) -> int32_t { return g_rb_fail_attr_rc; });
                struct RestoreHooksRbFail {
                    LiveAudioManager::ChannelSet3DMinMaxDistTestFn prev_dist;
                    LiveAudioManager::ChannelSet3DAttrTestFn prev_attr;
                    ~RestoreHooksRbFail() {
                        (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(prev_attr);
                        (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(prev_dist);
                    }
                } restore_hooks{prev_dist, prev_attr};
                CHECK(mgr_rb_fail.set_channel_3d_attributes(rh, 99.0f, 88.0f, 77.0f, 75.0f, 300.0f) == NM_ERR_INVALID_ARG);
                CHECK(g_rb_fail_dist_calls == 2);
                float gx = 0, gy = 0, gz = 0, gmin = 0, gmax = 0;
                CHECK(mgr_rb_fail.get_track_3d_for_tests(rh, gx, gy, gz, gmin, gmax));
                CHECK(gx == 10.0f && gy == 20.0f && gz == 30.0f);
                CHECK(gmin == 75.0f && gmax == 300.0f);
                g_rb_fail_attr_rc = 0;
                CHECK(mgr_rb_fail.set_channel_3d_attributes(rh, 15.0f, 25.0f, 35.0f, 50.0f, 200.0f) == NM_OK);
                CHECK(g_rb_fail_dist_calls == 3);
                CHECK(g_rb_fail_min[2] == 50.0f && g_rb_fail_max[2] == 200.0f);
                CHECK(mgr_rb_fail.get_track_3d_for_tests(rh, gx, gy, gz, gmin, gmax));
                CHECK(gx == 15.0f && gy == 25.0f && gz == 35.0f);
                CHECK(gmin == 50.0f && gmax == 200.0f);
                mgr_rb_fail.reset();
            }

            // When Channel_Set3DMinMaxDistance is null on a real-path track, cached distances must not be updated.
            {
                LiveAudioManager mgr_null_dist;
                const int32_t rh = mgr_null_dist.seed_native_3d_track_for_tests(10.0f, 20.0f, 30.0f, 50.0f, 200.0f, false);
                const auto prev_dist = LiveAudioManager::set_channel_3d_minmax_fn_for_tests(nullptr);
                const auto prev_attr = LiveAudioManager::set_channel_3d_attr_fn_for_tests(
                    +[](void*, const void*, const void*) -> int32_t { return 0; });
                struct RestoreHooksNullDist {
                    LiveAudioManager::ChannelSet3DMinMaxDistTestFn prev_dist;
                    LiveAudioManager::ChannelSet3DAttrTestFn prev_attr;
                    ~RestoreHooksNullDist() {
                        (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(prev_attr);
                        (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(prev_dist);
                    }
                } restore_hooks{prev_dist, prev_attr};
                CHECK(mgr_null_dist.set_channel_3d_attributes(rh, 12.0f, 22.0f, 32.0f, 75.0f, 300.0f) == NM_OK);
                float gx = 0, gy = 0, gz = 0, gmin = 0, gmax = 0;
                CHECK(mgr_null_dist.get_track_3d_for_tests(rh, gx, gy, gz, gmin, gmax));
                CHECK(gx == 12.0f && gy == 22.0f && gz == 32.0f);
                CHECK(gmin == 50.0f && gmax == 200.0f);
                mgr_null_dist.reset();
            }
#endif

            // LiveAudioManager::reset() must restore default listener position and clear tracks.
            LiveAudioManager mgr;
            CHECK(mgr.set_listener_3d_attributes(100.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 0.0f, -1.0f) == NM_OK);
            int32_t h_before = 0;
            CHECK(mgr.play_ogg_3d("Audio/Mods/reset_test.ogg", 100.0f, 0.0f, 0.0f, 1.0f, 10.0f, 200.0f, 0, &h_before) == NM_OK);
            float vol_before = 0.0f;
            CHECK(mgr.get_effective_volume(h_before, &vol_before) == NM_OK);
            CHECK(std::fabs(vol_before - 1.0f) < 1e-5f);
            mgr.reset();
            CHECK(mgr.get_effective_volume(h_before, &vol_before) == NM_ERR_NOT_FOUND);
            int32_t h_closed = 0;
            CHECK(mgr.play_ogg_3d("Audio/Mods/reset_test.ogg", 100.0f, 0.0f, 0.0f, 1.0f, 10.0f, 200.0f, 0, &h_closed) == NM_ERR_NOT_INITIALIZED);
            CHECK(h_closed == 0);
            mgr.configure(std::string{}, 0, NM_BUILD_SYNTHETIC, nullptr, 42);
            CHECK(mgr.play_ogg_3d("Audio/Mods/reset_test.ogg", 100.0f, 0.0f, 0.0f, 1.0f, 10.0f, 200.0f, 0, &h_closed, 41) == NM_ERR_NOT_INITIALIZED);
            CHECK(h_closed == 0);
            int32_t h_after = 0;
            CHECK(mgr.play_ogg_3d("Audio/Mods/reset_test.ogg", 100.0f, 0.0f, 0.0f, 1.0f, 10.0f, 200.0f, 0, &h_after) == NM_OK);
            float vol_after = 0.0f;
            CHECK(mgr.get_effective_volume(h_after, &vol_after) == NM_OK);
            // Distance from reset listener (0,0,0) to (100,0,0) with min=10, max=200 -> 1 - 90/190.
            CHECK(std::fabs(vol_after - (1.0f - (90.0f / 190.0f))) < 1e-4f);
            mgr.reset();
        }

        CHECK(nm_initialize_for_build(NM_BUILD_3_29_3D_328228, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_OK);

        int32_t handle = 0;
        CHECK(nm_audio_play_ogg_3d(nullptr, 0.0f, 0.0f, 0.0f, 1.0f, 10.0f, 100.0f, 0, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_audio_play_ogg_3d("Audio/test.ogg", 0.0f, 0.0f, 0.0f, 1.0f, -1.0f, 100.0f, 0, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_audio_play_ogg_3d("Audio/test.ogg", 0.0f, 0.0f, 0.0f, 1.0f, 100.0f, 50.0f, 0, &handle) == NM_ERR_INVALID_ARG);
        CHECK(nm_audio_set_listener_3d(0.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f) == NM_OK);
        CHECK(nm_audio_set_listener_3d(std::nanf(""), 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f) == NM_ERR_INVALID_ARG);
        CHECK(nm_audio_play_ogg_3d("Audio/Mods/test3d.ogg", 50.0f, 0.0f, 0.0f, 0.9f, 10.0f, 200.0f, 1, &handle) == NM_OK);
        CHECK(handle > 0);
        int32_t playing = 0;
        CHECK(nm_audio_is_playing(handle, &playing) == NM_OK && playing == 1);
        CHECK(nm_audio_set_channel_3d(handle, 120.0f, 0.0f, 0.0f, 10.0f, 200.0f) == NM_OK);
        CHECK(nm_audio_set_channel_3d(handle, 120.0f, 0.0f, 0.0f, 250.0f, 200.0f) == NM_ERR_INVALID_ARG);
        CHECK(nm_audio_stop(handle) == NM_OK);
        CHECK(nm_audio_set_channel_3d(handle, 0.0f, 0.0f, 0.0f, 10.0f, 200.0f) == NM_ERR_NOT_FOUND);
    }

    // 4. Address Library offset & constant lookups (3.29.3d)
    {
        uint32_t off = 0;
        CHECK(nm_lookup_offset(nullptr, &off) == NM_ERR_INVALID_ARG);
        CHECK(nm_lookup_offset("network.instance_client.world", nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_lookup_offset("network.instance_client.world", &off) == NM_OK && off == 0xC278u);
        CHECK(nm_lookup_offset("ui.ingame_ui.chat_box", &off) == NM_OK && off == 0x540u);
        CHECK(nm_lookup_offset("ui.escape_state.escape_menu_iface", &off) == NM_OK && off == 0x7B0u);
        CHECK(nm_lookup_offset("components.buffs.active_begin", &off) == NM_OK && off == 0x160u);
        CHECK(nm_lookup_offset("items.mods_comp.req_level", &off) == NM_OK && off == 0x2BCu);
        CHECK(nm_lookup_offset("does.not.exist", &off) == NM_ERR_SYMBOL_NOT_FOUND);

        int64_t ival = 0;
        int32_t is_str = -1;
        char sbuf[64] = {};
        size_t slen = 0;
        CHECK(nm_lookup_constant(nullptr, &ival, sbuf, sizeof(sbuf), &slen, &is_str) == NM_ERR_INVALID_ARG);
        CHECK(nm_lookup_constant("rulesetS2cOpcode", &ival, sbuf, sizeof(sbuf), &slen, &is_str) == NM_OK);
        CHECK(ival == 0x2C9ll && is_str == 0 && std::strcmp(sbuf, "0x2c9") == 0);
        CHECK(nm_lookup_constant("gealClientBuiltinCount", &ival, nullptr, 0, nullptr, &is_str) == NM_OK);
        CHECK(ival == 724ll && is_str == 0);
        CHECK(nm_lookup_constant("chatFallbackPrefix", &ival, sbuf, 3u, &slen, &is_str) == NM_ERR_BUFFER_TOO_SMALL);
        CHECK(slen == 5u && is_str == 1);
        CHECK(nm_lookup_constant("chatFallbackPrefix", &ival, sbuf, sizeof(sbuf), &slen, &is_str) == NM_OK);
        CHECK(is_str == 1 && slen == 5u && std::strcmp(sbuf, "##NM ") == 0);
        CHECK(nm_lookup_constant("noSuchConst", &ival, nullptr, 0, nullptr, nullptr) == NM_ERR_SYMBOL_NOT_FOUND);
    }

    // 5. Vtable -> ControlKind classifier across all 16 known 3.29.3d vtables + unknown
    {
        auto check_vt = [](const char* sym_name, nm_ui_control_kind_t expected) -> bool {
            nm_symbol_info_t sym{};
            if (nm_lookup_symbol(sym_name, &sym) != NM_OK || sym.rva == 0) return false;
            return Phase6Services::classify_vtable_rva(NM_BUILD_3_29_3D_328228, sym.rva) == expected;
        };
        CHECK(check_vt("ui.vtable_frame",            NM_UI_CTRL_FRAME));
        CHECK(check_vt("ui.vtable_label",            NM_UI_CTRL_LABEL));
        CHECK(check_vt("ui.vtable_button",           NM_UI_CTRL_BUTTON));
        CHECK(check_vt("ui.vtable_textbox",          NM_UI_CTRL_TEXTBOX));
        CHECK(check_vt("ui.vtable_textbox_alt",      NM_UI_CTRL_TEXTBOX));
        CHECK(check_vt("ui.vtable_checkbox",         NM_UI_CTRL_CHECKBOX));
        CHECK(check_vt("ui.vtable_picture",          NM_UI_CTRL_PICTURE));
        CHECK(check_vt("ui.vtable_stack_layout",     NM_UI_CTRL_STACK_LAYOUT));
        CHECK(check_vt("ui.vtable_scrollable_frame", NM_UI_CTRL_SCROLLABLE_FRAME));
        CHECK(check_vt("ui.vtable_tab_container",    NM_UI_CTRL_TAB_CONTAINER));
        CHECK(check_vt("ui.vtable_combobox",         NM_UI_CTRL_COMBOBOX));
        CHECK(check_vt("ui.vtable_control_listbox",  NM_UI_CTRL_LISTBOX));
        CHECK(check_vt("ui.vtable_scrollbar",        NM_UI_CTRL_SCROLLBAR));
        CHECK(check_vt("ui.vtable_flow_layout",      NM_UI_CTRL_FLOW_LAYOUT));
        CHECK(check_vt("ui.vtable_item_popup",       NM_UI_CTRL_ITEM_POPUP));
        CHECK(check_vt("ui.vtable_tooltip_bubble",   NM_UI_CTRL_TOOLTIP_BUBBLE));
        CHECK(check_vt("ui.vtable_world_item_label", NM_UI_CTRL_WORLD_ITEM_LABEL));
        CHECK(Phase6Services::classify_vtable_rva(NM_BUILD_3_29_3D_328228, 0xDEADBEEFull) == NM_UI_CTRL_UNKNOWN);
        CHECK(Phase6Services::classify_vtable_rva(NM_BUILD_3_29_3D_328228, 0ull) == NM_UI_CTRL_UNKNOWN);
    }

    // A use-mode cursor points at a source cell. The map key is its item ID, even without a cursor view.
    {
        struct Slot { void* entity; int32_t x, y; };
        struct Node {
            Node* left;
            Node* parent;
            Node* right;
            uint8_t color, nil;
            uint8_t padding[6];
            uint32_t id;
            Slot* slot;
        };
        static_assert(offsetof(Node, id) == 0x20 && offsetof(Node, slot) == 0x28);
        uint8_t entities[2][16]{};
        Slot slots[] = {{entities[0], 1, 2}, {entities[1], 3, 4}};
        Node head{};
        Node root{&head, &head, &head, 0, 0, {}, 11u, &slots[0]};
        Node right{&head, &root, &head, 0, 0, {}, 42u, &slots[1]};
        head.parent = &root;
        root.right = &right;
        struct Inventory { Node* sentinel; uint64_t size; } inv{&head, 2u};

        nm_item_snapshot_t item{};
        item.inventory_id = 7u;
        item.grid_x = 3;
        item.grid_y = 4;
        CHECK(Phase6Services::find_source_cell(&inv, 0u, item) == entities[1]);
        CHECK(item.item_id == 42u && item.inventory_id == 7u && item.grid_x == 3 && item.grid_y == 4);
        item.grid_y = 2;
        CHECK(!Phase6Services::find_source_cell(&inv, 0u, item) && item.item_id == 0u);
        item.grid_x = 1;
        CHECK(Phase6Services::find_source_cell(&inv, 0u, item) == entities[0] && item.item_id == 11u);
        slots[0].entity = nullptr;
        CHECK(!Phase6Services::find_source_cell(&inv, 0u, item) && item.item_id == 0u);
        inv.size = 4097u;
        CHECK(!Phase6Services::find_source_cell(&inv, 0u, item));
    }

    // 6. StashTabInfo parser (0x68-byte records: UTF-16LE name +0x08, tab_id +0x28, colour +0x2c, stash_type +0x34, parent_folder_index +0x3a, flags +0x3d)
    {
        struct alignas(8) RawTabRec {
            uint8_t bytes[0x68];
        };
        RawTabRec recs[2] = {};
        auto init_rec = [](RawTabRec& r, const char* ascii_name, uint32_t tab_id, uint32_t colour, uint32_t stash_type, uint16_t parent_idx, uint8_t flags) {
            std::memset(&r, 0, sizeof(r));
            const size_t n = std::strlen(ascii_name);
            // Inline SSO MsvcWString16 at +0x08 (n <= 7)
            for (size_t i = 0; i < n && i < 7u; ++i) {
                const uint16_t ch = static_cast<uint16_t>(static_cast<unsigned char>(ascii_name[i]));
                std::memcpy(r.bytes + 0x08u + i * 2u, &ch, 2u);
            }
            const uint64_t sz = n;
            const uint64_t cap = 7u;
            std::memcpy(r.bytes + 0x18u, &sz, 8u);
            std::memcpy(r.bytes + 0x20u, &cap, 8u);
            std::memcpy(r.bytes + 0x28u, &tab_id, 4u);
            std::memcpy(r.bytes + 0x2Cu, &colour, 4u);
            std::memcpy(r.bytes + 0x34u, &stash_type, 4u);
            std::memcpy(r.bytes + 0x3Au, &parent_idx, 2u);
            r.bytes[0x3Du] = flags;
        };
        init_rec(recs[0], "Curr", 101u, 0x00FFAA22u, 3u, 0xFFFFu, 0x08u);
        init_rec(recs[1], "Maps", 102u, 0x003388CCu, 5u, 0x0000u, 0x20u);
        recs[0].bytes[0x3e] = 0xffu; // flags is one byte, even though the ABI field is uint32_t

        nm_stash_tab_info_t out[2] = {};
        uint32_t cnt = 0, total = 0;
        CHECK(Phase6Services::parse_stash_tab_info_buffer(
                  reinterpret_cast<const uint8_t*>(recs),
                  reinterpret_cast<const uint8_t*>(recs + 2),
                  0u /* personal */, out, 1u, &cnt, &total) == NM_OK);
        CHECK(cnt == 1u && total == 2u);
        CHECK(std::strcmp(out[0].name, "Curr") == 0);
        CHECK(out[0].tab_index == 0u && out[0].tab_id == 101u && out[0].stash_type == 3u && out[0].colour == 0x00FFAA22u);
        CHECK(out[0].flags == 0x08u && out[0].parent_folder_index == -1);

        CHECK(Phase6Services::parse_stash_tab_info_buffer(
                  reinterpret_cast<const uint8_t*>(recs),
                  reinterpret_cast<const uint8_t*>(recs + 2),
                  2u /* merchant */, out, 2u, &cnt, &total) == NM_OK);
        CHECK(out[0].stash_mode == 2u && out[0].flags == 0x08u);
        CHECK(out[1].stash_mode == 2u && out[1].flags == 0x20u);

        CHECK(Phase6Services::parse_stash_tab_info_buffer(
                  reinterpret_cast<const uint8_t*>(recs),
                  reinterpret_cast<const uint8_t*>(recs + 2),
                  1u /* guild */, out, 2u, &cnt, &total) == NM_OK);
        CHECK(cnt == 2u && total == 2u);
        CHECK(std::strcmp(out[1].name, "Maps") == 0);
        CHECK(out[1].tab_index == 1u && out[1].tab_id == 102u && out[1].stash_mode == 1u && out[1].parent_folder_index == 0);
    }

    // 7. Stash affinity unordered_map doubly-linked list parser
    {
        struct AffNode {
            AffNode* next;
            AffNode* prev;
            uint8_t  affinity_id;
            uint8_t  pad0;
            uint16_t tab_index;
            uint32_t pad1;
        };
        AffNode sentinel{}, n1{}, n2{};
        sentinel.next = &n1; sentinel.prev = &n2;
        n1.next = &n2;       n1.prev = &sentinel; n1.affinity_id = 1u; n1.tab_index = 4u;
        n2.next = &sentinel; n2.prev = &n1;       n2.affinity_id = 2u; n2.tab_index = 7u;

        nm_affinity_target_t targets[4] = {};
        uint32_t cnt = 0, total = 0;
        CHECK(Phase6Services::parse_affinity_unordered_list(&sentinel, 2u, targets, 4u, &cnt, &total) == NM_OK);
        CHECK(cnt == 2u && total == 2u);
        CHECK(targets[0].affinity_id == 1u && targets[0].tab_index == 4u);
        CHECK(targets[1].affinity_id == 2u && targets[1].tab_index == 7u);
    }

    // 8. GEAL stock builtin RB-tree enumerator (filters to domain_mask & 1 client-callable entries, sorted)
    {
        struct GealRbNode {
            GealRbNode*     left;
            GealRbNode*     parent;
            GealRbNode*     right;
            uint8_t         color;
            uint8_t         isnil;
            uint8_t         pad[6];
            const uint16_t* str_ptr;
            uint64_t        str_len;
            uint32_t        domain_mask;
            uint32_t        pad2;
        };
        const uint16_t s_alpha[] = {'A', 'l', 'p', 'h', 'a'};
        const uint16_t s_beta[]  = {'B', 'e', 't', 'a'};
        const uint16_t s_srv[]   = {'S', 'r', 'v'};
        GealRbNode head{}, n_alpha{}, n_beta{}, n_srv{};
        head.isnil = 1; head.left = &n_alpha; head.parent = &n_beta; head.right = &n_srv;
        n_alpha.isnil = 0; n_alpha.left = &head; n_alpha.right = &head; n_alpha.parent = &n_beta;
        n_alpha.str_ptr = s_alpha; n_alpha.str_len = 5u; n_alpha.domain_mask = 1u;
        n_beta.isnil = 0; n_beta.left = &n_alpha; n_beta.right = &n_srv; n_beta.parent = &head;
        n_beta.str_ptr = s_beta; n_beta.str_len = 4u; n_beta.domain_mask = 3u;
        n_srv.isnil = 0; n_srv.left = &head; n_srv.right = &head; n_srv.parent = &n_beta;
        n_srv.str_ptr = s_srv; n_srv.str_len = 3u; n_srv.domain_mask = 2u; // server-only (bit 0 clear)

        std::vector<std::string> names;
        CHECK(Phase6Services::enumerate_geal_name_tree(&head, 3u, names) == NM_OK);
        CHECK(names.size() == 2u);
        CHECK(names[0] == "Alpha" && names[1] == "Beta");
    }

    // 9. Camera overrides validation & reset lifecycle
    {
        nm_camera_override_t ov{};
        ov.struct_size = sizeof(ov);
        ov.mask = NM_CAM_OVERRIDE_OFFSET | NM_CAM_OVERRIDE_Z_ROTATION | NM_CAM_OVERRIDE_DISABLE_SHAKE;
        ov.offset_x = 12.5f;
        ov.offset_y = -4.0f;
        ov.offset_z = 25.0f;
        ov.z_rotation = 0.785f;
        ov.disable_shake = 1u;
        CHECK(nm_camera_set_overrides(&ov) == NM_OK);

        nm_camera_override_t active{};
        CHECK(Phase6Services::get_active_camera_override(active));
        CHECK(active.mask == ov.mask);
        CHECK(std::fabs(active.z_rotation - 0.785f) < 1e-5f);
        CHECK(active.disable_shake == 1u);

        // Stock-view fog is a bit of its own and needs no value
        nm_camera_override_t fog{};
        fog.struct_size = sizeof(fog);
        fog.mask = NM_CAM_OVERRIDE_STOCK_FOG;
        CHECK(nm_camera_set_overrides(&fog) == NM_OK);
        CHECK(Phase6Services::get_active_camera_override(active));
        CHECK(active.mask == NM_CAM_OVERRIDE_STOCK_FOG);

        // The camera stands at Z -1500, 500 above the game's own camera (Z grows downwards)
        const auto kept = [](float height, float from_camera) {
            return Phase6Services::stock_view_fog_height(height, from_camera, -1500.0f, 500.0f);
        };
        CHECK(kept(0.0f, 1.0f) == 500.0f);       // starts at the camera
        CHECK(kept(300.0f, 1.0f) == 800.0f);     // starts below it
        CHECK(kept(-2000.0f, 1.0f) == 500.0f);   // starts far above it
        CHECK(kept(-5000.0f, 0.0f) == -1000.0f); // world Z above both cameras
        CHECK(kept(-200.0f, 0.0f) == -200.0f);   // world Z near the ground

        // A camera within the game's own range, or one without a usable position, leaves the height alone
        constexpr float kInf = std::numeric_limits<float>::infinity();
        constexpr float kMax = std::numeric_limits<float>::max();
        for (const float from_camera : {0.0f, 1.0f}) {
            for (const float extra : {0.0f, -500.0f, kInf, -kInf, std::nanf("")}) {
                CHECK(Phase6Services::stock_view_fog_height(300.0f, from_camera, -1500.0f, extra) == 300.0f);
            }
        }
        CHECK(Phase6Services::stock_view_fog_height(300.0f, 0.0f, kInf, 500.0f) == 300.0f);
        CHECK(Phase6Services::stock_view_fog_height(300.0f, 0.0f, std::nanf(""), 500.0f) == 300.0f);
        CHECK(Phase6Services::stock_view_fog_height(300.0f, 0.0f, kMax, kMax) == 300.0f);
        CHECK(Phase6Services::stock_view_fog_height(kMax, 1.0f, -1500.0f, kMax) == kMax);

        // Both heights change for the length of the call, and go back however it ends
        FogCall fog_call;
        const FogLayer(&layers)[2] = fog_call.layers;
        const auto run = [&](void (*after)(void*), float extra = 500.0f) {
            fog_call.after = after;
            fog_call.seen[0] = fog_call.seen[1] = 0.0f;
            Phase6Services::call_with_stock_view_fog(layers, -1500.0f, extra, &FogCall::run, &fog_call);
        };
        const auto saw = [&](float linear, float exponential) {
            return fog_call.seen[0] == linear && fog_call.seen[1] == exponential && fog_call.height[0] == 300.0f &&
                   fog_call.height[1] == -5000.0f;
        };
        run(nullptr);
        CHECK(saw(800.0f, -1000.0f));
        run(nullptr, kInf);
        CHECK(saw(300.0f, -5000.0f));
        bool threw = false;
        try {
            run([](void*) { throw 1; });
        } catch (int) {
            threw = true;
        }
        CHECK(threw && saw(800.0f, -1000.0f));
        // A height the game sets during the call is the game's to keep
        run([](void* raw) { static_cast<FogCall*>(raw)->height[0] = 42.0f; });
        CHECK(fog_call.height[0] == 42.0f && fog_call.height[1] == -5000.0f);
        fog_call.height[0] = 300.0f;
#if defined(_WIN32) && !defined(_MSC_VER) && defined(__x86_64__)
        // The game's own exceptions run no destructors here. The next host start fails if host work is left over.
        CHECK(game_catches([](void* raw) { (*static_cast<decltype(run)*>(raw))(&raise_msvc_throw); },
                           const_cast<void*>(static_cast<const void*>(&run))));
        CHECK(saw(800.0f, -1000.0f));
#endif
#if defined(_WIN32)
        // Memory that turns read-only after it was checked: the write faults, and the game's call still runs
        auto* page = static_cast<float*>(VirtualAlloc(nullptr, 0x1000, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        CHECK(page != nullptr);
        page[0] = 300.0f;
        const FogLayer stale[2] = {{page, &fog_call.from_camera[0]}, layers[1]};
        const auto run_stale = [&](void (*after)(void*)) {
            fog_call.after = after;
            fog_call.seen[1] = 0.0f;
            Phase6Services::call_with_stock_view_fog(stale, -1500.0f, 500.0f, &FogCall::run, &fog_call);
            return page[0];
        };
        static DWORD old_protect = 0;
        static float* protect = page;
        const auto make_read_only = [](void*) { VirtualProtect(protect, 0x1000, PAGE_READONLY, &old_protect); };
        CHECK(run_stale(nullptr) == 300.0f);
        CHECK(run_stale(make_read_only) == 800.0f); // protected during the call: cannot go back
        CHECK(run_stale(nullptr) == 800.0f);        // protected before the change
        CHECK(fog_call.seen[1] == -1000.0f && fog_call.height[1] == -5000.0f);
        CHECK(VirtualFree(page, 0, MEM_RELEASE) != 0);
#endif

        // Non-finite float rejected
        nm_camera_override_t bad = ov;
        bad.z_rotation = std::nanf("");
        CHECK(nm_camera_set_overrides(&bad) == NM_ERR_INVALID_ARG);

        // nullptr clears overrides
        CHECK(nm_camera_set_overrides(nullptr) == NM_OK);
        CHECK(!Phase6Services::get_active_camera_override(active));
    }

    // 10. Entity lifecycle & Stat-changed callbacks + deterministic dispatchers
    {
        struct LifecycleLog { int spawned = 0; int removed = 0; uint32_t last_id = 0; } lc{};
        CHECK(nm_world_set_entity_lifecycle_callback(
            [](int32_t kind, uint32_t eid, const nm_world_entity_snapshot_t*, void* ud) {
                auto* l = static_cast<LifecycleLog*>(ud);
                l->last_id = eid;
                if (kind == NM_ENTITY_EVT_SPAWNED) ++l->spawned;
                if (kind == NM_ENTITY_EVT_REMOVED) ++l->removed;
            }, &lc) == NM_OK);
        nm_world_entity_snapshot_t snap{};
        snap.entity_id = 4201u;
        nm_dispatch_entity_lifecycle(NM_ENTITY_EVT_SPAWNED, 4201u, &snap);
        nm_dispatch_entity_lifecycle(NM_ENTITY_EVT_REMOVED, 4201u, nullptr);
        CHECK(lc.spawned == 1 && lc.removed == 1 && lc.last_id == 4201u);
        CHECK(nm_world_set_entity_lifecycle_callback(nullptr, nullptr) == NM_OK);
        nm_dispatch_entity_lifecycle(NM_ENTITY_EVT_SPAWNED, 9999u, nullptr);
        CHECK(lc.spawned == 1);

        struct StatLog { int count = 0; uint32_t eid = 0; int32_t stat = 0; int32_t val = 0; } sl{};
        CHECK(nm_stats_set_changed_callback(
            [](uint32_t eid, int32_t stat_id, int32_t new_val, void* ud) {
                auto* s = static_cast<StatLog*>(ud);
                ++s->count; s->eid = eid; s->stat = stat_id; s->val = new_val;
            }, &sl) == NM_OK);
        nm_dispatch_stat_changed(77u, 1024, 99);
        CHECK(sl.count == 1 && sl.eid == 77u && sl.stat == 1024 && sl.val == 99);
        CHECK(nm_stats_set_changed_callback(nullptr, nullptr) == NM_OK);
        nm_dispatch_stat_changed(77u, 1024, 100);
        CHECK(sl.count == 1);
    }

    // 11. Verify Phase 6 hooked code prologues decode cleanly >= 14B via HookEngine::compute_stolen_length
    {
        auto hex_to_bytes = [](const char* hex) -> std::vector<uint8_t> {
            std::vector<uint8_t> out;
            const size_t n = std::strlen(hex) / 2u;
            out.reserve(n);
            for (size_t i = 0; i < n; ++i) {
                auto nib = [](char c) -> uint8_t {
                    if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
                    if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
                    return static_cast<uint8_t>(c - 'A' + 10);
                };
                out.push_back(static_cast<uint8_t>((nib(hex[i * 2]) << 4) | nib(hex[i * 2 + 1])));
            }
            return out;
        };
        const char* p6_hooks[] = {
            "world.entity_mgr_insert",
            "world.entity_mgr_remove",
            "stats.notify_listeners",
            "world.camera_ctrl_update",
            "world.apply_environment",
        };
        for (const char* name : p6_hooks) {
            nm_symbol_info_t sym{};
            CHECK(nm_lookup_symbol(name, &sym) == NM_OK);
            CHECK(sym.kind == NM_SYM_CODE && sym.expected_bytes_hex != nullptr);
            std::vector<uint8_t> bytes = hex_to_bytes(sym.expected_bytes_hex);
            bytes.resize(32u, 0x90u);
            CHECK(HookEngine::compute_stolen_length(bytes.data(), HookEngine::kAbsJumpSize) >= HookEngine::kAbsJumpSize);
        }
    }

    // 12. Null/invalid-arg & platform-guard checks across all Stage 1 ABI 0.9.0 exports
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        uint8_t dummy[16] = {};
        uint8_t dummy2[16] = {};
        char buf[64] = {};
        size_t len = 0;
        int32_t kind = 0;
        uint32_t cnt = 0, total = 0;
        void* page = nullptr;
        nm_inventory_info_t inv_info{};
        nm_item_extra_t item_ex{};
        nm_world_entity_extra_t ent_ex{};
        nm_world_label_state_t lbl_st{};
        nm_screens_panels_ex_t panels{};
        nm_camera_state_ex_t cam_ex{};
        nm_item_filter_result_t filt_res{};

        CHECK(nm_ui_picture_set_texture_ex(nullptr, "Art/x.dds", 1) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_picture_set_texture_ex(dummy, "Art/x.dds", 1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_scrollable_set_range(nullptr, 0.0f, 100.0f) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_scrollable_set_range(dummy, 0.0f, 100.0f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_scrollable_update_bounds(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_scrollable_update_bounds(dummy) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_tab_container_add_tab_ex(nullptr, "T", nullptr, 0, 0, &page) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_tab_container_add_tab_ex(dummy, "T", "Art/icon.dds", 0, 0, &page) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_tab_container_clear_tabs(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_tab_container_clear_tabs(dummy) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_combobox_get_selected_text(nullptr, buf, sizeof(buf), &len) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_get_selected_text(dummy, buf, sizeof(buf), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        int32_t combo_open = 7;
        CHECK(nm_ui_combobox_is_open(nullptr, &combo_open) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_is_open(dummy, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_is_open(dummy, &combo_open) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(combo_open == 0);
        CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.combobox.is_open") != nullptr);
        CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.combobox.is_open")->offset == 0x508u);
        int32_t combo_closed = 7;
        CHECK(nm_ui_combobox_close_dropdown(nullptr, &combo_closed) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_close_dropdown(dummy, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_close_dropdown(dummy, &combo_closed) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(combo_closed == 0);
        int32_t drop_height = 7;
        CHECK(nm_ui_combobox_get_drop_height(nullptr, &drop_height) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_get_drop_height(dummy, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_get_drop_height(dummy, &drop_height) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(drop_height == 0);
        CHECK(nm_ui_combobox_set_drop_height(nullptr, 100) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_set_drop_height(dummy, 0) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_set_drop_height(dummy, -5) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_combobox_set_drop_height(dummy, 100) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.combobox.drop_height") != nullptr);
        CHECK(nativemods::find_offset(NM_BUILD_3_29_3D_328228, "ui.combobox.drop_height")->offset == 0x50Cu);
        CHECK(nm_ui_set_auto_width(nullptr, 1) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_set_auto_width(dummy, 1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_label_set_color(nullptr, 0xFFFFFFFFu) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_label_set_color(dummy, 0xFFFFFFFFu) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_get_text(nullptr, buf, sizeof(buf), &len) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_get_text(dummy, buf, sizeof(buf), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_classify_control(nullptr, &kind) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_classify_control(dummy, &kind) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_add_child(nullptr, dummy, -1) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_add_child(dummy, dummy, -1) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_add_child(dummy, dummy2, -1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_ingame_close_all_panels() == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_split_window_show(1u, 1u, 0u, 0u, 0u) == NM_ERR_INVALID_ARG);
        CHECK(nm_ui_split_window_show(1u, 1u, 10u, 0u, 0u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_ui_inventory_set_cosmetics(1) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_inv_get_info(1u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_inv_get_info(1u, &inv_info) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_inv_list_items(1u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_inv_list_items(1u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_item_get_extra(nullptr, &item_ex) == NM_ERR_INVALID_ARG);
        CHECK(nm_item_get_extra(dummy, &item_ex) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_stash_list_tabs(0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_stash_list_tabs(0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_stash_select_tab(99u, 0u) == NM_ERR_INVALID_ARG);
        CHECK(nm_stash_select_tab(0u, 0u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_stash_get_affinities(0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_stash_get_affinities(0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_entity_extra(1u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_entity_extra(1u, &ent_ex) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_label_state(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_label_state(&lbl_st) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_screens_get_panel_handles(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_screens_get_panel_handles(&panels) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_chat_add_local(nullptr, nullptr, 0xFFFFFFFFu) == NM_ERR_INVALID_ARG);
        CHECK(nm_chat_add_local("LECE", "LECE v1.6.0 Initialized.", 0xFF66D966u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_camera_get_state_ex(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_camera_get_state_ex(&cam_ex) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_list_installed(nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_list_installed(nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_select(nullptr, 0u) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_select("Strict", 0u) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_parse_and_evaluate(nullptr, 1u, &filt_res, nullptr, 0, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_parse_and_evaluate("Show", 1u, &filt_res, buf, sizeof(buf), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_filter_get_world_item_custom_sound(1u, nullptr, 0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_filter_get_world_item_custom_sound(1u, buf, sizeof(buf), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_geal_get_stock_builtin_count(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_geal_get_stock_builtin_count(&cnt) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_geal_get_stock_builtin_at(0u, nullptr, 0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_geal_get_stock_builtin_at(0u, buf, sizeof(buf), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    }

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

int test_abi_090_stage2_gamestate() {
    using nativemods::HookEngine;
    using nativemods::Phase6Services;

    // 1. Exact ABI 0.9.0 Stage 2 struct layouts & appended slot offsets (slots 201..222; table is 233 slots, 1872 bytes)
    CHECK(NM_ABI_VERSION == 0x00000C00u);
    CHECK(sizeof(nm_abi_table_t) == 1936u);
    CHECK(sizeof(nm_item_details_t) == 320u);
    CHECK(sizeof(nm_item_mod_t) == 192u);
    CHECK(sizeof(nm_item_sockets_t) == 80u);
    CHECK(sizeof(nm_buff_info_t) == 240u);
    CHECK(sizeof(nm_player_identity_t) == 104u);
    CHECK(sizeof(nm_actor_state_t) == 64u);
    CHECK(sizeof(nm_actor_skill_t) == 112u);
    CHECK(sizeof(nm_deployed_object_t) == 16u);
    CHECK(sizeof(nm_terrain_info_t) == 40u);
    CHECK(sizeof(nm_minimap_icon_t) == 112u);
    CHECK(sizeof(nm_passive_tree_state_t) == 48u);
    CHECK(sizeof(nm_ground_effect_t) == 40u);
    CHECK(sizeof(nm_screens_panels_p2_t) == 88u);
    CHECK(offsetof(nm_abi_table_t, item_get_details) == 8u + 201u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_list_entity_buffs) == 8u + 204u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_player_identity) == 8u + 206u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_terrain_info) == 8u + 211u * 8u);
    CHECK(offsetof(nm_abi_table_t, screens_get_p2_panels) == 8u + 220u * 8u);
    CHECK(offsetof(nm_abi_table_t, net_unregister_packet_observer) == 8u + 222u * 8u);

    CHECK(nm_initialize_for_build(NM_BUILD_3_29_3D_328228, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_OK);

    // 2. Batch 1: MagicProperties ModRecord parser (implicit + fractured explicit + crafted explicit) & SocketsComponent parser
    {
        struct alignas(8) FakeModsRow {
            uint8_t bytes[0x270];
        };
        struct alignas(8) FakeModRecord {
            uint8_t bytes[0x38];
        };
        const uint16_t id_imp[]  = {'E','x','a','r','c','h','M','o','d',0};
        const uint16_t nm_imp[]  = {'S','e','a','r','i','n','g',0};
        const uint16_t id_frac[] = {'L','i','f','e','M','o','d',0};
        const uint16_t nm_frac[] = {'O','f',' ','H','e','a','r','t',0};
        const uint16_t id_cft[]  = {'B','e','n','c','h','R','e','s',0};
        const uint16_t nm_cft[]  = {'C','r','a','f','t','e','d',0};

        FakeModsRow r_imp{}, r_frac{}, r_cft{};
        auto init_row = [](FakeModsRow& r, const uint16_t* id, const uint16_t* nm, uint16_t h16, int32_t dom, int32_t gen, uint32_t h32) {
            std::memset(&r, 0, sizeof(r));
            std::memcpy(r.bytes + 0x00u, &id, sizeof(id));
            std::memcpy(r.bytes + 0x08u, &h16, sizeof(h16));
            std::memcpy(r.bytes + 0x5Eu, &dom, sizeof(dom));
            std::memcpy(r.bytes + 0x62u, &nm, sizeof(nm));
            std::memcpy(r.bytes + 0x6Au, &gen, sizeof(gen));
            std::memcpy(r.bytes + 0x265u, &h32, sizeof(h32));
        };
        init_row(r_imp,  id_imp,  nm_imp,  0x1111u, 1, 0x1C, 0xAAAA0001u);
        init_row(r_frac, id_frac, nm_frac, 0x2222u, 1, 1,    0xBBBB0002u);
        init_row(r_cft,  id_cft,  nm_cft,  0x3333u, 9, 2,    0xCCCC0003u);

        int32_t v_imp[1] = {15};
        int32_t v_frac[2] = {95, 100};
        int32_t v_cft[1] = {30};
        FakeModRecord imp_recs[1] = {};
        FakeModRecord exp_recs[2] = {};
        auto init_rec = [](FakeModRecord& mr, int32_t* vb, size_t vn, void* row) {
            std::memset(&mr, 0, sizeof(mr));
            int32_t* ve = vb + vn;
            std::memcpy(mr.bytes + 0x00u, &vb, sizeof(vb));
            std::memcpy(mr.bytes + 0x08u, &ve, sizeof(ve));
            std::memcpy(mr.bytes + 0x28u, &row, sizeof(row));
        };
        init_rec(imp_recs[0], v_imp, 1u, &r_imp);
        init_rec(exp_recs[0], v_frac, 2u, &r_frac);
        init_rec(exp_recs[1], v_cft, 1u, &r_cft);

        alignas(8) uint8_t fake_mp[0x100] = {};
        const uint8_t* ib = reinterpret_cast<const uint8_t*>(imp_recs);
        const uint8_t* ie = reinterpret_cast<const uint8_t*>(imp_recs + 1);
        const uint8_t* eb = reinterpret_cast<const uint8_t*>(exp_recs);
        const uint8_t* ee = reinterpret_cast<const uint8_t*>(exp_recs + 2);
        std::memcpy(fake_mp + 0x88u, &ib, sizeof(ib));
        std::memcpy(fake_mp + 0x90u, &ie, sizeof(ie));
        std::memcpy(fake_mp + 0xA0u, &eb, sizeof(eb));
        std::memcpy(fake_mp + 0xA8u, &ee, sizeof(ee));

        nm_item_mod_t mods[4] = {};
        uint32_t cnt = 0, total = 0;
        CHECK(Phase6Services::parse_magic_properties_mods(fake_mp, NM_ITEM_MOD_MASK_ALL, 1u /* fractured_count */, mods, 4u, &cnt, &total) == NM_OK);
        CHECK(cnt == 3u && total == 3u);
        CHECK(mods[0].mod_kind == NM_ITEM_MOD_IMPLICIT && mods[0].generation_type == 0x1C && std::strcmp(mods[0].id, "ExarchMod") == 0);
        CHECK(mods[0].value_count == 1u && mods[0].values[0] == 15);
        CHECK(mods[1].mod_kind == NM_ITEM_MOD_EXPLICIT && mods[1].is_fractured == 1u && mods[1].is_crafted == 0u && mods[1].value_count == 2u && mods[1].values[1] == 100);
        CHECK(mods[2].mod_kind == NM_ITEM_MOD_EXPLICIT && mods[2].is_fractured == 0u && mods[2].is_crafted == 1u && mods[2].domain == 9 && std::strcmp(mods[2].name, "Crafted") == 0);

        // Filtered mask (Explicit only)
        CHECK(Phase6Services::parse_magic_properties_mods(fake_mp, NM_ITEM_MOD_MASK_EXPLICIT, 1u, mods, 4u, &cnt, &total) == NM_OK);
        CHECK(cnt == 2u && total == 2u && mods[0].is_fractured == 1u);

        // SocketsComponent parser
        alignas(8) uint8_t fake_sock[0x88] = {};
        int32_t colors[6] = {1, 2, 3, 4, 1, 2};
        uint8_t links[2] = {4u, 2u};
        const uint8_t* lb = links;
        const uint8_t* le = links + 2;
        void* gems[6] = {reinterpret_cast<void*>(0x1110), nullptr, reinterpret_cast<void*>(0x2220), nullptr, nullptr, nullptr};
        std::memcpy(fake_sock + 0x10u, colors, sizeof(colors));
        std::memcpy(fake_sock + 0x28u, &lb, sizeof(lb));
        std::memcpy(fake_sock + 0x30u, &le, sizeof(le));
        std::memcpy(fake_sock + 0x48u, gems, sizeof(gems));
        fake_sock[0x78u] = 0u;
        nm_item_sockets_t sock_out{};
        CHECK(Phase6Services::parse_sockets_component(fake_sock, &sock_out) == NM_OK);
        CHECK(sock_out.socket_count == 6u && sock_out.link_group_count == 2u);
        CHECK(sock_out.link_groups[0] == 4u && sock_out.link_groups[1] == 2u);
        CHECK(sock_out.colors[0] == 1u && sock_out.colors[3] == 4u);
        CHECK(sock_out.socketed_gems[0] == gems[0] && sock_out.socketed_gems[2] == gems[2]);
    }

    // 3. Batch 2: Buff parser (active flask + debuff + flags & 0x10 removed skip) & callback dispatcher
    {
        alignas(8) uint8_t fake_def[0x80] = {};
        const uint16_t bid_s[] = {'f','l','a','s','k','_','u','t','i','l',0};
        const uint16_t bnm_s[] = {'Q','u','i','c','k','s','i','l','v','e','r',0};
        const uint16_t* idp = bid_s;
        const uint16_t* nmp = bnm_s;
        int32_t cat = 4; // Flask
        std::memcpy(fake_def + 0x00u, &idp, sizeof(idp));
        fake_def[0x10u] = 0u;
        fake_def[0x11u] = 1u;
        std::memcpy(fake_def + 0x12u, &nmp, sizeof(nmp));
        std::memcpy(fake_def + 0x67u, &cat, sizeof(cat));

        alignas(8) uint8_t fake_buff[0x1A8] = {};
        void* defp = fake_def;
        float dur = 5.0f, rem = 2.5f, rate = 1.0f;
        uint32_t src_eid = 42u;
        int16_t chg = 3;
        uint16_t fslot = 2u, inst = 77u;
        std::memcpy(fake_buff + 0x08u, &defp, sizeof(defp));
        std::memcpy(fake_buff + 0x18u, &dur, sizeof(dur));
        std::memcpy(fake_buff + 0x1Cu, &rem, sizeof(rem));
        std::memcpy(fake_buff + 0x20u, &rate, sizeof(rate));
        std::memcpy(fake_buff + 0x28u, &src_eid, sizeof(src_eid));
        std::memcpy(fake_buff + 0x40u, &chg, sizeof(chg));
        std::memcpy(fake_buff + 0x42u, &fslot, sizeof(fslot));
        std::memcpy(fake_buff + 0x9Cu, &inst, sizeof(inst));
        fake_buff[0xD0u] = 0x01u;
        fake_buff[0x118u] = 2u;

        nm_buff_info_t binfo{};
        CHECK(Phase6Services::parse_buff_record(fake_buff, 3.25f, -1, &binfo));
        CHECK(binfo.is_flask == 1u && binfo.is_debuff == 0u && binfo.flask_slot == 2u && binfo.charges == 3);
        CHECK(std::fabs(binfo.time_left - 3.25f) < 1e-5f && binfo.instance_id == 77u);
        CHECK(std::strcmp(binfo.id, "flask_util") == 0 && std::strcmp(binfo.name, "Quicksilver") == 0);

        // Removed flag (0x10) must be skipped
        fake_buff[0xD0u] = 0x10u;
        CHECK(!Phase6Services::parse_buff_record(fake_buff, -1.0f, -1, &binfo));

        // Callback & dispatcher
        struct BuffLog { int added = 0; int removed = 0; uint16_t last_inst = 0; } bl{};
        CHECK(nm_world_set_buff_callback([](int32_t kind, uint32_t, uint16_t inst_id, const nm_buff_info_t*, void* ud) {
            auto* l = static_cast<BuffLog*>(ud);
            l->last_inst = inst_id;
            if (kind == NM_BUFF_EVT_ADDED) ++l->added;
            if (kind == NM_BUFF_EVT_REMOVED) ++l->removed;
        }, &bl) == NM_OK);
        nm_dispatch_buff_event(NM_BUFF_EVT_ADDED, 1u, 77u, &binfo);
        nm_dispatch_buff_event(NM_BUFF_EVT_REMOVED, 1u, 77u, nullptr);
        CHECK(bl.added == 1 && bl.removed == 1 && bl.last_inst == 77u);
        CHECK(nm_world_set_buff_callback(nullptr, nullptr) == NM_OK);
    }

    // 4. Batch 3: Player class byte decoding, DeployedObjects parser & Player lifecycle callback
    {
        uint8_t cls = 0, asc = 0;
        // base class 3 (Witch), ascendancy 2 -> bits 6..7 = 2 (0x80)
        Phase6Services::decode_player_class_byte(static_cast<uint8_t>(3u | (2u << 6)), cls, asc);
        CHECK(cls == 3u && asc == 2u);
        // base class 6 (Shadow), ascendancy 5 -> low2=1 (0x40), bit2=1 (0x20)
        Phase6Services::decode_player_class_byte(static_cast<uint8_t>(6u | 0x40u | 0x20u), cls, asc);
        CHECK(cls == 6u && asc == 5u);

        struct RawDeployed { uint32_t eid; uint16_t ot; uint16_t pad; uint32_t sid; };
        RawDeployed deps[2] = {{1001u, 7u, 0u, 501u}, {1002u, 9u, 0u, 502u}};
        nm_deployed_object_t out_dep[2] = {};
        uint32_t cnt = 0, total = 0;
        CHECK(Phase6Services::parse_deployed_objects_buffer(
                  reinterpret_cast<const uint8_t*>(deps),
                  reinterpret_cast<const uint8_t*>(deps + 2),
                  out_dep, 2u, &cnt, &total) == NM_OK);
        CHECK(cnt == 2u && total == 2u && out_dep[0].entity_id == 1001u && out_dep[0].object_type_id == 7u && out_dep[1].skill_id == 502u);

        struct PlLog { int died = 0; int resp = 0; int lvl = 0; uint32_t last_p0 = 0; } pl{};
        CHECK(nm_world_set_player_lifecycle_callback([](int32_t kind, uint32_t, uint32_t p0, uint32_t, void* ud) {
            auto* l = static_cast<PlLog*>(ud);
            l->last_p0 = p0;
            if (kind == NM_PLAYER_EVT_DIED) ++l->died;
            if (kind == NM_PLAYER_EVT_RESPAWNED) ++l->resp;
            if (kind == NM_PLAYER_EVT_LEVEL_UP) ++l->lvl;
        }, &pl) == NM_OK);
        nm_dispatch_player_lifecycle(NM_PLAYER_EVT_DIED, 1u, 999u, 0u);
        nm_dispatch_player_lifecycle(NM_PLAYER_EVT_RESPAWNED, 1u, 0u, 0u);
        nm_dispatch_player_lifecycle(NM_PLAYER_EVT_LEVEL_UP, 1u, 92u, 0u);
        CHECK(pl.died == 1 && pl.resp == 1 && pl.lvl == 1 && pl.last_p0 == 92u);
        CHECK(nm_world_set_player_lifecycle_callback(nullptr, nullptr) == NM_OK);
    }

    // 5. Batch 4: Terrain nibble unpacker & Batch 3/4/5 offset lookups
    {
        const uint8_t grid_bytes[4] = {0x51u, 0x30u, 0x24u, 0x00u}; // stride 2: row0=[1,5,0,3], row1=[4,2,0,0]
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 0, 0) == 1u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 1, 0) == 5u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 3, 0) == 3u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 0, 1) == 4u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 1, 1) == 2u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, -1, 0) == 0u);
        CHECK(Phase6Services::unpack_terrain_walkability_nibble(grid_bytes, 4u, 2, 99, 0) == 0u);

        uint32_t off = 0;
        CHECK(nm_lookup_offset("world.client_world.terrain_grid", &off) == NM_OK && off == 0xBF0u);
        CHECK(nm_lookup_offset("ui.ingame_ui.death_screen", &off) == NM_OK && off == 0xB78u);
        CHECK(nm_lookup_offset("components.magic_props.embedded", &off) == NM_OK && off == 0xC8u);
        CHECK(nm_lookup_offset("world.instance_client.char_passive_state", &off) == NM_OK && off == 0xC2E0u);
        CHECK(nm_lookup_offset("network.socket_stream.rx_ring_begin", &off) == NM_OK && off == 0x298u);
    }

    // 6. Batch 5: Circular ring-buffer packet extractor & read-only packet observer registry
    {
        const uint8_t ring[8] = {0xBBu, 0xCCu, 0x00u, 0x00u, 0x00u, 0x02u, 0xC9u, 0xAAu};
        uint16_t op = 0;
        std::vector<uint8_t> payload;
        // Start at index 5, wire_len 5 -> wraps around: [0x02, 0xC9, 0xAA, 0xBB, 0xCC]
        CHECK(Phase6Services::extract_ring_buffer_packet(ring, sizeof(ring), 5u, 5u, 0x02C9u, &op, payload));
        CHECK(op == 0x02C9u && payload.size() == 3u && payload[0] == 0xAAu && payload[1] == 0xBBu && payload[2] == 0xCCu);

        // Flat 16-byte ObjectType ComponentMap strcmp scan (#53 review item #2: must match distinct pointers, not pointer identity!)
        {
            struct FlatCompEntry {
                const char* name;
                int32_t     comp_idx;
                uint32_t    pad;
            };
            static_assert(sizeof(FlatCompEntry) == 16u, "FlatCompEntry must be 16 bytes");
            char s_shield[] = "Shield";
            char s_funcs[]  = "Functions";
            char q_shield[] = "Shield";     // distinct address from s_shield!
            char q_funcs[]  = "Functions";  // distinct address from s_funcs!
            CHECK(static_cast<const void*>(s_shield) != static_cast<const void*>(q_shield));
            const FlatCompEntry entries[3] = {
                {nullptr,   0, 0u},
                {s_shield,  5, 0u},
                {s_funcs,  11, 0u},
            };
            CHECK(Phase6Services::find_component_index_in_flat_table(entries, entries + 3, q_shield) == 5);
            CHECK(Phase6Services::find_component_index_in_flat_table(entries, entries + 3, q_funcs) == 11);
            CHECK(Phase6Services::find_component_index_in_flat_table(entries, entries + 3, "Missing") == -1);
            CHECK(Phase6Services::find_component_index_in_flat_table(entries, entries + 3, "Shiel") == -1);
            CHECK(Phase6Services::find_component_index_in_flat_table(entries, reinterpret_cast<const uint8_t*>(entries) + 7u, q_shield) == -1);
            CHECK(Phase6Services::find_component_index_in_flat_table(nullptr, entries + 3, q_shield) == -1);
        }

        struct ObsLog { int s2c = 0; int c2s = 0; int rs = 0; uint16_t last_op = 0; } ol{};
        uint64_t tok1 = 0, tok2 = 0;
        CHECK(nm_net_register_packet_observer(0u, [](int32_t, uint16_t, uint32_t, const uint8_t*, uint32_t, void*) {}, nullptr, &tok1) == NM_ERR_INVALID_ARG);
        CHECK(nm_net_register_packet_observer(NM_PKT_OBS_S2C_RAW | NM_PKT_OBS_RULESET_S2C,
            [](int32_t dir, uint16_t opcode, uint32_t rs_id, const uint8_t*, uint32_t, void* ud) {
                auto* l = static_cast<ObsLog*>(ud);
                l->last_op = opcode;
                if (dir == NM_PKT_DIR_S2C && rs_id != 0u) ++l->rs;
                else if (dir == NM_PKT_DIR_S2C) ++l->s2c;
            }, &ol, &tok1) == NM_OK && tok1 > 0u);
        CHECK(nm_net_register_packet_observer(NM_PKT_OBS_C2S_RAW,
            [](int32_t dir, uint16_t opcode, uint32_t, const uint8_t*, uint32_t, void* ud) {
                auto* l = static_cast<ObsLog*>(ud);
                l->last_op = opcode;
                if (dir == NM_PKT_DIR_C2S) ++l->c2s;
            }, &ol, &tok2) == NM_OK && tok2 != tok1);

        const uint8_t pbytes[2] = {0x11u, 0x22u};
        nm_dispatch_packet_observed(NM_PKT_DIR_S2C, 0x0017u, 0u, pbytes, 2u);
        nm_dispatch_packet_observed(NM_PKT_DIR_S2C, 0x02C9u, 0xA0u, pbytes, 2u);
        nm_dispatch_packet_observed(NM_PKT_DIR_C2S, 0x0015u, 0u, pbytes, 2u);
        CHECK(ol.s2c == 1 && ol.rs == 1 && ol.c2s == 1);

        CHECK(nm_net_unregister_packet_observer(tok1) == NM_OK);
        CHECK(nm_net_unregister_packet_observer(tok1) == NM_ERR_NOT_FOUND);
        CHECK(nm_net_unregister_packet_observer(0u) == NM_ERR_INVALID_ARG);
        nm_dispatch_packet_observed(NM_PKT_DIR_S2C, 0x0017u, 0u, pbytes, 2u);
        CHECK(ol.s2c == 1);
        CHECK(nm_net_unregister_packet_observer(tok2) == NM_OK);
    }

    // 7. Verify all Stage 2 hooked prologues decode cleanly >= 14B via HookEngine::compute_stolen_length
    {
        auto hex_to_bytes = [](const char* hex) -> std::vector<uint8_t> {
            std::vector<uint8_t> out;
            const size_t n = std::strlen(hex) / 2u;
            out.reserve(n);
            for (size_t i = 0; i < n; ++i) {
                auto nib = [](char c) -> uint8_t {
                    if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
                    if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
                    return static_cast<uint8_t>(c - 'A' + 10);
                };
                out.push_back(static_cast<uint8_t>((nib(hex[i * 2]) << 4) | nib(hex[i * 2 + 1])));
            }
            return out;
        };
        const char* p6_s2_hooks[] = {
            "components.buffs_add_buff",
            "components.buffs_remove_buff",
            "components.life_die",
            "components.life_revive",
            "components.player_on_level_up",
        };
        for (const char* name : p6_s2_hooks) {
            nm_symbol_info_t sym{};
            CHECK(nm_lookup_symbol(name, &sym) == NM_OK);
            CHECK(sym.kind == NM_SYM_CODE && sym.expected_bytes_hex != nullptr);
            std::vector<uint8_t> bytes = hex_to_bytes(sym.expected_bytes_hex);
            bytes.resize(32u, 0x90u);
            CHECK(HookEngine::compute_stolen_length(bytes.data(), HookEngine::kAbsJumpSize) >= HookEngine::kAbsJumpSize);
        }
    }

    // 8. Null/invalid-arg & platform-guard checks across all Stage 2 ABI slots (201..222)
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        uint8_t dummy[16] = {};
        uint32_t cnt = 0, total = 0, len = 0;
        float h = 0.0f;
        nm_item_details_t det{};
        nm_item_sockets_t sock{};
        nm_player_identity_t pid{};
        nm_actor_state_t act{};
        nm_terrain_info_t terr{};
        nm_passive_tree_state_t ptree{};
        nm_ground_effect_t geff{};
        nm_screens_panels_p2_t p2p{};

        CHECK(nm_item_get_details(nullptr, &det) == NM_ERR_INVALID_ARG);
        CHECK(nm_item_get_details(dummy, &det) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_item_list_mods(nullptr, 0u, nullptr, 0u, &cnt, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_item_list_mods(dummy, 0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_item_get_sockets(nullptr, &sock) == NM_ERR_INVALID_ARG);
        CHECK(nm_item_get_sockets(dummy, &sock) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_entity_buffs(0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_entity_buffs(0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_player_identity(0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_player_identity(0u, &pid) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_actor_state(0u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_actor_state(0u, &act) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_actor_skills(0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_actor_skills(0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_deployed_objects(0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_deployed_objects(0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_terrain_info(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_terrain_info(&terr) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_read_terrain_walkability(2u, dummy, sizeof(dummy), &len) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_read_terrain_walkability(0u, dummy, sizeof(dummy), &len) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_terrain_height(std::nanf(""), 0.0f, 0, &h) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_terrain_height(10.0f, 20.0f, 0, &h) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_minimap_icons(nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_minimap_icons(nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_passive_get_tree_state(0, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_passive_get_tree_state(0, &ptree) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_passive_list_allocated(0, 1, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_passive_list_allocated(0, 1, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_passive_set_search_text(0, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_passive_set_search_text(0, "life") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_list_monster_mods(1u, 0u, nullptr, 0u, nullptr, &total) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_list_monster_mods(1u, 0u, nullptr, 0u, &cnt, &total) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_world_get_ground_effect(1u, nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_world_get_ground_effect(1u, &geff) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
        CHECK(nm_screens_get_p2_panels(nullptr) == NM_ERR_INVALID_ARG);
        CHECK(nm_screens_get_p2_panels(&p2p) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    }

    CHECK(nm_shutdown() == NM_OK);
    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
// Child mode of test_user_shadow_stack_lookup: 10 + 2 if a shadow stack is active (RDSSP, a no-op reading 0 without
// CET) + 1 if HookEngine::user_shadow_stack_enabled() reports it.
int shadow_stack_probe() {
    uint64_t ssp = 0;
    __asm__ volatile("rdsspq %0" : "+r"(ssp));
    return 10 + (ssp != 0 ? 2 : 0) + (nativemods::HookEngine::user_shadow_stack_enabled() ? 1 : 0);
}

// The real policy lookup, not the test override: off in this process, on in a copy of this exe started with user
// shadow stacks forced on (skipped where the CPU or Windows has none).
int test_user_shadow_stack_lookup() {
    uint64_t ssp = 0;
    __asm__ volatile("rdsspq %0" : "+r"(ssp));
    CHECK(nativemods::HookEngine::user_shadow_stack_enabled() == (ssp != 0));

    wchar_t exe[MAX_PATH];
    CHECK(GetModuleFileNameW(nullptr, exe, MAX_PATH) > 0);
    std::wstring cmd = L"\"" + std::wstring(exe) + L"\" --shadow-stack-probe";
    SIZE_T attr_size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &attr_size);
    std::vector<uint8_t> attr_buf(attr_size);
    auto* attrs = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attr_buf.data());
    CHECK(InitializeProcThreadAttributeList(attrs, 1, 0, &attr_size));
    // PROCESS_CREATION_MITIGATION_POLICY2_CET_USER_SHADOW_STACKS_ALWAYS_ON (second DWORD64)
    DWORD64 policy[2] = {0, DWORD64{1} << 28};
    CHECK(UpdateProcThreadAttribute(attrs, 0, 0x20007 /* PROC_THREAD_ATTRIBUTE_MITIGATION_POLICY */, policy,
                                    sizeof(policy), nullptr, nullptr));
    STARTUPINFOEXW si{};
    si.StartupInfo.cb = sizeof(si);
    si.lpAttributeList = attrs;
    PROCESS_INFORMATION pi{};
    const BOOL created = CreateProcessW(exe, cmd.data(), nullptr, nullptr, FALSE, EXTENDED_STARTUPINFO_PRESENT, nullptr,
                                        nullptr, &si.StartupInfo, &pi);
    DeleteProcThreadAttributeList(attrs);
    if (!created) {
        std::printf("  SKIP shadow stack child: CreateProcess failed (%lu)\n", GetLastError());
        ++g_tests_passed;
        return 0;
    }
    WaitForSingleObject(pi.hProcess, 30000);
    DWORD code = 0;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (code == 10) {
        std::printf("  SKIP shadow stack child: no user shadow stack support\n");
    } else {
        CHECK(code == 13); // shadow stack active and reported
    }
    ++g_tests_passed;
    return 0;
}
#endif

// Fake OodleLZ_Decompress: checks every one of the 14 arguments the shim passes, then
// writes raw[i] = comp[0] ^ i. comp[1] selects the failure mode.
struct FakeOodleSeen {
    int     calls = 0;
    bool    args_ok = false;
    int64_t mem_len = 0;
};
FakeOodleSeen g_fake_oodle{};

int64_t NM_CALL fake_oodle_decompress(
    const void* comp, int64_t comp_len, void* raw, int64_t raw_len,
    int32_t fuzz_safe, int32_t check_crc, int32_t verbosity,
    void* dec_buf_base, int64_t dec_buf_size, void* fp_callback, void* callback_user_data,
    void* decoder_memory, int64_t decoder_memory_size, int32_t thread_phase) {
    ++g_fake_oodle.calls;
    g_fake_oodle.mem_len = decoder_memory_size;
    g_fake_oodle.args_ok = comp != nullptr && comp_len > 0 && raw != nullptr && raw_len > 0 &&
                           fuzz_safe == 1 && check_crc == 0 && verbosity == 0 &&
                           dec_buf_base == nullptr && dec_buf_size == 0 &&
                           fp_callback == nullptr && callback_user_data == nullptr &&
                           decoder_memory != nullptr && decoder_memory_size > 0 && thread_phase == 3;
    const auto* c = static_cast<const uint8_t*>(comp);
    auto* r = static_cast<uint8_t*>(raw);
    const uint8_t mode = comp_len > 1 ? c[1] : 0;
    if (mode == 2) throw std::runtime_error("fake oodle corrupt stream");
    for (int64_t i = 0; i < raw_len; ++i) r[i] = static_cast<uint8_t>(c[0] ^ static_cast<uint8_t>(i));
    if (mode == 4) std::memset(r + raw_len, 0xCC, 64); // Kraken-style tail overrun
    if (mode == 1) return raw_len - 1; // short output
    if (mode == 3) return -1;          // OODLELZ_FAILED
    return raw_len;
}

float (*volatile g_action_timing_target)(nativemods::actions::Word) = nullptr;

#if defined(_MSC_VER)
__declspec(noinline)
#else
__attribute__((noinline))
#endif
float invoke_action_timing_site(nativemods::actions::Word act) {
    float (*fn)(nativemods::actions::Word) = g_action_timing_target;
    volatile float out = fn(act);
    return out;
}

// An unoptimized lambda conversion adds a thunk whose return address is not the timing site.
static nativemods::actions::Word captured_caller = 0;
NM_NOINLINE float probe_caller(nativemods::actions::Word) {
    using nativemods::actions::Word;
#if defined(_MSC_VER)
    captured_caller = reinterpret_cast<Word>(_ReturnAddress());
#else
    captured_caller = reinterpret_cast<Word>(__builtin_return_address(0));
#endif
    return 1.0f;
}

// Drives the real lifecycle detours with fake game functions that only move the slot pointers.
int test_action_events() {
    using namespace nativemods::actions;
    struct Object { alignas(8) uint8_t bytes[0x300]{}; };
    static Object actor, entity, target;
    static bool refuse;
    actor = {}, entity = {}, target = {};
    refuse = false;
    auto put = [](Object& o, size_t at, auto value) { std::memcpy(o.bytes + at, &value, sizeof(value)); };
    auto ptr = [](Object& o) { return reinterpret_cast<Word>(&o); };
    static auto slot = [](size_t at) -> Word& { return *reinterpret_cast<Word*>(actor.bytes + at); };
    put(actor, 0x8, ptr(entity));
    put(entity, 0x88, uint32_t{77});
    put(target, 0x88, uint32_t{88});
    auto action = [&](Object& o, uint16_t id, uint16_t sequence) {
        o = {};
        put(o, 0xe8, ptr(actor));
        put(o, 0xf0, ptr(o) + 0x200); // The skill record; it only holds the id.
        put(o, 0x240, id);
        put(o, 0x118, uint16_t{1045});
        put(o, 0x11a, sequence);
        put(o, 0x128, ptr(target));
        put(o, 0x130, int32_t{5});
        return ptr(o);
    };

    auto fake_admit = +[](Word, Word* candidate, const int32_t*) -> uint64_t {
        if (refuse) return 0;
        slot(0x1c0) = std::exchange(*candidate, 0);
        return 1;
    };
    auto fake_assign = +[](Word, Word* to) { *to = std::exchange(slot(0x1c0), 0); };
    auto fake_start = +[](Word) { actor.bytes[0x218] |= 2; };
    auto fake_end = +[](Word, uint8_t) {
        if (actor.bytes[0x238]) return;
        slot(0x1b0) = 0;
        actor.bytes[0x218] &= ~2;
    };
    auto fake_end_movement = +[](Word, uint8_t) { slot(0x1b8) = 0; };
    auto fake_notify = +[](Word act) { reinterpret_cast<uint8_t*>(act)[0x126] = 1; };

    std::map<std::string, void*> sites;
    reset();
    nm_action_event_t events[1100];
    uint32_t count = 0;
    uint64_t dropped = 0;
    auto poll = [&](uint32_t capacity = 1100) {
        return poll_events(ptr(actor), events, capacity, &count, &dropped);
    };
    CHECK(poll() == NM_ERR_SYMBOL_UNVERIFIED && count == 0);
    bind_sites(nullptr, 0, [&](const char* name, void* detour, void** original) {
        const std::string site = name;
        sites[site] = detour;
        if (site == "skills.action_admit") *original = reinterpret_cast<void*>(fake_admit);
        else if (site == "skills.action_assign_slot") *original = reinterpret_cast<void*>(fake_assign);
        else if (site == "skills.action_start_current") *original = reinterpret_cast<void*>(fake_start);
        else if (site == "skills.action_end_current") *original = reinterpret_cast<void*>(fake_end);
        else if (site == "skills.action_end_movement") *original = reinterpret_cast<void*>(fake_end_movement);
        else if (site == "skills.action_notify_end") *original = reinterpret_cast<void*>(fake_notify);
        else return false;
        return true;
    });
    auto hook = [&]<class F>(const char* name, F) {
        return reinterpret_cast<F>(sites.at(std::string("skills.action_") + name));
    };
    auto admit = hook("admit", fake_admit);
    auto assign = hook("assign_slot", fake_assign);
    auto start = hook("start_current", fake_start);
    auto end = hook("end_current", fake_end);
    auto end_movement = hook("end_movement", fake_end_movement);
    auto notify = hook("notify_end", fake_notify);
    const Word self = ptr(actor);
    auto queue = [&](Word act) { return admit(self, &act, nullptr); };
    auto run = [&](Word act) {
        queue(act);
        assign(self, &slot(0x1b0));
        start(self);
    };
    auto is = [&](size_t i, int kind, int where, int outcome, uint16_t id) {
        return i < count && events[i].kind == kind && events[i].slot == where && events[i].outcome == outcome &&
               events[i].skill_id == id;
    };
    static Object a, b;

    // Nothing is recorded before the first poll.
    run(action(a, 10, 1));
    end(self, 1);
    CHECK(poll() == NM_OK && count == 0);

    // A finished action, then the same object reused at once with the next sequence.
    run(action(a, 10, 2));
    end(self, 1);
    run(action(a, 10, 0x8003));
    end(self, 0);
    CHECK(poll() == NM_OK && count == 4 && dropped == 0);
    CHECK(is(0, NM_ACTION_EVENT_STARTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_NONE, 10));
    CHECK(is(1, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_FINISHED, 10));
    CHECK(is(3, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_STOPPED, 10));
    CHECK(events[0].order == 1 && events[3].order == 4 && events[0].instance == events[1].instance &&
          events[2].instance == events[3].instance && events[1].instance != events[2].instance);
    CHECK(events[0].entity_id == 77 && events[0].sequence == 2 && events[2].sequence == 0x8003 &&
          events[0].action_type_id == 1045 && events[0].target_entity_id == 88 && events[0].target_grid_x == 5);

    // Walk to a target, hand over to the skill, get replaced by a queued skill. Nested ends wait.
    queue(action(a, 20, 4));
    assign(self, &slot(0x1b8));
    slot(0x1b0) = std::exchange(slot(0x1b8), 0);
    start(self);
    queue(action(b, 21, 5));
    actor.bytes[0x238] = 1;
    end(self, 0);
    actor.bytes[0x238] = 0;
    end(self, 0);
    CHECK(poll() == NM_OK && count == 4);
    CHECK(is(0, NM_ACTION_EVENT_STARTED, NM_ACTION_SLOT_MOVEMENT, NM_ACTION_OUTCOME_NONE, 20));
    CHECK(is(1, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MOVEMENT, NM_ACTION_OUTCOME_HANDED_OVER, 20));
    CHECK(is(2, NM_ACTION_EVENT_STARTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_NONE, 20));
    CHECK(is(3, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_REPLACED, 20));
    CHECK(events[0].instance == events[3].instance && events[3].next_skill_id == 21);

    // The three ways an action never runs: dropped from the queue, failed its start checks, refused.
    notify(slot(0x1c0));
    slot(0x1c0) = 0;
    queue(action(a, 30, 6));
    assign(self, &slot(0x1b0));
    end(self, 0);
    refuse = true;
    CHECK(admit(self, nullptr, nullptr) == 0);
    queue(action(a, 31, 7));
    refuse = false;
    // Plain walking has no reason; its teardown may call itself again before the slot is empty.
    queue(action(b, 32, 8));
    assign(self, &slot(0x1b8));
    end_movement(self, 0);
    run(action(a, 33, 9)); // The main slot changes before movement teardown re-enters.
    end(self, 1);
    slot(0x1b8) = ptr(b);
    end_movement(self, 0);
    CHECK(poll() == NM_OK && count == 7);
    CHECK(is(0, NM_ACTION_EVENT_REJECTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_DISCARDED, 21));
    CHECK(is(1, NM_ACTION_EVENT_REJECTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_NOT_EXECUTED, 30));
    CHECK(is(2, NM_ACTION_EVENT_REJECTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_NOT_ADMITTED, 31));
    CHECK(is(4, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MOVEMENT, NM_ACTION_OUTCOME_ENDED, 32));
    CHECK(is(5, NM_ACTION_EVENT_STARTED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_NONE, 33));
    CHECK(is(6, NM_ACTION_EVENT_ENDED, NM_ACTION_SLOT_MAIN, NM_ACTION_OUTCOME_FINISHED, 33));

    // Other actors are ignored, overflow drops the oldest, and capacity 0 stops recording.
    CHECK(poll_events(self + 8, events, 1, &count, &dropped) == NM_OK && count == 0);
    run(action(a, 40, 9));
    end(self, 1);
    CHECK(poll() == NM_OK && count == 0);
    for (int i = 0; i < 600; ++i) {
        run(action(a, 41, 10));
        end(self, 1);
    }
    CHECK(poll() == NM_OK && count == 1024 && dropped == 176);
    CHECK(events[1023].order - events[0].order == 1023 &&
          is(1023, NM_ACTION_EVENT_ENDED, 0, NM_ACTION_OUTCOME_FINISHED, 41));
    run(action(a, 42, 11));
    CHECK(poll(0) == NM_OK && count == 0);
    end(self, 1);
    CHECK(poll() == NM_OK && count == 0 && dropped == 0);
    CHECK(poll_events(self, nullptr, 1, &count, &dropped) == NM_ERR_INVALID_ARG);
    reset();
    return 0;
}

int test_action_detours() {
    using namespace nativemods::actions;
    reset();
    static uint16_t looked_up;
    static unsigned emissions, preloads;
    static uint32_t variant, stock_anim;
    static uint8_t select_sets_flag;
    static bool burning_calls_art;
    static bool nest_art_once;
    static uint32_t nested_outer_variant;
    static Row* (*resolve_art)(Row*, Word, Word, Word, Word, uint32_t, Word, uint8_t, Word);
    static Row* (*outer_art_hook)(Word, Row*, uint32_t, uint8_t, Word);
    looked_up = 0;
    emissions = 0;
    preloads = 0;
    variant = 0;
    stock_anim = 2;
    select_sets_flag = 0;
    burning_calls_art = false;
    nest_art_once = false;
    nested_outer_variant = 99;
    auto fake_find = +[](const FactoryMap* map, const Factory** out, const Key* key) {
        looked_up = key->hash;
        *out = map->begin;
        return out;
    };
    auto fake_lookup = +[](uint16_t, void* ctx, void*, uint8_t) { return ctx; };
    auto fake_preload = +[](uint16_t, void*, void*, void*) { ++preloads; };
    auto fake_select = +[](Word a) {
        if (select_sets_flag) *reinterpret_cast<uint8_t*>(a + 0x330) = select_sets_flag;
    };
    auto fake_arrow = +[](Word, Row* row, Word, Word) { return row; };
    auto fake_burning = +[](Word a, Row* row) {
        if (burning_calls_art) return outer_art_hook(a, row, 0, 1, 0);
        return row;
    };
    static void* emitted_action;
    auto fake_emit = +[](void* action, uint64_t b, float c, uint64_t d, uint64_t e, uint64_t f, uint32_t g, uint8_t h) {
        ++emissions;
        if (b == 0x200000002ull && c == 3.25f && d == 4 && e == 5 && f == 0x600000006ull && g == 7 && h == 8)
            emitted_action = action;
    };
    auto fake_animation = +[](Word, uint32_t, Word, Word) -> uint32_t { return stock_anim; };
    auto fake_art = +[](Word a, Row* row, uint32_t index, uint8_t, Word) {
        if (nest_art_once) {
            nest_art_once = false;
            Row inner_row = *row;
            outer_art_hook(0, &inner_row, 0, 0, 0);
            resolve_art(row, 0, 0, 0, 0, 0, 0, 0, 0);
            nested_outer_variant = variant;
            return row;
        }
        (void)a;
        return resolve_art(row, 0, 0, 0, 0, index, 0, 0, 0);
    };
    auto fake_inner = +[](Row* row, Word, Word, Word, Word, uint32_t index, Word, uint8_t, Word) {
        variant = index;
        if (!row->value) row->value = index < 3 ? 1 : 0;
        else if (index >= 3) row->value = 0;
        return row;
    };
    auto fake_timing = +[](Word) { return 1.0f; };
    Factory stock{1045, 1, {}, &emissions, &preloads};
    FactoryMap map{&stock, &stock + 1};
    std::map<std::string, void*> sites;
    bind_sites(&map, 1, [&](const char* name, void* detour, void** original) {
        const std::string site = name;
        sites[site] = detour;
        if (site == "skills.action_factory_find") *original = reinterpret_cast<void*>(fake_find);
        else if (site == "skills.action_factory_lookup") *original = reinterpret_cast<void*>(fake_lookup);
        else if (site == "skills.action_factory_preload") *original = reinterpret_cast<void*>(fake_preload);
        else if (site == "skills.action_select_projectile") *original = reinterpret_cast<void*>(fake_select);
        else if (site == "skills.action_proj_arrow_select") *original = reinterpret_cast<void*>(fake_arrow);
        else if (site == "skills.action_burning_arrow_select") *original = reinterpret_cast<void*>(fake_burning);
        else if (site == "skills.action_proj_emit_primary") *original = reinterpret_cast<void*>(fake_emit);
        else if (site == "skills.action_select_animation") *original = reinterpret_cast<void*>(fake_animation);
        else if (site == "skills.action_resolve_art_variation") *original = reinterpret_cast<void*>(fake_art);
        else if (site == "skills.action_resolve_proj_art") *original = reinterpret_cast<void*>(fake_inner);
        else *original = reinterpret_cast<void*>(fake_timing);
        return true;
    });
    auto hook = [&]<class F>(const char* name, F) { return reinterpret_cast<F>(sites.at(std::string("skills.action_") + name)); };
    resolve_art = hook("resolve_proj_art", fake_inner);
    outer_art_hook = hook("resolve_art_variation", fake_art);
    uint64_t token{};
    CHECK(nm_action_register_alias("Pr3Arrow", "BurningArrow", 2, &token) == NM_OK);
    uint32_t phases = 0;
    CHECK(nm_action_subscribe_adapter("Pr3Arrow", [](uint16_t, uint32_t phase, void* ctx) {
        *static_cast<uint32_t*>(ctx) |= 1u << phase;
    }, &phases, &token) == NM_OK);
    const Factory* result{};
    Key key{42851, 0, 0};
    hook("factory_find", fake_find)(&map, &result, &key);
    CHECK(looked_up == 42851);
    key.ranged = 1;
    hook("factory_find", fake_find)(&map, &result, &key);
    CHECK(looked_up == 1045 && key.hash == 42851 && result == &stock);
    CHECK(hook("factory_lookup", fake_lookup)(42851, &map, nullptr, 0) == &map);
    hook("factory_preload", fake_preload)(42851, nullptr, nullptr, nullptr);
    CHECK(preloads == 1);

    // Real in-memory layout, including the unaligned GrantedEffects.ActiveSkill reference.
    struct Action { Word prefix[0x6b]; Row selected; } action{};
    Word a = reinterpret_cast<Word>(&action);
    Word skill[12]{}, granted[16]{}, ge = reinterpret_cast<Word>(granted);
    action.prefix[0x1e] = reinterpret_cast<Word>(skill);
    skill[8] = Word{42851} << 16;
    skill[9] = reinterpret_cast<Word>(&ge);
    const char16_t* name = u"test_arrow";
    Word active = reinterpret_cast<Word>(&name);
    std::memcpy(reinterpret_cast<uint8_t*>(granted) + 0x63, &active, sizeof(active));
    uint8_t rows[234 * 2]{};
    Word first = reinterpret_cast<Word>(rows);
    Word table[]{first, first + sizeof(rows)}, owner[6]{};
    owner[5] = reinterpret_cast<Word>(table);
    Row row{first, reinterpret_cast<Word>(owner)};
    nm_projectile_policy_t p{NM_PROJ_POLICY_OVERRIDE_ROW, 1, 2, 0};
    CHECK(nm_action_set_projectile_policy("Pr3Arrow", &p, &token) == NM_OK);
    action.selected = row;
    // Empty replacement CollisionBehaviourFlags must restore incoming action+0x330 flags (stock RVA 0x1bb919d).
    *reinterpret_cast<uint8_t*>(a + 0x330) = 5;
    select_sets_flag = 2;
    hook("select_projectile", fake_select)(a);
    CHECK(action.selected.value == first + 234 && action.selected.owner == row.owner);
    CHECK(*reinterpret_cast<uint8_t*>(a + 0x330) == 5);
    // Non-empty replacement CollisionBehaviourFlags ORs each 4-byte entry's low byte into action+0x330.
    uint32_t repl_flags[2]{0x04u, 0x08u};
    Word flag_count = 2, flag_ptr = reinterpret_cast<Word>(repl_flags);
    std::memcpy(rows + 234 + 0xd2, &flag_count, sizeof(flag_count));
    std::memcpy(rows + 234 + 0xda, &flag_ptr, sizeof(flag_ptr));
    action.selected = row;
    *reinterpret_cast<uint8_t*>(a + 0x330) = 5;
    hook("select_projectile", fake_select)(a);
    CHECK(action.selected.value == first + 234 && *reinterpret_cast<uint8_t*>(a + 0x330) == 0x0cu);
    // Excessive flag count (> 65535) must reject the row replacement without mutating action+0x330.
    flag_count = 70000;
    std::memcpy(rows + 234 + 0xd2, &flag_count, sizeof(flag_count));
    action.selected = row;
    *reinterpret_cast<uint8_t*>(a + 0x330) = 5;
    select_sets_flag = 0;
    hook("select_projectile", fake_select)(a);
    CHECK(action.selected.value == first && *reinterpret_cast<uint8_t*>(a + 0x330) == 5);
    flag_count = 0;
    std::memcpy(rows + 234 + 0xd2, &flag_count, sizeof(flag_count));

    CHECK(hook("proj_arrow_select", fake_arrow)(a, &row, 0, 0)->value == first + 234);
    row.value = first;
    CHECK(hook("burning_arrow_select", fake_burning)(a, &row)->value == first + 234);
    // Out-of-range OverrideProjectileRow must not commit artVariationIndex when burning_arrow_select resolves art.
    table[1] = first + 234;
    row.value = first;
    burning_calls_art = true;
    variant = 99;
    CHECK(hook("burning_arrow_select", fake_burning)(a, &row)->value == first && variant == 0);
    burning_calls_art = false;
    // Standalone art lookup respects out-of-range row policy, null owner, and invalid table bounds.
    variant = 99;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 0);
    action.selected.owner = 0;
    variant = 99;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 0);
    action.selected.owner = reinterpret_cast<Word>(owner);
    table[1] = first + 100; // Invalid Projectiles stride -> must fail closed to stock variant 0.
    variant = 99;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 0);
    row.owner = 0;
    CHECK(hook("burning_arrow_select", fake_burning)(a, &row)->value == first);
    table[1] = first + sizeof(rows);
    row.value = first;
    row.owner = reinterpret_cast<Word>(owner);
    // Even when the table has enough rows, null action+0x360 owner must fail closed to stock variant 0.
    action.selected.owner = 0;
    variant = 99;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 0);
    action.selected.owner = reinterpret_cast<Word>(owner);
    // Reentrant nested detour_art must restore outer current_variant via RAII VariantGuard.
    nest_art_once = true;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && nested_outer_variant == 2);
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 2);
    p.mode = NM_PROJ_POLICY_OVERRIDE_ART_VARIATION;
    p.art_variation_index = 2;
    action.selected.owner = 0; // OverrideArtVariation remains independent of action+0x360 bounds.
    CHECK(nm_action_set_projectile_policy("test_arrow", &p, &token) == NM_OK);
    variant = 99;
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 0, 1, 0)->value && variant == 2);
    CHECK(nm_action_clear_override(token) == NM_OK);
    action.selected.owner = reinterpret_cast<Word>(owner);
    p.art_variation_index = 9;
    CHECK(nm_action_set_projectile_policy("test_arrow", &p, &token) == NM_OK);
    CHECK(hook("resolve_art_variation", fake_art)(a, &row, 1, 1, 0)->value && variant == 1);
    p.mode = NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED;
    CHECK(nm_action_set_projectile_policy("test_arrow", &p, &token) == NM_OK);
    hook("proj_emit_primary", fake_emit)(&action, 0x200000002ull, 3.25f, 4, 5, 0x600000006ull, 7, 8);
    CHECK(emissions == 0);
    CHECK(nm_action_clear_override(token) == NM_OK);
    hook("proj_emit_primary", fake_emit)(&action, 0x200000002ull, 3.25f, 4, 5, 0x600000006ull, 7, 8);
    CHECK(emissions == 1 && emitted_action == &action);
    nm_animation_override_t cfg{10, 2, -1, 0, {}};
    CHECK(nm_action_set_animation_override("Pr3Arrow", &cfg, &token) == NM_OK);
    CHECK(hook("select_animation", fake_animation)(a, 3, 0, 0) == 10);
    CHECK(hook("animation_duration", fake_timing)(a) == 1 && hook("animation_rate", fake_timing)(a) == 1);
    // Test NM_ANIMATION_SUPPRESS_STOCK and weapon_class_fallback branches.
    uint64_t anim_tok = 0;
    nm_animation_override_t sup{-1, 1, -1, NM_ANIMATION_SUPPRESS_STOCK, {}};
    CHECK(nm_action_set_animation_override("Pr3Arrow", &sup, &anim_tok) == NM_OK);
    CHECK(hook("select_animation", fake_animation)(a, 7, 0, 0) == 7);
    CHECK(nm_action_clear_override(anim_tok) == NM_OK);
    nm_animation_override_t fb{-1, 1, 17, 0, {}};
    CHECK(nm_action_set_animation_override("Pr3Arrow", &fb, &anim_tok) == NM_OK);
    stock_anim = 2;
    CHECK(hook("select_animation", fake_animation)(a, 7, 0, 0) == 2);
    stock_anim = 179;
    CHECK(hook("select_animation", fake_animation)(a, 7, 0, 0) == 17);
    stock_anim = 2;
    CHECK(nm_action_clear_override(anim_tok) == NM_OK);
    // Adapter identity: reject stock hash collision ("Custom59906" collides with BurningArrow = 1045).
    CHECK(nm_action_subscribe_adapter("Custom59906", [](uint16_t, uint32_t, void*) {}, nullptr, &anim_tok)
          == NM_ERR_ALREADY_EXISTS);
    // Stale adapter must not fire after an alias hash is reused by a different alias name.
    uint64_t a535 = 0, a540 = 0, sub535 = 0;
    int fired535 = 0;
    CHECK(nm_action_register_alias("Alias535", "BurningArrow", 0, &a535) == NM_OK);
    CHECK(nm_action_subscribe_adapter("Alias535", [](uint16_t, uint32_t, void* c) { ++*static_cast<int*>(c); },
                                      &fired535, &sub535) == NM_OK);
    CHECK(nm_action_unregister(a535) == NM_OK);
    CHECK(nm_action_register_alias("Alias540", "BurningArrow", 0, &a540) == NM_OK);
    CHECK(hook("factory_lookup", fake_lookup)(62136, &map, nullptr, 0) == &map && fired535 == 0);
    CHECK(nm_action_unregister(sub535) == NM_OK && nm_action_unregister(a540) == NM_OK);

    nm_action_diagnostics_t d{};
    CHECK(nm_action_get_diagnostics(&d) == NM_OK && d.hooked_mask == 0x3ffff && phases == 31);
    CHECK(d.overridden_projectile_selects == 4 && d.suppressed_primary_emissions == 1);

    // Verify playback() scaling when NM_ACTION_CALLER matches timing_calls + 18 / + 6.
    auto invoke_timing = [](float (*fn)(Word), Word act) -> float {
        g_action_timing_target = fn;
        return invoke_action_timing_site(act);
    };
    (void)invoke_timing(probe_caller, a);
    CHECK(captured_caller != 0);
    reset();
    bind_sites(&map, captured_caller - 18, [&](const char* name, void* detour, void** original) {
        sites[name] = detour;
        *original = reinterpret_cast<void*>(fake_timing);
        return true;
    });
    CHECK(nm_action_register_alias("Pr3Arrow", "BurningArrow", 2, &token) == NM_OK);
    CHECK(nm_action_set_animation_override("Pr3Arrow", &cfg, &anim_tok) == NM_OK);
    CHECK(invoke_timing(hook("animation_duration", fake_timing), a) == 0.5f);
    CHECK(hook("animation_duration", fake_timing)(a) == 1.0f);
    reset();
    bind_sites(&map, captured_caller - 6, [&](const char* name, void* detour, void** original) {
        sites[name] = detour;
        *original = reinterpret_cast<void*>(fake_timing);
        return true;
    });
    CHECK(nm_action_register_alias("Pr3Arrow", "BurningArrow", 2, &token) == NM_OK);
    CHECK(nm_action_set_animation_override("Pr3Arrow", &cfg, &anim_tok) == NM_OK);
    CHECK(invoke_timing(hook("animation_rate", fake_timing), a) == 2.0f);
    CHECK(hook("animation_rate", fake_timing)(a) == 1.0f);

    // Verify reentrant nm_shutdown / nm_initialize_for_build from an action callback fail closed without teardown.
    reset();
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, NM_NOMINAL_IMAGE_BASE, 0, nullptr) == NM_OK);
    static nm_status_t reentrant_shutdown_rc = NM_OK;
    static nm_status_t reentrant_init_rc = NM_OK;
    static nm_status_t host_info_rc = NM_ERR_NOT_INITIALIZED;
    reentrant_shutdown_rc = NM_OK;
    reentrant_init_rc = NM_OK;
    host_info_rc = NM_ERR_NOT_INITIALIZED;
    bind_sites(&map, 0, [&](const char* name, void* detour, void** original) {
        sites[name] = detour;
        if (std::strcmp(name, "skills.action_factory_lookup") == 0) *original = reinterpret_cast<void*>(fake_lookup);
        else *original = reinterpret_cast<void*>(fake_timing);
        return true;
    });
    uint64_t reent_sub = 0;
    CHECK(nm_action_subscribe_adapter(
              "BurningArrow",
              [](uint16_t, uint32_t, void*) {
                  reentrant_shutdown_rc = nm_shutdown();
                  reentrant_init_rc = nm_initialize_for_build(NM_BUILD_SYNTHETIC, NM_NOMINAL_IMAGE_BASE, 0, nullptr);
              },
              nullptr, &reent_sub) == NM_OK);
    CHECK(hook("factory_lookup", fake_lookup)(1045, &map, nullptr, 0) == &map);
    CHECK(reentrant_shutdown_rc == NM_ERR_INVALID_ARG && reentrant_init_rc == NM_ERR_INVALID_ARG);
    reentrant_shutdown_rc = NM_OK;
    reentrant_init_rc = NM_OK;
    CHECK(nm_test_dispatch_action_lifecycle("BurningArrow", 0) == NM_OK);
    CHECK(reentrant_shutdown_rc == NM_ERR_INVALID_ARG && reentrant_init_rc == NM_ERR_INVALID_ARG);
    CHECK(nm_action_unregister(reent_sub) == NM_OK);

    // Verify concurrent nm_shutdown() drains an in-flight callback calling nm_get_host_info() AND the original call.
    static std::atomic<bool> in_cb{false}, release_cb{false}, in_orig{false}, release_orig{false}, orig_done{false};
    in_cb = false;
    release_cb = false;
    in_orig = false;
    release_orig = false;
    orig_done = false;
    auto wait_until = [](const std::atomic<bool>& flag) {
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!flag.load(std::memory_order_acquire)) {
            if (std::chrono::steady_clock::now() >= deadline) return false;
            std::this_thread::yield();
        }
        return true;
    };
    auto blocking_lookup = +[](uint16_t, void* ctx, void*, uint8_t) -> void* {
        in_orig.store(true, std::memory_order_release);
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
        while (!release_orig.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
            std::this_thread::yield();
        orig_done.store(true, std::memory_order_release);
        return ctx;
    };
    bind_sites(&map, 0, [&](const char* name, void* detour, void** original) {
        sites[name] = detour;
        if (std::strcmp(name, "skills.action_factory_lookup") == 0) *original = reinterpret_cast<void*>(blocking_lookup);
        else *original = reinterpret_cast<void*>(fake_timing);
        return true;
    });
    uint64_t shutdown_sub = 0;
    CHECK(nm_action_subscribe_adapter(
              "BurningArrow",
              [](uint16_t, uint32_t, void*) {
                  in_cb.store(true, std::memory_order_release);
                  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                  while (!release_cb.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
                      std::this_thread::yield();
                  nm_host_info_t info{};
                  info.struct_size = sizeof(info);
                  host_info_rc = nm_get_host_info(&info);
              },
              nullptr, &shutdown_sub) == NM_OK);
    std::thread worker([&] { (void)hook("factory_lookup", fake_lookup)(1045, &map, nullptr, 0); });
    const bool entered_cb = wait_until(in_cb);
    std::atomic<bool> shutdown_finished{false};
    nm_status_t shutdown_rc = NM_ERR_INVALID_ARG;
    std::thread teardown([&] {
        shutdown_rc = nm_shutdown();
        shutdown_finished.store(true, std::memory_order_release);
    });
    std::this_thread::sleep_for(std::chrono::milliseconds(15));
    const bool still_waiting_during_cb = !shutdown_finished.load(std::memory_order_acquire);
    release_cb.store(true, std::memory_order_release);
    const bool entered_orig = wait_until(in_orig);
    std::this_thread::sleep_for(std::chrono::milliseconds(15));
    const bool still_waiting_during_orig = !shutdown_finished.load(std::memory_order_acquire);
    release_orig.store(true, std::memory_order_release);
    worker.join();
    teardown.join();
    CHECK(entered_cb && still_waiting_during_cb && entered_orig && still_waiting_during_orig);
    CHECK(host_info_rc == NM_OK && orig_done.load(std::memory_order_acquire));
    CHECK(shutdown_finished.load(std::memory_order_acquire) && shutdown_rc == NM_OK);

    reset();
    bind_sites(nullptr, 0, [](const char* site, void*, void**) {
        return std::strcmp(site, "skills.action_proj_emit_primary") != 0;
    });
    uint16_t hash{};
    uint8_t found{};
    uint32_t count{};
    CHECK(nm_action_query_hash("BurningArrow", &hash, &found) == NM_OK && hash == 1045 && found);
    CHECK(nm_action_list_registered(nullptr, 0, &count) == NM_OK && count > 1);
    CHECK(nm_action_register_alias("Pr3Arrow", "BurningArrow", 2, &token) == NM_ERR_SYMBOL_UNVERIFIED);
    CHECK(nm_action_subscribe_adapter("BurningArrow", [](uint16_t, uint32_t, void*) {}, nullptr, &token)
          == NM_ERR_SYMBOL_UNVERIFIED);
    nm_projectile_policy_t sup_p{NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED, -1, -1, 0};
    CHECK(nm_action_set_projectile_policy("BurningArrow", &sup_p, &token) == NM_ERR_SYMBOL_UNVERIFIED);
    CHECK(nm_action_set_animation_override("BurningArrow", &cfg, &token) == NM_ERR_SYMBOL_UNVERIFIED);
    reset();
    ++g_tests_passed;
    return 0;
}

int test_action_services() {
    const nm_abi_table_t* table = nullptr;
    CHECK(nm_get_abi_table(&table) == NM_OK && table->abi_version == 0x00000C00u);
    CHECK(sizeof(nm_projectile_policy_t) == 16 && sizeof(nm_animation_override_t) == 80);
    CHECK(sizeof(nm_action_diagnostics_t) == 56);
    CHECK(offsetof(nm_abi_table_t, action_register_alias) == 1800);
    CHECK(offsetof(nm_abi_table_t, action_get_diagnostics) == 1864);
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, NM_NOMINAL_IMAGE_BASE, 0, nullptr) == NM_OK);
    uint64_t alias = 0, other = 0, adapter = 0, policy = 0, animation = 0;
    uint16_t hash = 0;
    uint8_t found = 0;
    char oversized[256];
    std::memset(oversized, 'x', sizeof(oversized));
    CHECK(table->action_query_hash(oversized, &hash, &found) == NM_ERR_INVALID_ARG);
    oversized[255] = 0;
    CHECK(table->action_query_hash(oversized, &hash, &found) == NM_OK);
#if defined(_WIN32)
    CHECK(table->action_query_hash(reinterpret_cast<const char*>(1), &hash, &found) == NM_ERR_INVALID_ARG);
#endif
    CHECK(table->action_query_hash("BurningArrow", &hash, &found) == NM_OK && hash == 1045 && found);
    CHECK(table->action_register_alias("BurningArrow", "Fireball", 0, &alias) == NM_ERR_ALREADY_EXISTS);
    CHECK(table->action_register_alias("Pr3Arrow", "Missing", 0, &alias) == NM_ERR_NOT_FOUND);
    CHECK(table->action_register_alias("Pr3Arrow", "BurningArrow", 3, &alias) == NM_ERR_INVALID_ARG);
    CHECK(table->action_register_alias("Alias535", "BurningArrow", 2, &alias) == NM_OK);
    CHECK(table->action_register_alias("Alias540", "IceShot", 1, &other) == NM_ERR_ALREADY_EXISTS);
    CHECK(table->action_query_hash("Alias535", &hash, &found) == NM_OK && hash == 62136 && found);
    uint32_t count = 0;
    CHECK(table->action_list_registered(nullptr, 0, &count) == NM_OK && count > 1);
    std::vector<uint16_t> hashes(count);
    CHECK(table->action_list_registered(hashes.data(), count - 1, &count) == NM_ERR_BUFFER_TOO_SMALL);
    CHECK(table->action_list_registered(hashes.data(), count, &count) == NM_OK);
    CHECK(std::binary_search(hashes.begin(), hashes.end(), hash));

    uint32_t phases = 0;
    auto callback = [](uint16_t h, uint32_t phase, void* ctx) {
        if (h == 62136) *static_cast<uint32_t*>(ctx) |= 1u << phase;
    };
    CHECK(table->action_subscribe_adapter("Alias535", callback, &phases, &adapter) == NM_OK);
    for (uint32_t i = 0; i <= NM_ACTION_PHASE_EMIT_PRIMARY; ++i)
        CHECK(nm_test_dispatch_action_lifecycle("Alias535", i) == NM_OK);
    CHECK(phases == 31 && nm_test_dispatch_action_lifecycle("Alias535", 5) == NM_ERR_INVALID_ARG);

    nm_projectile_policy_t p{NM_PROJ_POLICY_OVERRIDE_ROW, -1, 2, 0}, actual{};
    CHECK(table->action_set_projectile_policy("Alias535", &p, &policy) == NM_ERR_INVALID_ARG);
    p.projectile_row_index = 4;
    p.flags = 1;
    CHECK(table->action_set_projectile_policy("Alias535", &p, &policy) == NM_ERR_INVALID_ARG);
    p.flags = 0;
    CHECK(table->action_set_projectile_policy("Alias535", &p, &policy) == NM_OK);
    CHECK(nm_test_eval_projectile_policy("Alias535", 0, &actual) == NM_OK && actual.mode == NM_PROJ_POLICY_STOCK);
    CHECK(nm_test_eval_projectile_policy("Alias535", 4, &actual) == NM_OK && actual.mode == NM_PROJ_POLICY_STOCK);
    CHECK(nm_test_eval_projectile_policy("Alias535", 5, &actual) == NM_OK && actual.projectile_row_index == 4);
    p.mode = NM_PROJ_POLICY_OVERRIDE_ART_VARIATION;
    CHECK(table->action_set_projectile_policy("Alias535", &p, &other) == NM_OK);
    CHECK(nm_test_eval_projectile_policy("Alias535", 5, &actual) == NM_OK && actual.art_variation_index == 2);
    CHECK(table->action_clear_override(other) == NM_OK);
    p.mode = NM_PROJ_POLICY_SUPPRESS_CLIENT_PREDICTED;
    CHECK(table->action_set_projectile_policy("Alias535", &p, &other) == NM_OK);
    CHECK(nm_test_eval_projectile_policy("Alias535", 5, &actual) == NM_OK && actual.mode == p.mode);
    CHECK(nm_test_eval_projectile_policy("Fireball", 5, &actual) == NM_OK && actual.mode == NM_PROJ_POLICY_STOCK);
    nm_animation_override_t cfg{-1, 0, -1, 0, "Run"}, result{};
    CHECK(table->action_set_animation_override("Alias535", &cfg, &animation) == NM_ERR_INVALID_ARG);
    cfg.speed_multiplier = 1.5f;
    cfg.flags = 2;
    CHECK(table->action_set_animation_override("Alias535", &cfg, &animation) == NM_ERR_INVALID_ARG);
    cfg.flags = 0;
    CHECK(table->action_set_animation_override("Alias535", &cfg, &animation) == NM_OK);
    CHECK(nm_test_eval_animation_override("Alias535", &result) == NM_OK && result.animation_id == 4 && result.speed_multiplier == 1.5f);
    nm_action_diagnostics_t d{};
    CHECK(table->action_get_diagnostics(&d) == NM_OK && d.hooked_mask == 0);
    CHECK(d.aliases_registered == 1 && d.adapters_registered == 1 && d.lifecycle_invocations == 5);
    CHECK(d.projectile_policies == 2 && d.animation_overrides == 1 && d.suppressed_primary_emissions == 1);
    CHECK(d.overridden_animation_selects == 1 && d.overridden_projectile_selects == 1);
    CHECK(table->action_unregister(adapter) == NM_OK && table->action_unregister(alias) == NM_OK);
    // Self-unregistering callback must not deadlock dispatch_gate and must stop future invocations.
    static uint64_t self_handle = 0;
    static int self_calls = 0;
    self_handle = 0;
    self_calls = 0;
    CHECK(table->action_subscribe_adapter(
              "BurningArrow",
              [](uint16_t, uint32_t, void*) {
                  ++self_calls;
                  (void)nm_action_unregister(self_handle);
              },
              nullptr, &self_handle) == NM_OK);
    CHECK(nm_test_dispatch_action_lifecycle("BurningArrow", 0) == NM_OK && self_calls == 1);
    CHECK(nm_test_dispatch_action_lifecycle("BurningArrow", 0) == NM_OK && self_calls == 1);
    // Concurrent unregister waits for an in-flight callback to finish on dispatch_gate.
    static std::atomic<bool> cb_entered{false}, cb_release{false}, cb_exited{false};
    cb_entered = false;
    cb_release = false;
    cb_exited = false;
    uint64_t drain_handle = 0;
    CHECK(table->action_subscribe_adapter(
              "BurningArrow",
              [](uint16_t, uint32_t, void*) {
                  cb_entered.store(true, std::memory_order_release);
                  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
                  while (!cb_release.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < deadline)
                      std::this_thread::yield();
                  cb_exited.store(true, std::memory_order_release);
              },
              nullptr, &drain_handle) == NM_OK);
    std::thread cb_worker([&] { (void)nm_test_dispatch_action_lifecycle("BurningArrow", 0); });
    const auto cb_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(5);
    while (!cb_entered.load(std::memory_order_acquire) && std::chrono::steady_clock::now() < cb_deadline)
        std::this_thread::yield();
    const bool cb_did_enter = cb_entered.load(std::memory_order_acquire);
    std::atomic<bool> unreg_done{false};
    std::thread unreg_worker([&] {
        (void)table->action_unregister(drain_handle);
        unreg_done.store(true, std::memory_order_release);
    });
    std::this_thread::sleep_for(std::chrono::milliseconds(15));
    const bool waited_for_cb = !unreg_done.load(std::memory_order_acquire);
    cb_release.store(true, std::memory_order_release);
    cb_worker.join();
    unreg_worker.join();
    CHECK(cb_did_enter && waited_for_cb && cb_exited.load(std::memory_order_acquire) &&
          unreg_done.load(std::memory_order_acquire));
    phases = 0;
    CHECK(nm_test_dispatch_action_lifecycle("Alias535", 0) == NM_OK && phases == 0);
    CHECK(table->action_query_hash("Alias535", &hash, &found) == NM_OK && !found);
    CHECK(table->action_clear_override(other) == NM_OK);
    CHECK(table->action_clear_override(animation) == NM_OK);
    CHECK(nm_test_eval_animation_override("Alias535", &result) == NM_ERR_NOT_FOUND);
    CHECK(nm_shutdown() == NM_OK);
    CHECK(table->action_get_diagnostics(&d) == NM_OK && !d.projectile_policies && !d.lifecycle_invocations);
    ++g_tests_passed;
    return 0;
}

int test_files_oodle_decompress() {
    using nativemods::oodle_decompress_guarded;
    const uint64_t fake = reinterpret_cast<uint64_t>(&fake_oodle_decompress);

    // 1. Slot, export and status code (ABI 0.9.0 slot 223, 1872 B table)
    CHECK(offsetof(nm_abi_table_t, files_oodle_decompress) == 8u + 223u * 8u);
    const nm_abi_table_t* tbl = nullptr;
    CHECK(nm_get_abi_table(&tbl) == NM_OK && tbl != nullptr);
    CHECK(tbl->files_oodle_decompress == &nm_files_oodle_decompress);
    CHECK(NM_ERR_INVALID_DATA == -18);

    // 2. Every verified build carries the decoder symbol (resolution is by name, never a raw RVA)
    for (nm_build_id_t b : {NM_BUILD_3_29_3C_327984, NM_BUILD_3_29_3C_328126, NM_BUILD_3_29_3D_328228}) {
        const nativemods::EmbeddedSymbol* sym = nativemods::find_symbol(b, "files.oodle_decompress");
        CHECK(sym != nullptr && sym->rva == 0x2c9d520ull);
        CHECK(sym->expected_bytes_hex != nullptr && std::strcmp(sym->expected_bytes_hex, "4055535657415441") == 0);
    }

    // 3. Argument validation happens before the decoder is touched
    uint8_t comp[4] = {0x5A, 0, 0, 0};
    std::vector<uint8_t> out(64, 0xEE);
    g_fake_oodle = {};
    CHECK(oodle_decompress_guarded(fake, nullptr, 4, out.data(), out.size()) == NM_ERR_INVALID_ARG);
    CHECK(oodle_decompress_guarded(fake, comp, 0, out.data(), out.size()) == NM_ERR_INVALID_ARG);
    CHECK(oodle_decompress_guarded(fake, comp, 4, nullptr, out.size()) == NM_ERR_INVALID_ARG);
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), 0) == NM_ERR_INVALID_ARG);
    CHECK(oodle_decompress_guarded(fake, comp, NM_OODLE_MAX_DECOMPRESSED_BYTES + 1u, out.data(), out.size()) == NM_ERR_PAYLOAD_TOO_LARGE);
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), NM_OODLE_MAX_DECOMPRESSED_BYTES + 1u) == NM_ERR_PAYLOAD_TOO_LARGE);
    CHECK(oodle_decompress_guarded(0, comp, 4, out.data(), out.size()) == NM_ERR_SYMBOL_NOT_FOUND);
    CHECK(g_fake_oodle.calls == 0);

    // 4. Success: all 14 arguments as the game expects, exact output
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), out.size()) == NM_OK);
    CHECK(g_fake_oodle.calls == 1 && g_fake_oodle.args_ok);
    CHECK(g_fake_oodle.mem_len == 4ll * 1024 * 1024);
    for (size_t i = 0; i < out.size(); ++i) CHECK(out[i] == static_cast<uint8_t>(0x5A ^ i));
    std::vector<uint8_t> max_out(NM_OODLE_MAX_DECOMPRESSED_BYTES);
    CHECK(oodle_decompress_guarded(fake, comp, 4, max_out.data(), max_out.size()) == NM_OK);
    CHECK(max_out.back() == static_cast<uint8_t>(0x5A ^ (max_out.size() - 1)));
    // A decoder writing past rawLen never reaches the caller's memory beyond raw_len
    comp[1] = 4;
    std::vector<uint8_t> tail(64 + 64, 0xEE);
    CHECK(oodle_decompress_guarded(fake, comp, 4, tail.data(), 64) == NM_OK);
    CHECK(tail[63] == static_cast<uint8_t>(0x5A ^ 63));
    for (size_t i = 64; i < tail.size(); ++i) CHECK(tail[i] == 0xEE);
    comp[1] = 0;

    // 5. Failures become statuses, never crashes
    comp[1] = 1;
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), out.size()) == NM_ERR_INVALID_DATA);
    comp[1] = 3;
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), out.size()) == NM_ERR_INVALID_DATA);
    comp[1] = 2;
    CHECK(oodle_decompress_guarded(fake, comp, 4, out.data(), out.size()) == NM_ERR_GAME_EXCEPTION);
#if defined(_WIN32)
    CHECK(oodle_decompress_guarded(0x1234, comp, 4, out.data(), out.size()) == NM_ERR_GAME_EXCEPTION);
#endif

    // 5b. Live path latch: data errors keep the decoder usable, a fault disables it for good
    comp[1] = 3;
    CHECK(nativemods::oodle_decompress_latched(fake, comp, 4, out.data(), out.size()) == NM_ERR_INVALID_DATA);
    comp[1] = 0;
    CHECK(nativemods::oodle_decompress_latched(fake, comp, 4, out.data(), out.size()) == NM_OK);
    comp[1] = 2;
    CHECK(nativemods::oodle_decompress_latched(fake, comp, 4, out.data(), out.size()) == NM_ERR_GAME_EXCEPTION);
    comp[1] = 0;
    const int calls_at_fault = g_fake_oodle.calls;
    CHECK(nativemods::oodle_decompress_latched(fake, comp, 4, out.data(), out.size()) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(g_fake_oodle.calls == calls_at_fault);
    nativemods::oodle_reset_fault_latch_for_tests();
    CHECK(nativemods::oodle_decompress_latched(fake, comp, 4, out.data(), out.size()) == NM_OK);

    // 6. Concurrent callers each get their own decoder scratch and a correct result
    comp[1] = 0;
    std::atomic<int> thread_failures{0};
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&, t] {
            uint8_t tc[2] = {static_cast<uint8_t>(t * 17), 0};
            std::vector<uint8_t> to(4096);
            for (int k = 0; k < 50; ++k) {
                if (oodle_decompress_guarded(fake, tc, 2, to.data(), to.size()) != NM_OK ||
                    to[4095] != static_cast<uint8_t>(tc[0] ^ 0xFF)) {
                    ++thread_failures;
                }
            }
        });
    }
    for (auto& th : threads) th.join();
    CHECK(thread_failures.load() == 0);

    // 7. Exported entry point: not initialized, then synthetic (no game decoder) is NotSupported
    (void)nm_shutdown();
    CHECK(nm_files_oodle_decompress(comp, 4, out.data(), out.size()) == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    CHECK(nm_files_oodle_decompress(nullptr, 4, out.data(), out.size()) == NM_ERR_INVALID_ARG);
    CHECK(nm_files_oodle_decompress(comp, 4, out.data(), out.size()) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

} // namespace

// nm_patch_code: a thread keeps running two instructions while both are redirected and restored together. The first
// crosses a cache line, where a plain write can be seen half done. Every failure leaves both as they were.
int test_patch_code() {
#if defined(_WIN32)
    // How a host asks for support: only Wine/Proton refuses before looking at the arguments.
    const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    const bool is_wine = ntdll != nullptr && GetProcAddress(ntdll, "wine_get_version") != nullptr;
    CHECK(nm_patch_code(nullptr, 0) == (is_wine ? NM_ERR_NOT_SUPPORTED_ON_PLATFORM : NM_ERR_INVALID_ARG));
    namespace ht = nativemods::hook_test;
    {
        ScopedAssumeWine assume_wine;
        CHECK(nm_patch_code(nullptr, 0) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    }
    ScopedForceThreadFreeze force_freeze;
    using nativemods::HookEngine;
    auto* page = static_cast<uint8_t*>(HookEngine::alloc_exec_page(4096));
    CHECK(page != nullptr);
    std::memset(page, 0xCC, 4096);
    // mov eax,[rcx+0xd0] ; mov edx,[rcx+0xd0] ; shl edx,8 ; or eax,edx ; ret
    const uint8_t code[] = {0x8B, 0x81, 0xD0, 0, 0, 0, 0x8B, 0x91, 0xD0, 0, 0, 0, 0xC1, 0xE2, 0x08, 0x09, 0xD0, 0xC3};
    uint8_t* const fn = page + 61;
    std::memcpy(fn, code, sizeof(code));
    int32_t world[0x40] = {};
    world[0xD0 / 4] = 60;
    auto* cell = reinterpret_cast<int32_t*>(page + 0x800);
    *cell = 51;

    uint8_t redirected[2][6] = {{0x8B, 0x05}, {0x8B, 0x15}}; // the same registers from [rip+disp32]
    for (int i = 0; i < 2; ++i) {
        const auto disp = static_cast<int32_t>(reinterpret_cast<uint8_t*>(cell) - (fn + i * 6 + 6));
        std::memcpy(redirected[i] + 2, &disp, sizeof(disp));
    }
    const auto address = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(fn));
    const nm_code_patch_t redirect[2] = {{address, code, redirected[0], 6}, {address + 6, code + 6, redirected[1], 6}};
    const nm_code_patch_t restore[2] = {{address, redirected[0], code, 6}, {address + 6, redirected[1], code + 6, 6}};

    auto call = reinterpret_cast<int(NM_CALL*)(const int32_t*)>(fn);
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> calls{0}, bad{0};
    std::thread runner([&] {
        while (!stop.load(std::memory_order_relaxed)) {
            const int v = call(world);
            const int first = v & 0xFF, second = v >> 8;
            if ((first != 60 && first != 51) || (second != 60 && second != 51)) bad.fetch_add(1);
            calls.fetch_add(1, std::memory_order_relaxed);
        }
    });
    while (calls.load() == 0) std::this_thread::yield();
    bool ok = true;
    for (int i = 0; i < 500 && ok; ++i) {
        ok = nm_patch_code(redirect, 2) == NM_OK && call(world) == (51 << 8 | 51) && ht::last_frozen_threads.load() >= 1;
        ok = ok && nm_patch_code(restore, 2) == NM_OK && call(world) == (60 << 8 | 60);
    }
    for (std::atomic<int>* fault : {&ht::fail_protect, &ht::fail_protect_check, &ht::fail_enumeration, &ht::fail_thread_context}) {
        fault->store(1);
        ok = ok && nm_patch_code(redirect, 2) == NM_ERR_ALLOC_FAILED && fault->load() == 0;
        fault->store(0);
        const uint64_t before = calls.load();
        while (calls.load() == before) std::this_thread::yield(); // the runner was resumed
        ok = ok && std::memcmp(fn, code, sizeof(code)) == 0;
    }
    stop.store(true);
    runner.join();
    CHECK(ok);
    CHECK(bad.load() == 0);

    const nm_code_patch_t second_differs[2] = {redirect[0], restore[1]};
    CHECK(nm_patch_code(second_differs, 2) == NM_ERR_BYTE_MISMATCH);
    CHECK(std::memcmp(fn, code, sizeof(code)) == 0);

    // A thread between two instructions of one range: refused.
    HANDLE parked = CreateThread(nullptr, 0, &wait_event_thread, nullptr, CREATE_SUSPENDED, nullptr);
    CHECK(parked != nullptr);
    alignas(16) CONTEXT ctx{};
    ctx.ContextFlags = CONTEXT_CONTROL;
    CHECK(GetThreadContext(parked, &ctx));
    const DWORD64 start = ctx.Rip;
    ctx.Rip = address + 6;
    CHECK(SetThreadContext(parked, &ctx));
    uint8_t both[12];
    std::memcpy(both, redirected[0], 6);
    std::memcpy(both + 6, redirected[1], 6);
    const nm_code_patch_t wide{address, code, both, 12};
    CHECK(nm_patch_code(&wide, 1) == NM_ERR_ALLOC_FAILED);
    CHECK(std::memcmp(fn, code, sizeof(code)) == 0);
    CHECK(nm_patch_code(redirect, 2) == NM_OK); // at the start of the second range
    CHECK(nm_patch_code(restore, 2) == NM_OK);
    ctx.Rip = start;
    CHECK(SetThreadContext(parked, &ctx));
    ResumeThread(parked);
    WaitForSingleObject(parked, INFINITE);
    CloseHandle(parked);

    // The page gets its protection back, and one that cannot be made writable is an error, not a fault.
    DWORD old = 0;
    CHECK(VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &old));
    CHECK(nm_patch_code(redirect, 2) == NM_OK);
    MEMORY_BASIC_INFORMATION info{};
    CHECK(VirtualQuery(page, &info, sizeof(info)) != 0 && info.Protect == PAGE_EXECUTE_READ);
    CHECK(nm_patch_code(restore, 2) == NM_OK);
    const nm_code_patch_t unmapped{0x10, code, redirected[0], 6};
    CHECK(nm_patch_code(&unmapped, 1) == NM_ERR_ALLOC_FAILED);

    // Two patches, the second across a page border: each page gets its own protection back, after a success and a failure.
    auto* pages = static_cast<uint8_t*>(HookEngine::alloc_exec_page(8192));
    CHECK(pages != nullptr);
    std::memset(pages, 0x90, 8192);
    const uint8_t nops[6] = {0x90, 0x90, 0x90, 0x90, 0x90, 0x90}, traps[6] = {0xCC, 0xCC, 0xCC, 0xCC, 0xCC, 0xCC};
    const auto first_page = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(pages));
    const nm_code_patch_t across[2] = {{first_page + 0x100, nops, traps, 6}, {first_page + 0xFFD, nops, traps, 6}};
    CHECK(VirtualProtect(pages, 4096, PAGE_EXECUTE_READ, &old));
    CHECK(VirtualProtect(pages + 4096, 4096, PAGE_READONLY, &old));
    auto protections_kept = [&] {
        MEMORY_BASIC_INFORMATION a{}, b{};
        return VirtualQuery(pages, &a, sizeof(a)) != 0 && VirtualQuery(pages + 4096, &b, sizeof(b)) != 0 &&
               a.Protect == PAGE_EXECUTE_READ && b.Protect == PAGE_READONLY;
    };
    ht::fail_protect_check.store(1);
    CHECK(nm_patch_code(across, 2) == NM_ERR_ALLOC_FAILED);
    CHECK(protections_kept() && std::memcmp(pages + 0xFFD, nops, 6) == 0);
    CHECK(nm_patch_code(across, 2) == NM_OK);
    CHECK(protections_kept() && std::memcmp(pages + 0x100, traps, 6) == 0 && std::memcmp(pages + 0xFFD, traps, 6) == 0);
    HookEngine::free_exec_page(pages, 8192);

    const nm_code_patch_t overlapping[2] = {redirect[0], {address + 5, code + 5, redirected[1], 6}};
    const nm_code_patch_t too_long{address, code, code, 17};
    CHECK(nm_patch_code(nullptr, 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_patch_code(redirect, 0) == NM_ERR_INVALID_ARG);
    CHECK(nm_patch_code(redirect, HookEngine::kMaxCodePatches + 1) == NM_ERR_INVALID_ARG);
    CHECK(nm_patch_code(overlapping, 2) == NM_ERR_INVALID_ARG);
    CHECK(nm_patch_code(&too_long, 1) == NM_ERR_INVALID_ARG);
    HookEngine::free_exec_page(page, 4096);
#else
    CHECK(nm_patch_code(nullptr, 0) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
#endif
    ++g_tests_passed;
    return 0;
}

// nm_read_original_code: hooked prologues read as their pre-patch bytes, everything else live.
int test_read_original_code_under_hooks() {
    using nativemods::HookEngine;
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    void* code_page = HookEngine::alloc_exec_page(4096);
    CHECK(code_page != nullptr);
    auto* code = static_cast<uint8_t*>(code_page);
    std::memset(code, 0x90, 12);
    code[12] = 0x48u; code[13] = 0x89u; code[14] = 0xC0u; // mov rax, rax (stolen_len == 15)
#if defined(_WIN32)
    code[15] = 0x8Du; code[16] = 0x41u; code[17] = 0x07u; code[18] = 0xC3u; // lea eax, [rcx + 7] ; ret
    FlushInstructionCache(GetCurrentProcess(), code_page, 4096);
#else
    code[15] = 0x8Du; code[16] = 0x47u; code[17] = 0x07u; code[18] = 0xC3u; // lea eax, [rdi + 7] ; ret
    __builtin___clear_cache(static_cast<char*>(code_page), static_cast<char*>(code_page) + 4096);
#endif
    uint8_t pristine[24];
    std::memcpy(pristine, code, sizeof(pristine));
    const uint64_t addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(code_page));

    uint8_t buf[24] = {};
    CHECK(nm_read_original_code(0, buf, sizeof(buf)) == NM_ERR_INVALID_ARG);
    CHECK(nm_read_original_code(addr, nullptr, 4) == NM_ERR_INVALID_ARG);
    CHECK(nm_read_original_code(addr, buf, sizeof(buf)) == NM_OK);
    CHECK(std::memcmp(buf, pristine, sizeof(buf)) == 0);

    auto pre_cb = [](nm_hook_context_t*, void*) {};
    nm_hook_handle_t h = NM_HOOK_INVALID;
    CHECK(nm_install_inline_chain_hook(addr, "90909090", NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &h) == NM_OK);
    CHECK(code[0] == 0xFFu && code[1] == 0x25u); // live prologue is now the jump

    // Whole range: prologue from the saved copy, tail live.
    std::memset(buf, 0, sizeof(buf));
    CHECK(nm_read_original_code(addr, buf, sizeof(buf)) == NM_OK);
    CHECK(std::memcmp(buf, pristine, sizeof(buf)) == 0);
    // Starts inside the patch and runs past it.
    std::memset(buf, 0, sizeof(buf));
    CHECK(nm_read_original_code(addr + 10, buf, 8) == NM_OK);
    CHECK(std::memcmp(buf, pristine + 10, 8) == 0);
    // Strictly inside the patch.
    std::memset(buf, 0, sizeof(buf));
    CHECK(nm_read_original_code(addr + 5, buf, 4) == NM_OK);
    CHECK(std::memcmp(buf, pristine + 5, 4) == 0);
    // Entirely after the patch: plain live read.
    CHECK(nm_read_original_code(addr + 15, buf, 4) == NM_OK);
    CHECK(std::memcmp(buf, pristine + 15, 4) == 0);
    // A range that would wrap the address space is refused before any read.
    CHECK(nm_read_original_code(UINT64_MAX - 1, buf, 4) == NM_ERR_INVALID_ARG);

    // Two hooked prologues inside one read: both come from their saved copies.
    std::memcpy(code + 32, pristine, 19);
    nm_hook_handle_t h2 = NM_HOOK_INVALID;
    CHECK(nm_install_inline_chain_hook(addr + 32, "90909090", NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &h2) == NM_OK);
    uint8_t wide[51] = {};
    CHECK(nm_read_original_code(addr, wide, sizeof(wide)) == NM_OK);
    CHECK(std::memcmp(wide, pristine, 19) == 0);
    CHECK(std::memcmp(wide + 32, pristine, 19) == 0);
    CHECK(nm_remove_hook(h2) == NM_OK);

    CHECK(nm_remove_hook(h) == NM_OK);
    std::memset(buf, 0, sizeof(buf));
    CHECK(nm_read_original_code(addr, buf, sizeof(buf)) == NM_OK);
    CHECK(std::memcmp(buf, pristine, sizeof(buf)) == 0);
    // After removal there is no stale overlay: a live change reads back as-is.
    code[0] = 0xCCu;
    CHECK(nm_read_original_code(addr, buf, 1) == NM_OK);
    CHECK(buf[0] == 0xCCu);
    code[0] = 0x90u;

    CHECK(nm_shutdown() == NM_OK);
    CHECK(nm_read_original_code(addr, buf, 1) == NM_ERR_NOT_INITIALIZED);
    HookEngine::free_exec_page(code_page, 4096);
    ++g_tests_passed;
    return 0;
}

int test_tooltip_rebuild_identity_and_invalidation() {
    using nativemods::Phase4Services;

    // 1. Verify ui.item_popup_rebuild & all 13 new tooltip/inventory offsets in 3.29.3d and 3.29.3c.
    for (nm_build_id_t bid : {NM_BUILD_3_29_3D_328228, NM_BUILD_3_29_3C_327984, NM_BUILD_3_29_3C_328126}) {
        const auto* rebuild_sym = nativemods::find_symbol(bid, "ui.item_popup_rebuild");
        CHECK(rebuild_sym != nullptr && rebuild_sym->rva == 0x16bda90ull);
        CHECK(rebuild_sym->expected_bytes_hex != nullptr && std::strlen(rebuild_sym->expected_bytes_hex) == 32u);

        struct OffExpect {
            const char* name;
            size_t      offset;
        };
        const OffExpect expected[] = {
            {"ui.manager.active_tooltip_owner",       0x270u},
            {"ui.control.tooltips_begin",             0x1F8u},
            {"ui.control.tooltips_end",               0x200u},
            {"items.item_view.hover_container",       0x4F8u},
            {"items.inv_mgr.entries_begin",           0x168u},
            {"items.inv_mgr.entries_end",             0x170u},
            {"ui.item_hover.inventory",               0x2E0u},
            {"ui.item_hover.is_dirty",                0x384u},
            {"ui.item_hover.copy_text",               0x398u},
            {"ui.item_hover.copy_text_valid",         0x3C0u},
            {"ui.item_hover_container.primary_popup", 0x2B8u},
            {"ui.item_desc.frame_style",              0x090u},
            {"ui.item_desc.is_compact",               0xF14u},
        };
        for (const auto& e : expected) {
            const auto* o = nativemods::find_offset(bid, e.name);
            CHECK(o != nullptr && o->offset == e.offset);
        }
    }

    // 2. Test resolve_item_inventory_identity_raw across all 3 passes + ground-item case.
    struct FakeSlot {
        void*   entity;
        int32_t grid_x;
        int32_t grid_y;
    };
    struct FakeRbNode {
        FakeRbNode* left;
        FakeRbNode* parent;
        FakeRbNode* right;
        uint8_t     color;
        uint8_t     isnil;
        uint8_t     pad0[6];
        uint32_t    item_id;
        uint32_t    pad1;
        FakeSlot*   slot;
    };
    static_assert(offsetof(FakeRbNode, isnil) == 0x19u);
    static_assert(offsetof(FakeRbNode, item_id) == 0x20u);
    static_assert(offsetof(FakeRbNode, slot) == 0x28u);

    struct FakeInvEntry {
        uint32_t inv_id;
        uint32_t pad;
        void*    inv_ptr;
        void*    ctrl;
    };
    static_assert(sizeof(FakeInvEntry) == 24u);

    // Build synthetic inventories (personal inv 1, guild inv 70, trade inv 91) with RB-tree slot_map at +0x188.
    uint8_t map_entity_1[16] = {};
    uint8_t map_entity_guild[16] = {};
    uint8_t map_entity_ground[16] = {};
    uint8_t other_entity[16] = {};

    FakeSlot slot_other{other_entity, 0, 0};
    FakeSlot slot_map1{map_entity_1, 3, 2};
    FakeRbNode head_p{nullptr, nullptr, nullptr, 1, 1, {}, 0, 0, nullptr};
    FakeRbNode node_other{&head_p, nullptr, &head_p, 1, 0, {}, 10u, 0, &slot_other};
    FakeRbNode node_map1{&node_other, &head_p, &head_p, 1, 0, {}, 42u, 0, &slot_map1};
    node_other.parent = &node_map1;
    head_p.parent = &node_map1;

    std::vector<uint8_t> inv_personal(0x200u, 0u);
    {
        void* h = &head_p;
        uint64_t sz = 2u;
        std::memcpy(inv_personal.data() + 0x188u, &h, sizeof(h));
        std::memcpy(inv_personal.data() + 0x190u, &sz, sizeof(sz));
    }

    FakeSlot slot_guild{map_entity_guild, 5, 4};
    FakeRbNode head_g{nullptr, nullptr, nullptr, 1, 1, {}, 0, 0, nullptr};
    FakeRbNode node_guild{&head_g, &head_g, &head_g, 1, 0, {}, 99u, 0, &slot_guild};
    head_g.parent = &node_guild;

    std::vector<uint8_t> inv_guild(0x200u, 0u);
    {
        void* h = &head_g;
        uint64_t sz = 1u;
        std::memcpy(inv_guild.data() + 0x188u, &h, sizeof(h));
        std::memcpy(inv_guild.data() + 0x190u, &sz, sizeof(sz));
    }

    // Synthetic InstanceClient with personal (+0x100), guild (+0x300), trade (+0x500) InventoryManagers.
    std::vector<uint8_t> fake_ic(0x800u, 0u);
    FakeInvEntry personal_entries[1] = {{1u, 0u, inv_personal.data(), nullptr}};
    FakeInvEntry guild_entries[1]    = {{70u, 0u, inv_guild.data(), nullptr}};
    {
        uint8_t* pb = reinterpret_cast<uint8_t*>(personal_entries);
        uint8_t* pe = pb + sizeof(personal_entries);
        std::memcpy(fake_ic.data() + 0x100u + 0x168u, &pb, sizeof(pb));
        std::memcpy(fake_ic.data() + 0x100u + 0x170u, &pe, sizeof(pe));

        uint8_t* gb = reinterpret_cast<uint8_t*>(guild_entries);
        uint8_t* ge = gb + sizeof(guild_entries);
        std::memcpy(fake_ic.data() + 0x300u + 0x168u, &gb, sizeof(gb));
        std::memcpy(fake_ic.data() + 0x300u + 0x170u, &ge, sizeof(ge));
    }

    // Synthetic InventoryGrid + InventoryItemView + child control + UIManager.
    constexpr uint64_t kFakeVtItemView = 0x143487270ull;
    std::vector<uint8_t> fake_grid(0x600u, 0u);
    {
        uint32_t gid = 1u;
        std::memcpy(fake_grid.data() + 0x5C0u, &gid, sizeof(gid));
    }
    std::vector<uint8_t> fake_view(0x6A0u, 0u);
    {
        uint64_t vt = kFakeVtItemView;
        uint16_t tag = NM_TAG_INV_ITEM_VIEW;
        void* parent = fake_grid.data();
        void* ent = map_entity_1;
        void* inv = inv_personal.data();
        uint32_t iid = 42u;
        std::memcpy(fake_view.data() + 0x000u, &vt, sizeof(vt));
        std::memcpy(fake_view.data() + 0x1D8u, &tag, sizeof(tag));
        std::memcpy(fake_view.data() + 0x1E0u, &parent, sizeof(parent));
        std::memcpy(fake_view.data() + 0x420u, &ent, sizeof(ent));
        std::memcpy(fake_view.data() + 0x670u, &inv, sizeof(inv));
        std::memcpy(fake_view.data() + 0x678u, &iid, sizeof(iid));
    }
    std::vector<uint8_t> fake_child(0x220u, 0u);
    {
        void* parent = fake_view.data();
        std::memcpy(fake_child.data() + 0x1E0u, &parent, sizeof(parent));
    }
    std::vector<uint8_t> fake_uimgr(0x300u, 0u);
    {
        void* owner = fake_view.data();
        void* hov = fake_child.data();
        std::memcpy(fake_uimgr.data() + 0x270u, &owner, sizeof(owner));
        std::memcpy(fake_uimgr.data() + 0x230u, &hov, sizeof(hov));
    }

    const Phase4Services::TooltipInventoryLayout inv_lay{
        0x100u, 0x300u, 0x500u,
        0x168u, 0x170u,
        0x188u,
        0x230u, 0x270u,
        0x1E0u, 0x1D8u,
        0x420u, 0x670u, 0x678u,
        0x5C0u,
        kFakeVtItemView,
    };

    // Case A: Pass 1 fast path + UIManager active_tooltip_owner enrichment.
    {
        nm_item_snapshot_t snap{};
        Phase4Services::resolve_item_inventory_identity_raw(
            map_entity_1, inv_personal.data(), fake_ic.data(), fake_uimgr.data(), inv_lay, snap);
        CHECK(snap.inventory_id == 1u);
        CHECK(snap.item_id == 42u);
        CHECK(snap.grid_x == 3);
        CHECK(snap.grid_y == 2);
        CHECK(snap.item_view == fake_view.data());
    }

    // Case B: Currency use-mode (no UIManager hovered match), Pass 1 still resolves from hint_inventory + InstanceClient!
    {
        nm_item_snapshot_t snap{};
        Phase4Services::resolve_item_inventory_identity_raw(
            map_entity_1, inv_personal.data(), fake_ic.data(), nullptr, inv_lay, snap);
        CHECK(snap.inventory_id == 1u);
        CHECK(snap.item_id == 42u);
        CHECK(snap.grid_x == 3);
        CHECK(snap.grid_y == 2);
        CHECK(snap.item_view == nullptr);
    }

    // Case C: Pass 2 fallback (hint_inventory == nullptr, item is in guild stash InventoryManager).
    {
        nm_item_snapshot_t snap{};
        Phase4Services::resolve_item_inventory_identity_raw(
            map_entity_guild, nullptr, fake_ic.data(), nullptr, inv_lay, snap);
        CHECK(snap.inventory_id == 70u);
        CHECK(snap.item_id == 99u);
        CHECK(snap.grid_x == 5);
        CHECK(snap.grid_y == 4);
    }

    // Case D: Pass 3 fallback (no InstanceClient, no hint_inventory — resolves from hovered child's InventoryItemView).
    {
        nm_item_snapshot_t snap{};
        Phase4Services::resolve_item_inventory_identity_raw(
            map_entity_1, nullptr, nullptr, fake_uimgr.data(), inv_lay, snap);
        CHECK(snap.inventory_id == 1u);
        CHECK(snap.item_id == 42u);
        CHECK(snap.grid_x == 3);
        CHECK(snap.grid_y == 2);
        CHECK(snap.item_view == fake_view.data());
    }

    // Case E: Ground / chat-linked item (not in any inventory) preserves inv=0, item=0, grid=-1/-1.
    {
        nm_item_snapshot_t snap{};
        Phase4Services::resolve_item_inventory_identity_raw(
            map_entity_ground, nullptr, fake_ic.data(), fake_uimgr.data(), inv_lay, snap);
        CHECK(snap.inventory_id == 0u);
        CHECK(snap.item_id == 0u);
        CHECK(snap.grid_x == -1);
        CHECK(snap.grid_y == -1);
        CHECK(snap.item_view == nullptr);
    }

    // 3. Test collect_and_invalidate_item_popups_raw (primary + comparison + deduplication + non-popup ignored).
    constexpr uint64_t kFakeVtItemPopup = 0x143482700ull;
    constexpr uint64_t kFakeVtOtherCtrl = 0x143033598ull;

    std::vector<uint8_t> popup_primary(0x400u, 0u);
    std::vector<uint8_t> popup_compare(0x400u, 0u);
    std::vector<uint8_t> other_ctrl(0x400u, 0u);
    {
        uint64_t vt = kFakeVtItemPopup;
        std::memcpy(popup_primary.data(), &vt, sizeof(vt));
        popup_primary[0x384u] = 0u;
        popup_primary[0x3C0u] = 1u; // has cached copy_text

        std::memcpy(popup_compare.data(), &vt, sizeof(vt));
        popup_compare[0x384u] = 0u;
        popup_compare[0x3C0u] = 0u; // no cached copy_text

        uint64_t vto = kFakeVtOtherCtrl;
        std::memcpy(other_ctrl.data(), &vto, sizeof(vto));
        other_ctrl[0x384u] = 0u;
    }

    void* hc_children[3] = {popup_primary.data(), popup_compare.data(), other_ctrl.data()};
    std::vector<uint8_t> hover_container(0x300u, 0u);
    {
        uint16_t tag = 0x44DFu;
        void* primary = popup_primary.data();
        uint8_t* cb = reinterpret_cast<uint8_t*>(hc_children);
        uint8_t* ce = cb + sizeof(hc_children);
        std::memcpy(hover_container.data() + 0x1D8u, &tag, sizeof(tag));
        std::memcpy(hover_container.data() + 0x2B8u, &primary, sizeof(primary));
        std::memcpy(hover_container.data() + 0x0C0u, &cb, sizeof(cb));
        std::memcpy(hover_container.data() + 0x0C8u, &ce, sizeof(ce));
    }

    // Attach hover_container BOTH as tooltip entry on fake_view (+0x1F8..+0x200) AND at fake_view+0x4F8 to test dedup!
    struct FakeTooltipEntry {
        void*   tooltip;
        uint64_t pad0;
        uint64_t pad1;
    };
    static_assert(sizeof(FakeTooltipEntry) == 24u);
    FakeTooltipEntry tip_entries[1] = {{hover_container.data(), 0u, 0u}};
    {
        uint8_t* tb = reinterpret_cast<uint8_t*>(tip_entries);
        uint8_t* te = tb + sizeof(tip_entries);
        void* hc = hover_container.data();
        std::memcpy(fake_view.data() + 0x1F8u, &tb, sizeof(tb));
        std::memcpy(fake_view.data() + 0x200u, &te, sizeof(te));
        std::memcpy(fake_view.data() + 0x4F8u, &hc, sizeof(hc));
    }

    const Phase4Services::TooltipInvalidateLayout inv_tip_lay{
        0x230u, 0x270u,
        0x0C0u, 0x0C8u,
        0x1D8u, 0x1E0u,
        0x1F8u, 0x200u,
        0x4F8u, 0x2B8u,
        0x384u, 0x398u, 0x3C0u,
        kFakeVtItemPopup,
        kFakeVtItemView,
    };

    struct DestroyTracker {
        int   calls = 0;
        void* last_ws = nullptr;
    } tracker{};
    auto destroy_ws_cb = [](void* ws, void* ud) {
        auto* t = static_cast<DestroyTracker*>(ud);
        ++t->calls;
        t->last_ws = ws;
    };

    const uint32_t invalidated = Phase4Services::collect_and_invalidate_item_popups_raw(
        fake_uimgr.data(), inv_tip_lay, destroy_ws_cb, &tracker);
    CHECK(invalidated == 2u);
    CHECK(popup_primary[0x384u] == 1u);
    CHECK(popup_primary[0x3C0u] == 0u);
    CHECK(popup_compare[0x384u] == 1u);
    CHECK(other_ctrl[0x384u] == 0u);
    CHECK(tracker.calls == 1);
    CHECK(tracker.last_ws == popup_primary.data() + 0x398u);

    // Empty UIManager (nothing hovered / no active tooltip owner) invalidates 0 popups.
    std::vector<uint8_t> empty_uimgr(0x300u, 0u);
    CHECK(Phase4Services::collect_and_invalidate_item_popups_raw(
              empty_uimgr.data(), inv_tip_lay, destroy_ws_cb, &tracker) == 0u);

    // 4. Verify nm_tooltip_invalidate_hovered exported API contract.
    uint32_t out_cnt = 99u;
    CHECK(nm_tooltip_invalidate_hovered(&out_cnt) == NM_ERR_NOT_INITIALIZED);
    CHECK(out_cnt == 0u);
    CHECK(nm_tooltip_invalidate_hovered(nullptr) == NM_ERR_NOT_INITIALIZED);

    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    out_cnt = 99u;
    CHECK(nm_tooltip_invalidate_hovered(&out_cnt) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(out_cnt == 0u);
    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
namespace {
struct SeenMsg { HWND h; UINT msg; WPARAM w; SHORT ctrl; SHORT shift; SHORT alt; };
std::vector<SeenMsg> g_mod_seen;
LRESULT CALLBACK mod_record_proc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_KEYDOWN || m == WM_KEYUP || (m >= WM_MOUSEFIRST && m <= WM_MOUSELAST)) {
        g_mod_seen.push_back({h, m, w, GetKeyState(VK_CONTROL), GetKeyState(VK_SHIFT), GetKeyState(VK_MENU)});
    }
    return DefWindowProcW(h, m, w, l);
}
void mod_pump(HWND h) {
    MSG msg;
    while (PeekMessageW(&msg, h, 0, 0, PM_REMOVE)) DispatchMessageW(&msg);
}
} // namespace
#endif

int test_ctl_input_modifiers() {
    using namespace nativemods::overlay;
    // Pure helpers: sided/generic VKs, MK bits, key-state update that leaves other keys alone.
    CHECK(synthetic_modifier_bit(0x11u) == synthetic_modifier_bit(0xA2u) && synthetic_modifier_bit(0x11u) != 0u);
    CHECK(synthetic_modifier_bit(0xA3u) != synthetic_modifier_bit(0xA2u));
    CHECK(synthetic_modifier_bit(0x41u) == 0u);
    CHECK(synthetic_modifier_mk(0u) == 0u);
    CHECK(synthetic_modifier_mk(synthetic_modifier_bit(0x11u)) == 0x0008u);
    CHECK(synthetic_modifier_mk(synthetic_modifier_bit(0xA1u)) == 0x0004u);
    CHECK(synthetic_modifier_mk(synthetic_modifier_bit(0x12u)) == 0u);
    uint8_t ks[256] = {};
    ks[0x10] = 0x80u; ks[0xA0] = 0x80u;  // a real Shift held
    ks[0x11] = 0x01u;                    // toggle bit kept
    const uint32_t lc = synthetic_modifier_bit(0xA2u), rc = synthetic_modifier_bit(0xA3u);
    apply_synthetic_modifiers(ks, lc, lc);
    CHECK(ks[0xA2] == 0x80u && ks[0x11] == 0x81u && ks[0x10] == 0x80u && ks[0xA0] == 0x80u);
    apply_synthetic_modifiers(ks, rc, lc | rc);
    apply_synthetic_modifiers(ks, lc, rc);
    CHECK(ks[0xA2] == 0u && ks[0xA3] == 0x80u && ks[0x11] == 0x81u);  // right still down
    apply_synthetic_modifiers(ks, rc, 0u);
    CHECK(ks[0xA3] == 0u && ks[0x11] == 0x01u && ks[0x10] == 0x80u);

#if defined(_WIN32)
    // Through send_input and the overlay's subclass on a real (hidden) window of this thread.
    HINSTANCE self = GetModuleHandleW(nullptr);
    WNDCLASSW wc{};
    wc.lpfnWndProc = mod_record_proc;
    wc.hInstance = self;
    wc.lpszClassName = L"LeceCtlModifierTest";
    CHECK(RegisterClassW(&wc) != 0 || GetLastError() == ERROR_CLASS_ALREADY_EXISTS);
    HWND win = CreateWindowExW(0, wc.lpszClassName, L"", WS_OVERLAPPED, 0, 0, 64, 64, nullptr, nullptr, self, nullptr);
    CHECK(win != nullptr);
    struct Win {
        HWND h;
        ~Win() {
            OverlayRuntime::instance().detach_window();
            OverlayRuntime::instance().reset_for_tests();
            DestroyWindow(h);
            // A failed CHECK between a KeyDown and its KeyUp must not leave this thread with modifiers down.
            BYTE keys[256];
            if (GetKeyboardState(keys)) {
                for (int vk : {0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5}) keys[vk] &= 0x7Fu;
                SetKeyboardState(keys);
            }
        }
    } win_guard{win};
    auto& rt = OverlayRuntime::instance();
    rt.reset_for_tests();
    rt.attach_window(win);
    auto send = [&](InputSendKind k, uint32_t code, int32_t x = 0, int32_t y = 0, int32_t d = 0) {
        return rt.send_input(static_cast<uint32_t>(k), code, x, y, d);
    };
    mod_pump(win);
    g_mod_seen.clear();

    // Without a modifier nothing changes: plain click, no MK_CONTROL, Ctrl not down.
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 3u);
    for (const auto& s : g_mod_seen) CHECK((s.w & MK_CONTROL) == 0u && s.ctrl >= 0);
    g_mod_seen.clear();

    // Ctrl down, click, Ctrl up: the game thread sees Ctrl held at the click (GetKeyState) and MK_CONTROL.
    CHECK(send(InputSendKind::KeyDown, VK_CONTROL) == NM_OK);
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    CHECK(send(InputSendKind::KeyUp, VK_CONTROL) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 5u);
    CHECK(g_mod_seen[0].msg == WM_KEYDOWN && g_mod_seen[0].ctrl < 0);
    CHECK(g_mod_seen[2].msg == WM_LBUTTONDOWN && g_mod_seen[2].w == (MK_LBUTTON | MK_CONTROL) && g_mod_seen[2].ctrl < 0);
    CHECK(g_mod_seen[3].msg == WM_LBUTTONUP && g_mod_seen[3].w == MK_CONTROL && g_mod_seen[3].ctrl < 0);
    CHECK(g_mod_seen[4].msg == WM_KEYUP && g_mod_seen[4].ctrl >= 0);
    CHECK(GetKeyState(VK_CONTROL) >= 0);
    g_mod_seen.clear();

    // Shift with the right-hand VK: MK_SHIFT, generic Shift down; released by KeyUp of the same VK.
    CHECK(send(InputSendKind::KeyDown, VK_RSHIFT) == NM_OK);
    CHECK(send(InputSendKind::MouseDown, 2u, 5, 5) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 3u && g_mod_seen[2].msg == WM_RBUTTONDOWN);
    CHECK(g_mod_seen[2].w == (MK_RBUTTON | MK_SHIFT) && g_mod_seen[2].shift < 0 && g_mod_seen[2].ctrl >= 0);
    CHECK(send(InputSendKind::KeyUp, VK_RSHIFT) == NM_OK);
    CHECK(send(InputSendKind::MouseUp, 2u, 5, 5) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.back().msg == WM_RBUTTONUP && g_mod_seen.back().w == 0u && g_mod_seen.back().shift >= 0);
    CHECK(GetKeyState(VK_SHIFT) >= 0 && GetKeyState(VK_RSHIFT) >= 0);
    g_mod_seen.clear();

    // KeyPress of a modifier leaves it released.
    CHECK(send(InputSendKind::KeyPress, VK_CONTROL) == NM_OK);
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 5u && g_mod_seen[0].ctrl < 0 && g_mod_seen[1].ctrl >= 0);
    CHECK(g_mod_seen[3].msg == WM_LBUTTONDOWN && g_mod_seen[3].w == MK_LBUTTON);
    g_mod_seen.clear();

    // Alt: GetKeyState reports it; mouse messages have no Alt flag. Wheel with Ctrl: MK_CONTROL in the low word.
    CHECK(send(InputSendKind::KeyDown, VK_MENU) == NM_OK);
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    CHECK(send(InputSendKind::KeyUp, VK_MENU) == NM_OK);
    CHECK(send(InputSendKind::KeyDown, VK_CONTROL) == NM_OK);
    CHECK(send(InputSendKind::MouseWheel, 0u, 10, 10, 120) == NM_OK);
    CHECK(send(InputSendKind::KeyUp, VK_CONTROL) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 8u);
    CHECK(g_mod_seen[2].msg == WM_LBUTTONDOWN && g_mod_seen[2].alt < 0 && g_mod_seen[2].w == MK_LBUTTON);
    CHECK(g_mod_seen[4].msg == WM_KEYUP && g_mod_seen[4].alt >= 0);
    CHECK(g_mod_seen[6].msg == WM_MOUSEWHEEL && GET_KEYSTATE_WPARAM(g_mod_seen[6].w) == MK_CONTROL);
    CHECK(GET_WHEEL_DELTA_WPARAM(g_mod_seen[6].w) == 120 && g_mod_seen[6].ctrl < 0);
    g_mod_seen.clear();

    // A held modifier is re-applied before each mouse message, so a key-state resync in between (real Ctrl
    // released, focus change) does not turn the scripted Ctrl+click into a plain click.
    CHECK(send(InputSendKind::KeyDown, VK_CONTROL) == NM_OK);
    mod_pump(win);
    {
        BYTE keys[256];
        CHECK(GetKeyboardState(keys) != 0);
        keys[VK_CONTROL] &= 0x7Fu; keys[VK_LCONTROL] &= 0x7Fu;
        CHECK(SetKeyboardState(keys) != 0);
        CHECK(GetKeyState(VK_CONTROL) >= 0);
    }
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 4u && g_mod_seen[2].msg == WM_LBUTTONDOWN && g_mod_seen[2].ctrl < 0);
    g_mod_seen.clear();

    // Held modifiers end with the window: detach releases them in the thread's key state (Ctrl is still held
    // here), and input going to a replacement window starts clean.
    rt.detach_window();
    CHECK(GetKeyState(VK_CONTROL) >= 0 && GetKeyState(VK_LCONTROL) >= 0);
    // Not our subclass (detached, hwnd_ still set): modifiers are not tracked, input is as before.
    CHECK(send(InputSendKind::KeyDown, VK_CONTROL) == NM_OK);
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    CHECK(send(InputSendKind::KeyUp, VK_CONTROL) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 5u && g_mod_seen[2].msg == WM_LBUTTONDOWN && g_mod_seen[2].w == MK_LBUTTON);
    CHECK(g_mod_seen[2].ctrl >= 0);
    g_mod_seen.clear();
    rt.attach_window(win);
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    mod_pump(win);
    CHECK(g_mod_seen.size() == 3u && g_mod_seen[1].w == MK_LBUTTON);
    g_mod_seen.clear();
    CHECK(send(InputSendKind::KeyDown, VK_SHIFT) == NM_OK);
    mod_pump(win);
    HWND win2 = CreateWindowExW(0, wc.lpszClassName, L"", WS_OVERLAPPED, 0, 0, 64, 64, nullptr, nullptr, self, nullptr);
    CHECK(win2 != nullptr);
    struct Win2 { HWND h; ~Win2() { DestroyWindow(h); } } win2_guard{win2};
    CHECK(GetKeyState(VK_SHIFT) < 0);
    rt.attach_window(win2);
    CHECK(GetKeyState(VK_SHIFT) >= 0);  // released at the switch, before any new input
    g_mod_seen.clear();
    CHECK(send(InputSendKind::MouseClick, 1u, 10, 10) == NM_OK);
    mod_pump(win2);
    CHECK(g_mod_seen.size() == 3u && g_mod_seen[1].h == win2 && g_mod_seen[1].w == MK_LBUTTON);
    CHECK(g_mod_seen[1].shift >= 0);  // the old window's Shift was released before the new input

    // The window is destroyed with a modifier held: WM_NCDESTROY releases it in the thread's key state.
    CHECK(send(InputSendKind::KeyDown, VK_SHIFT) == NM_OK);
    mod_pump(win2);
    CHECK(GetKeyState(VK_SHIFT) < 0);
    DestroyWindow(win2);
    CHECK(GetKeyState(VK_SHIFT) >= 0);
#endif

    ++g_tests_passed;
    return 0;
}

// ui_mount_guard.hpp: what LECE checks before Control::Load into a game control (a clash makes the game delete every
// child of that control, which with InGameUI as the parent is the whole HUD).
int test_ui_mount_guard() {
    using nativemods::ui_split_root_ids;
    std::vector<std::wstring> ids;
    CHECK(ui_split_root_ids(L"nativemods_toasts_root", ids) && ids == std::vector<std::wstring>{L"nativemods_toasts_root"});
    CHECK(ui_split_root_ids(L"a\nb", ids) && ids == (std::vector<std::wstring>{L"a", L"b"}));
    // An empty id anywhere: unknown, nothing returned.
    CHECK(!ui_split_root_ids(L"", ids) && ids.empty());
    CHECK(!ui_split_root_ids(L"a\n", ids) && ids.empty());
    CHECK(!ui_split_root_ids(L"a\n\nb", ids) && ids.empty());

    ++g_tests_passed;
    std::printf("  [OK] ui mount guard (top-level ids)\n");
    return 0;
}

int test_overlay_dir_batch_registration_and_lifo() {
    namespace fs = std::filesystem;
    const fs::path tmp_root = fs::temp_directory_path() / "nativemods_shim_batch_overlay_test";
    std::error_code ec;
    fs::remove_all(tmp_root, ec);
    const fs::path dir_a = tmp_root / "a";
    const fs::path dir_b = tmp_root / "b";
    fs::create_directories(dir_a / "Data", ec);
    fs::create_directories(dir_a / "Metadata" / "Items", ec);
    fs::create_directories(dir_b / "Data", ec);
    fs::create_directories(dir_b / "Metadata" / "Items", ec);

    const std::vector<uint8_t> dat_a = {0x01, 0x02, 0x03};
    const std::vector<uint8_t> dat_only_a = {0xAA, 0xBB};
    const std::vector<uint8_t> dat_b = {0x09, 0x08};
    const std::string ot_a = "version 2\r\na\r\n";
    const std::string ot_b = "version 2\r\nb_longer_line\r\n";

    auto write_bin = [](const fs::path& p, const void* data, size_t len) {
        std::ofstream ofs(p, std::ios::binary);
        ofs.write(reinterpret_cast<const char*>(data), static_cast<std::streamsize>(len));
    };
    write_bin(dir_a / "Data" / "TestTable.datc64", dat_a.data(), dat_a.size());
    write_bin(dir_a / "Data" / "OnlyInA.datc64", dat_only_a.data(), dat_only_a.size());
    write_bin(dir_a / "Metadata" / "Items" / "TestItem.ot", ot_a.data(), ot_a.size());
    write_bin(dir_b / "Data" / "TestTable.datc64", dat_b.data(), dat_b.size());
    write_bin(dir_b / "Metadata" / "Items" / "TestItem.ot", ot_b.data(), ot_b.size());

    nativemods::OverlayAndChannels ov;
    std::vector<uint64_t> tokens;
    CHECK(ov.register_file_overlay_dirs({dir_a.string(), dir_b.string()}, &tokens) == NM_OK);
    CHECK(tokens.size() == 2u && tokens[0] != 0 && tokens[1] != 0);
    // Batch registration must publish a single index generation rather than rebuilding per dir.
    CHECK(ov.index_generation() == 1u);
    CHECK(ov.indexed_disk_file_count() == 5u);  // includes the two paths of dir_a that dir_b shadows

    size_t sz = 0;
    CHECK(ov.has_file_overlay("Data/TestTable.datc64", &sz) == NM_OK && sz == dat_b.size());
    CHECK(ov.has_file_overlay("Metadata/Items/TestItem.ot", &sz) == NM_OK && sz == 2u + ot_b.size() * 2u);
    CHECK(ov.has_file_overlay("Data/OnlyInA.datc64", &sz) == NM_OK && sz == dat_only_a.size());

    std::vector<uint8_t> resolved;
    CHECK(ov.resolve_file_overlay_owned("Data/TestTable.datc64", resolved));
    CHECK(resolved == dat_b);
    CHECK(ov.resolve_file_overlay_owned("Data/OnlyInA.datc64", resolved));
    CHECK(resolved == dat_only_a);

    // Unregistering dir_b falls back to dir_a's entries with accurate UTF-16LE served size.
    CHECK(ov.unregister_file_overlay_dir(tokens[1]) == NM_OK);
    CHECK(ov.has_file_overlay("Data/TestTable.datc64", &sz) == NM_OK && sz == dat_a.size());
    CHECK(ov.has_file_overlay("Metadata/Items/TestItem.ot", &sz) == NM_OK && sz == 2u + ot_a.size() * 2u);
    CHECK(ov.resolve_file_overlay_owned("Data/TestTable.datc64", resolved));
    CHECK(resolved == dat_a);

    // Empty batch and all-empty entries do not publish a new generation; mixed entries keep token alignment.
    const uint64_t gen_before_empty = ov.index_generation();
    CHECK(ov.register_file_overlay_dirs({}, &tokens) == NM_OK);
    CHECK(tokens.empty());
    CHECK(ov.index_generation() == gen_before_empty);

    CHECK(ov.register_file_overlay_dirs({"", ""}, &tokens) == NM_OK);
    CHECK(tokens.size() == 2u && tokens[0] == 0u && tokens[1] == 0u);
    CHECK(ov.index_generation() == gen_before_empty);

    CHECK(ov.register_file_overlay_dirs({"", dir_b.string(), ""}, &tokens) == NM_OK);
    CHECK(tokens.size() == 3u && tokens[0] == 0u && tokens[1] != 0u && tokens[2] == 0u);
    CHECK(ov.index_generation() == gen_before_empty + 1u);
    CHECK(ov.has_file_overlay("Data/TestTable.datc64", &sz) == NM_OK && sz == dat_b.size());

    // Null out_tokens is accepted cleanly.
    CHECK(ov.register_file_overlay_dirs({dir_a.string()}, nullptr) == NM_OK);
    CHECK(ov.has_file_overlay("Data/TestTable.datc64", &sz) == NM_OK && sz == dat_a.size());

    ov.clear();
    constexpr char area_path[] = "Data/WorldAreas.datc64";
    write_bin(dir_a / area_path, dat_a.data(), dat_a.size());
    write_bin(dir_b / area_path, dat_b.data(), dat_b.size());
    CHECK(ov.register_startup_file_overlay_dirs({dir_a.string(), dir_b.string()}, &tokens) == NM_OK);
    CHECK(ov.has_file_overlay(area_path, &sz) == NM_OK && sz == dat_b.size());
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_b);
    for (bool remove : {false, true}) {
        if (remove) fs::remove(dir_b / area_path);
        else fs::resize_file(dir_b / area_path, 1);
        ov.invalidate_disk_path(area_path);
        CHECK(ov.has_file_overlay(area_path, &sz) == NM_OK && sz == dat_b.size());
        CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_b);
        uint64_t copied = 0;
        uint8_t byte = 0;
        CHECK(ov.read_disk_overlay_range(area_path, 1, 1, &byte, &copied) && copied == 1 && byte == dat_b[1]);
        copied = 0;
        byte = 0;
        CHECK(ov.read_disk_overlay_range(area_path, dat_b.size(), 1, &byte, &copied) && copied == 0);
        uint64_t ignored = 99;
        CHECK(ov.read_disk_overlay_range(area_path, 0, 0, nullptr, &ignored) && ignored == 0);
    }
    uint64_t late_token = 0;
    CHECK(ov.register_file_overlay_dir(dir_a.string().c_str(), &late_token) == NM_OK);
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_a);
    CHECK(ov.unregister_file_overlay_dir(late_token) == NM_OK);
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_b);
    // Range reads slice the same frozen bytes without reopening the removed file.
    uint64_t copied_area = 0;
    uint8_t area_byte = 0;
    CHECK(ov.read_disk_overlay_range(area_path, 1, 1, &area_byte, &copied_area) && copied_area == 1 && area_byte == dat_b[1]);
    uint64_t past_end = 0;
    CHECK(ov.read_disk_overlay_range(area_path, 1, 99, &area_byte, &past_end) && past_end == 1);
    uint8_t* abi_bytes = nullptr;
    CHECK(ov.resolve_file_overlay(area_path, &abi_bytes, &sz) == NM_OK && sz == dat_b.size());
    CHECK(std::memcmp(abi_bytes, dat_b.data(), sz) == 0);
    CHECK(ov.free_file_overlay_buffer(abi_bytes) == NM_OK);
    // Unregistering the startup winner stops serving its frozen table; the remaining startup directory decides.
    CHECK(tokens.size() == 2u);
    CHECK(ov.unregister_file_overlay_dir(tokens[1]) == NM_OK);
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_a);
    CHECK(ov.read_disk_overlay_range(area_path, 1, 1, &area_byte, &copied_area) && copied_area == 1 && area_byte == dat_a[1]);
    CHECK(ov.unregister_file_overlay_dir(tokens[0]) == NM_OK);
    CHECK(!ov.resolve_file_overlay_owned(area_path, resolved));
    ov.clear();
    constexpr size_t limit = 64u << 20;
    fs::resize_file(dir_a / area_path, limit + 1);
    CHECK(ov.register_startup_file_overlay_dirs({dir_a.string()}, &tokens) == NM_OK);
    CHECK(ov.has_file_overlay(area_path, &sz) != NM_OK);
    CHECK(!ov.resolve_file_overlay_owned(area_path, resolved));
    ov.clear();
    fs::resize_file(dir_a / area_path, limit);
    write_bin(dir_b / area_path, dat_b.data(), dat_b.size());
    std::vector<std::string> roots(4, dir_a.string());
    roots.push_back(dir_b.string());
    CHECK(ov.register_startup_file_overlay_dirs(roots, &tokens) == NM_OK);
    // The budget is charged from highest to lowest priority: the last root wins and the lowest copy is dropped.
    CHECK(tokens.size() == roots.size() && tokens.back() != 0);
    CHECK(ov.has_file_overlay(area_path, &sz) == NM_OK && sz == dat_b.size());
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_b);
    CHECK(ov.unregister_file_overlay_dir(tokens.back()) == NM_OK);
    CHECK(ov.has_file_overlay(area_path, &sz) == NM_OK && sz == limit);
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved.size() == limit);
    ov.clear();
    write_bin(dir_a / area_path, dat_a.data(), dat_a.size());
    fs::remove(dir_b / area_path);
    // A root registered twice: the later registration owns the frozen table.
    CHECK(ov.register_startup_file_overlay_dirs({dir_a.string(), dir_a.string()}, &tokens) == NM_OK);
    CHECK(tokens.size() == 2u);
    fs::remove(dir_a / area_path);
    CHECK(ov.unregister_file_overlay_dir(tokens[0]) == NM_OK);
    CHECK(ov.resolve_file_overlay_owned(area_path, resolved) && resolved == dat_a);
    CHECK(ov.unregister_file_overlay_dir(tokens[1]) == NM_OK);
    CHECK(!ov.resolve_file_overlay_owned(area_path, resolved));
    ov.clear();
#if defined(_WIN32)
    // A table that cannot be read at startup is not served this session, even once it is readable.
    write_bin(dir_a / area_path, dat_a.data(), dat_a.size());
    HANDLE exclusive = CreateFileW((dir_a / area_path).c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    CHECK(exclusive != INVALID_HANDLE_VALUE);
    CHECK(ov.register_startup_file_overlay_dirs({dir_a.string()}, &tokens) == NM_OK);
    CloseHandle(exclusive);
    ov.invalidate_disk_path(area_path);
    CHECK(ov.register_file_overlay_dir(dir_b.string().c_str(), &late_token) == NM_OK);
    CHECK(!ov.resolve_file_overlay_owned(area_path, resolved));
    ov.clear();
#else
    if (geteuid() != 0) { // root reads the file whatever its permissions
        write_bin(dir_a / area_path, dat_a.data(), dat_a.size());
        fs::permissions(dir_a / area_path, fs::perms::none);
        CHECK(ov.register_startup_file_overlay_dirs({dir_a.string()}, &tokens) == NM_OK);
        fs::permissions(dir_a / area_path, fs::perms::owner_read | fs::perms::owner_write);
        ov.invalidate_disk_path(area_path);
        CHECK(ov.register_file_overlay_dir(dir_b.string().c_str(), &late_token) == NM_OK);
        CHECK(!ov.resolve_file_overlay_owned(area_path, resolved));
        ov.clear();
    }
#endif
    fs::remove_all(tmp_root, ec);

    ++g_tests_passed;
    std::printf("  [OK] batch startup overlay directory registration & LIFO precedence\n");
    return 0;
}

int test_startup_overlay_readiness_barrier() {
    using nativemods::LiveEngineHooks;
    LiveEngineHooks live;
    CHECK(LiveEngineHooks::are_startup_overlays_ready());

    live.begin_startup_overlay_registration();
    CHECK(!LiveEngineHooks::are_startup_overlays_ready());

    constexpr int kWaiters = 3;
    std::atomic<int> waiters_entered{0};
    std::atomic<int> waiters_done{0};
    std::vector<std::thread> waiters;
    waiters.reserve(kWaiters);
    for (int i = 0; i < kWaiters; ++i) {
        waiters.emplace_back([&]() {
            waiters_entered.fetch_add(1, std::memory_order_release);
            LiveEngineHooks::wait_for_startup_overlays();
            waiters_done.fetch_add(1, std::memory_order_release);
        });
    }

    while (waiters_entered.load(std::memory_order_acquire) < kWaiters) {
        std::this_thread::yield();
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(20));
    CHECK(waiters_done.load(std::memory_order_acquire) == 0);

    // Destroying an unrelated LiveEngineHooks instance must not prematurely open the barrier.
    {
        LiveEngineHooks unrelated;
    }
    CHECK(!LiveEngineHooks::are_startup_overlays_ready());
    CHECK(waiters_done.load(std::memory_order_acquire) == 0);

    live.finish_startup_overlay_registration();
    for (auto& t : waiters) {
        t.join();
    }
    CHECK(waiters_done.load(std::memory_order_acquire) == kWaiters);
    CHECK(LiveEngineHooks::are_startup_overlays_ready());

    // Reset must always release the barrier so teardown cannot leave any waiter stalled.
    live.begin_startup_overlay_registration();
    CHECK(!LiveEngineHooks::are_startup_overlays_ready());
    live.reset(nullptr);
    CHECK(LiveEngineHooks::are_startup_overlays_ready());

    // Destroying the active LiveEngineHooks instance must also release the barrier.
    {
        LiveEngineHooks scoped_live;
        scoped_live.begin_startup_overlay_registration();
        CHECK(!LiveEngineHooks::are_startup_overlays_ready());
    }
    CHECK(LiveEngineHooks::are_startup_overlays_ready());

    ++g_tests_passed;
    std::printf("  [OK] startup overlay readiness barrier\n");
    return 0;
}

namespace audio_volume_test {
float g_volume = 1.0f;
float g_final = 1.0f;
int32_t g_volume_rc = 0;
int g_vca = 0;
int g_master_vca = 0;
float g_master = 1.0f;
int g_lookups = 0;
int32_t g_master_rc = 0;
void* g_update_self = nullptr;
int32_t g_update_rc = 0;
int g_thunk_calls = 0;
void** g_thunk_slot = nullptr;
#if defined(_WIN32)
HANDLE g_sfx_entered = nullptr;
HANDLE g_sfx_resume = nullptr;
nm_status_t g_host_info_status = NM_OK;
int g_master_reads = 0;
#endif

int32_t NM_CALL fake_get_vca(void* /*system*/, const char* path, void** out_vca) {
    ++g_lookups;
    if (std::strcmp(path, "vca:/Master") == 0) {
        *out_vca = &g_master_vca;
        return 0;
    }
    if (std::strcmp(path, "vca:/SoundEffect") != 0) return 74;
    *out_vca = &g_vca;
    return 0;
}
int32_t NM_CALL fake_vca_get_volume(void* vca, float* out_volume, float* out_final) {
    if (vca == &g_master_vca) {
#if defined(_WIN32)
        ++g_master_reads;
#endif
        *out_volume = *out_final = g_master;
        return g_master_rc;
    }
    if (vca != &g_vca) return 30;
#if defined(_WIN32)
    if (g_sfx_entered) {
        SetEvent(g_sfx_entered);
        WaitForSingleObject(g_sfx_resume, 5000);
        nm_host_info_t info{};
        g_host_info_status = nm_get_host_info(&info);
    }
#endif
    *out_volume = g_volume;
    *out_final = g_final;
    return g_volume_rc;
}
int32_t NM_CALL fake_studio_update(void* self) {
    g_update_self = self;
    return g_update_rc;
}
void* g_chained_next = nullptr;
int g_chained_calls = 0;
// Another mod's hook installed on top of ours: it calls what it found in the slot (our wrapper).
int32_t NM_CALL fake_other_hook(void* self) {
    ++g_chained_calls;
    return reinterpret_cast<int32_t(NM_CALL*)(void*)>(g_chained_next)(self);
}
// Stands in for the delay-load thunk: binds the slot to the export, then calls it.
int32_t NM_CALL fake_thunk(void* self) {
    ++g_thunk_calls;
    auto* const bound = reinterpret_cast<void*>(&fake_studio_update);
    std::atomic_ref<void*>(*g_thunk_slot).store(bound);
    nativemods::LiveAudioManager::set_studio_api_for_tests(fake_get_vca, fake_vca_get_volume, bound);
    return fake_studio_update(self);
}
} // namespace audio_volume_test

// Mod sounds follow the game's sound-effect volume: the exe's delay-load import of Studio::System::update is
// wrapped, and after each update the wrapper reads both sliders on the game's thread.
int test_audio_follows_game_volume() {
    using nativemods::LiveAudioManager;
    namespace t = audio_volume_test;
    auto read = [](void* studio, const char* path, void** cache, float* out) {
        return LiveAudioManager::read_vca_slider(studio, path, cache, t::fake_get_vca, t::fake_vca_get_volume, out);
    };
    int studio = 0;
    void* cache = nullptr;
    float v = -1.0f;

    t::g_volume = 0.07f;
    CHECK(read(&studio, "vca:/SoundEffect", &cache, &v) && v == 0.07f && cache == &t::g_vca && t::g_lookups == 1);
    t::g_volume = 0.5f;
    CHECK(read(&studio, "vca:/SoundEffect", &cache, &v) && v == 0.5f && t::g_lookups == 1); // cached VCA
    int stale = 0;
    cache = &stale; // a handle that no longer works is looked up again
    CHECK(read(&studio, "vca:/SoundEffect", &cache, &v) && v == 0.5f && cache == &t::g_vca && t::g_lookups == 2);
    v = -1.0f;
    void* other = nullptr;
    CHECK(!read(&studio, "vca:/Nope", &other, &v) && v == -1.0f);
    CHECK(!read(nullptr, "vca:/SoundEffect", &cache, &v));
    CHECK(!read(&studio, "vca:/SoundEffect", nullptr, &v));
    CHECK(!read(&studio, "vca:/SoundEffect", &cache, nullptr));
    CHECK(!LiveAudioManager::read_vca_slider(&studio, "vca:/SoundEffect", &cache, nullptr, t::fake_vca_get_volume, &v));
    t::g_volume_rc = 30;
    CHECK(!read(&studio, "vca:/SoundEffect", &cache, &v) && v == -1.0f);
    t::g_volume_rc = 0;
    t::g_volume = std::nanf("");
    CHECK(!read(&studio, "vca:/SoundEffect", &cache, &v) && v == -1.0f);
    t::g_volume = 1.5f;
    CHECK(read(&studio, "vca:/SoundEffect", &cache, &v) && v == 1.0f);
    t::g_volume = -0.2f;
    CHECK(read(&studio, "vca:/SoundEffect", &cache, &v) && v == 0.0f);

    CHECK(!LiveAudioManager::game_volume_changed(std::nanf(""), 1.0f)); // never read: keep full volume
    CHECK(LiveAudioManager::game_volume_changed(0.07f, 1.0f));
    CHECK(!LiveAudioManager::game_volume_changed(0.07f, 0.07f));
    CHECK(LiveAudioManager::game_volume_changed(0.0f, 0.07f));
    CHECK(!LiveAudioManager::game_volume_change_worth_logging(1.0f, 0.98f));
    CHECK(LiveAudioManager::game_volume_change_worth_logging(1.0f, 0.9f));
    CHECK(!LiveAudioManager::game_volume_change_worth_logging(0.5f, 0.53f));
    CHECK(LiveAudioManager::game_volume_change_worth_logging(0.02f, 0.0f));
    CHECK(LiveAudioManager::game_volume_change_worth_logging(0.97f, 1.0f));
    CHECK(!LiveAudioManager::game_volume_change_worth_logging(0.0f, 0.0f));

#if defined(_WIN32)
    // A synthetic image: a VA-based fmodstudio descriptor (left alone), an RVA-based one with an ordinal entry,
    // getVCA and update, and a descriptor for another DLL that also names update.
    constexpr char kUpdate[] = "?update@System@Studio@FMOD@@QEAA?AW4FMOD_RESULT@@XZ";
    alignas(4096) static uint8_t img[0x1000]; // its own page: the read-only case below protects it
    std::memset(img, 0, sizeof(img));
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(img);
    dos->e_magic = IMAGE_DOS_SIGNATURE;
    dos->e_lfanew = 0x40;
    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(img + 0x40);
    nt->Signature = IMAGE_NT_SIGNATURE;
    nt->FileHeader.SizeOfOptionalHeader = sizeof(IMAGE_OPTIONAL_HEADER64);
    nt->OptionalHeader.Magic = IMAGE_NT_OPTIONAL_HDR64_MAGIC;
    nt->OptionalHeader.SizeOfImage = sizeof(img);
    nt->OptionalHeader.NumberOfRvaAndSizes = IMAGE_NUMBEROF_DIRECTORY_ENTRIES;
    auto name_at = [&](uint32_t rva, const char* s) { std::memcpy(img + rva + 2, s, std::strlen(s) + 1); return rva; };
    auto dll_at = [&](uint32_t rva, const char* s) { std::memcpy(img + rva, s, std::strlen(s) + 1); return rva; };
    auto* d = reinterpret_cast<IMAGE_DELAYLOAD_DESCRIPTOR*>(img + 0x200);
    d[0].Attributes.AllAttributes = 0;
    d[0].DllNameRVA = dll_at(0x500, "fmodstudio.dll");
    d[0].ImportNameTableRVA = 0x340;
    d[0].ImportAddressTableRVA = 0x3c0;
    d[1].Attributes.AllAttributes = 1;
    d[1].DllNameRVA = dll_at(0x520, "FMODSTUDIO.DLL");
    d[1].ImportNameTableRVA = 0x300;
    d[1].ImportAddressTableRVA = 0x380;
    d[2].Attributes.AllAttributes = 1;
    d[2].DllNameRVA = dll_at(0x540, "other.dll");
    d[2].ImportNameTableRVA = 0x360;
    d[2].ImportAddressTableRVA = 0x3e0;
    const IMAGE_DATA_DIRECTORY delay_dir{0x200, 4 * sizeof(IMAGE_DELAYLOAD_DESCRIPTOR)};
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = delay_dir;
    auto* int1 = reinterpret_cast<uint64_t*>(img + 0x300);
    int1[0] = IMAGE_ORDINAL_FLAG64 | 3u;
    int1[1] = name_at(0x400, "?getVCA@System@Studio@FMOD@@QEBA?AW4FMOD_RESULT@@PEBDPEAPEAVVCA@23@@Z");
    int1[2] = name_at(0x480, kUpdate);
    reinterpret_cast<uint64_t*>(img + 0x340)[0] = int1[2];
    reinterpret_cast<uint64_t*>(img + 0x360)[0] = int1[2];
    void** slots = reinterpret_cast<void**>(img + 0x380);
    int a = 0, b = 0;
    void* const bound = reinterpret_cast<void*>(&t::fake_studio_update);
    slots[0] = &a;
    slots[1] = &b;
    slots[2] = bound;
    void** va_slot = reinterpret_cast<void**>(img + 0x3c0);
    void** other_slot = reinterpret_cast<void**>(img + 0x3e0);
    *va_slot = bound;
    *other_slot = bound;
    LiveAudioManager::reset_game_studio_capture_for_tests();
    LiveAudioManager::set_studio_api_for_tests(t::fake_get_vca, t::fake_vca_get_volume, bound);
    LiveAudioManager::prepare_game_studio_capture(img);

    const LONG nt_offset = dos->e_lfanew;
    dos->e_lfanew = nt_offset + 1;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    dos->e_lfanew = nt_offset;

    // Tables that leave the image are not read.
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = {0x200, 0x1000};
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = {0x200, 3 * sizeof(*d)};
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = {0x200, delay_dir.Size - 1};
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = delay_dir;
    auto* truncated_names = reinterpret_cast<uint64_t*>(img + sizeof(img) - sizeof(uint64_t));
    truncated_names[0] = int1[2];
    d[1].ImportNameTableRVA = sizeof(img) - sizeof(uint64_t);
    d[1].ImportAddressTableRVA = 0x390;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    CHECK(slots[2] == bound);
    d[1].ImportAddressTableRVA = 0x380;
    d[1].ImportNameTableRVA = 0x300;
    d[1].DllNameRVA = 0x2000;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    d[1].DllNameRVA = 0x520;
    d[1].ImportNameTableRVA = 0xffc;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    d[1].ImportNameTableRVA = 0x300;
    CHECK(slots[2] == bound);

    // Missing or misaligned tables and an unbound null target must leave the image alone.
    for (DWORD rva : {0u, 0x381u}) {
        d[1].ImportAddressTableRVA = rva;
        CHECK(!LiveAudioManager::capture_game_studio_system(img));
        CHECK(slots[2] == bound);
    }
    d[1].ImportAddressTableRVA = 0x380;
    slots[2] = nullptr;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    CHECK(slots[2] == nullptr);
    slots[2] = bound;

    d[2].DllNameRVA = 0x500;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    CHECK(slots[2] == bound && *other_slot == bound);
    // A second fmodstudio descriptor with a broken table, and a nameless descriptor that is not all zero.
    d[2].ImportAddressTableRVA = 0;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    d[2].ImportAddressTableRVA = 0x3e0;
    d[2].DllNameRVA = 0x540;
    d[3].ImportAddressTableRVA = 0x3e0;
    CHECK(!LiveAudioManager::capture_game_studio_system(img));
    d[3].ImportAddressTableRVA = 0;
    CHECK(slots[2] == bound && *other_slot == bound);

    CHECK(!LiveAudioManager::capture_game_studio_system(nullptr));
    // Someone else's hook already in the slot is left alone: only FMOD's own update is wrapped.
    void* const prior_hook = reinterpret_cast<void*>(&t::fake_other_hook);
    t::g_chained_next = bound;
    slots[2] = prior_hook;
    CHECK(LiveAudioManager::capture_game_studio_system(img) && slots[2] == prior_hook);
    int game_studio = 0;
    auto update = [&](void* self) { return reinterpret_cast<int32_t(NM_CALL*)(void*)>(slots[2])(self); };
    CHECK(update(&game_studio) == 0 && t::g_chained_calls == 1 && t::g_update_self == &game_studio);
    CHECK(std::isnan(LiveAudioManager::game_sfx_volume()));
    LiveAudioManager::stop_game_studio_capture();
    CHECK(slots[2] == prior_hook);
    t::g_chained_calls = 0;

    // A slot already bound to the export also works.
    slots[2] = bound;
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(slots[0] == &a && slots[1] == &b);
    CHECK(slots[2] != bound && slots[2] != nullptr);
    CHECK(*va_slot == bound && *other_slot == bound);
    void* const wrapper = slots[2];
    CHECK(LiveAudioManager::capture_game_studio_system(img, 0, 0) && slots[2] == wrapper); // the old overload
    CHECK(LiveAudioManager::capture_game_studio_system(img)); // already wrapped: nothing changes
    CHECK(slots[2] == wrapper);
    CHECK(std::isnan(LiveAudioManager::game_sfx_volume()));

    // Master unreadable from the start: SoundEffect alone can mute and lift the mute.
    t::g_master_rc = 30;
    t::g_volume = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_volume = 0.5f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    t::g_master_rc = 0;

    // The game calls through the slot: the wrapper forwards, then reads the volume on the game's thread.
    t::g_volume = 0.07f;
    CHECK(update(&game_studio) == 0);
    CHECK(t::g_update_self == &game_studio);
    CHECK(LiveAudioManager::game_studio_system() == &game_studio);
    CHECK(LiveAudioManager::game_sfx_volume() == 0.07f);
    t::g_volume = 0.5f;
    t::g_update_rc = 7; // a failed update: nothing read
    CHECK(update(&game_studio) == 7);
    CHECK(LiveAudioManager::game_sfx_volume() == 0.07f);
    t::g_update_rc = 0;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    // The final gain may be stale while the sound-effect bus has no active voices.
    t::g_final = 1.0f;
    t::g_master = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_master = 0.25f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.125f);
    t::g_master = std::nanf("");
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.125f);
    t::g_master = 1.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    t::g_volume_rc = 30; // a failed read keeps the last value
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    t::g_master = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_master = 1.0f;
    t::g_volume_rc = 0;
    t::g_volume = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_volume = 0.25f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.25f);
    t::g_volume = 0.5f;

    // A recovered SoundEffect slider can mute on the first update that can read it.
    t::g_volume_rc = 30;
    for (int i = 0; i < 4; ++i) {
        CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.25f);
    }
    t::g_volume_rc = 0;
    t::g_volume = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_volume = 0.5f;

    // A mute taken from one slider lifts when that slider is audible again, even if the other stays unreadable.
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    t::g_master_rc = 30;
    t::g_volume = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_volume = 0.75f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.75f);
    // The mute came from a full sample, then Master became unreadable.
    t::g_master_rc = 0;
    t::g_volume = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_master_rc = 30;
    t::g_volume = 0.5f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    t::g_master_rc = 0;
    // The roles swapped: Master mutes and lifts while SoundEffect is unreadable.
    t::g_volume_rc = 30;
    t::g_master = 0.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.0f);
    t::g_master = 0.5f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.25f);
    t::g_volume_rc = 0;
    t::g_master = 1.0f;
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);

    // Both delayed binding and displacement recover without a PassA tick.
    auto wait_for_slot = [&](void* expected) {
        for (int i = 0; i < 250; ++i) {
            if (std::atomic_ref<void*>(slots[2]).load() == expected) return true;
            Sleep(10);
        }
        return false;
    };
    slots[2] = bound;
    CHECK(LiveAudioManager::start_game_studio_capture_monitor());
    CHECK(wait_for_slot(wrapper));
    LiveAudioManager::stop_game_studio_capture();

    // Another hook chains onto the wrapper; capturing again leaves it alone instead of forwarding to it.
    t::g_chained_next = wrapper;
    slots[2] = reinterpret_cast<void*>(&t::fake_other_hook);
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(slots[2] == reinterpret_cast<void*>(&t::fake_other_hook));
    t::g_update_self = nullptr;
    CHECK(update(&game_studio) == 0);
    CHECK(t::g_chained_calls == 1 && t::g_update_self == &game_studio);
    LiveAudioManager::stop_game_studio_capture();
    CHECK(slots[2] == reinterpret_cast<void*>(&t::fake_other_hook));
    const int lookups = t::g_lookups;
    CHECK(update(&game_studio) == 0 && t::g_chained_calls == 2);
    CHECK(t::g_lookups == lookups && std::isnan(LiveAudioManager::game_sfx_volume()));

    // Each scenario below reads only the log written after its own mark.
    auto log_mark = [] {
        std::string log(1 << 20, '\0');
        uint64_t next_seq = 0;
        nativemods::logger_read_since(0, log.data(), log.size(), &next_seq);
        return next_seq;
    };
    auto logged = [](uint64_t since, const char* text) {
        for (int i = 0; i < 250; ++i) {
            std::string log(1 << 20, '\0');
            uint64_t next_seq = 0;
            log.resize(nativemods::logger_read_since(since, log.data(), log.size(), &next_seq));
            if (log.find(text) != std::string::npos) return true;
            Sleep(10);
        }
        return false;
    };

    // Let the game resolve its thunk before the verifier wraps the known export.
    LiveAudioManager::reset_game_studio_capture_for_tests();
    uint64_t mark = log_mark();
    LiveAudioManager::set_studio_api_for_tests(t::fake_get_vca, t::fake_vca_get_volume);
    slots[2] = reinterpret_cast<void*>(&t::fake_thunk);
    t::g_thunk_slot = &slots[2];
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(LiveAudioManager::start_game_studio_capture_monitor());
    CHECK(std::atomic_ref<void*>(slots[2]).load() == reinterpret_cast<void*>(&t::fake_thunk));
    CHECK(t::fake_thunk(&game_studio) == 0);
    CHECK(wait_for_slot(wrapper));
    t::g_update_self = nullptr;
    CHECK(update(&game_studio) == 0);
    CHECK(t::g_thunk_calls == 1 && t::g_update_self == &game_studio && slots[2] == wrapper);
    t::g_update_self = nullptr;
    CHECK(update(&game_studio) == 0);
    CHECK(t::g_thunk_calls == 1 && t::g_update_self == &game_studio);
    CHECK(LiveAudioManager::game_sfx_volume() == 0.5f);
    CHECK(logged(mark, "[AUDIO] Captured both game volume sliders")); // from the monitor: no frame tick runs here
    t::g_volume_rc = 30; // the getter fails once the session has stopped: no fresh lookup may start
    t::g_sfx_entered = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    t::g_sfx_resume = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    CHECK(t::g_sfx_entered && t::g_sfx_resume);
    const int master_reads = t::g_master_reads;
    int32_t update_result = -1;
    std::thread in_flight([&] { update_result = reinterpret_cast<int32_t(NM_CALL*)(void*)>(wrapper)(&game_studio); });
    const bool sampling = WaitForSingleObject(t::g_sfx_entered, 5000) == WAIT_OBJECT_0;
    const int lookups_in_flight = t::g_lookups;
    HANDLE stopped = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    nm_status_t shutdown_status = NM_ERR_NOT_INITIALIZED;
    std::thread stop([&] {
        shutdown_status = nm_shutdown();
        SetEvent(stopped);
    });
    const bool stopped_before_getter = WaitForSingleObject(stopped, 3000) == WAIT_OBJECT_0;
    SetEvent(t::g_sfx_resume);
    in_flight.join();
    stop.join();
    CloseHandle(stopped);
    CloseHandle(t::g_sfx_entered);
    CloseHandle(t::g_sfx_resume);
    t::g_sfx_entered = t::g_sfx_resume = nullptr;
    t::g_volume_rc = 0;
    CHECK(sampling && stopped_before_getter && shutdown_status == NM_OK);
    CHECK(t::g_lookups == lookups_in_flight);
    CHECK(t::g_host_info_status == NM_ERR_NOT_INITIALIZED);
    CHECK(update_result == 0 && t::g_master_reads == master_reads);
    CHECK(std::isnan(LiveAudioManager::game_sfx_volume()));
    CHECK(slots[2] == bound);
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(update(&game_studio) == 0 && LiveAudioManager::game_sfx_volume() == 0.5f);
    LiveAudioManager::stop_game_studio_capture();

    // A read-only import page is left alone and reported, not treated as a pending capture.
    DWORD writable_protect = 0;
    mark = log_mark();
    CHECK(slots[2] == bound && VirtualProtect(img, sizeof(img), PAGE_READONLY, &writable_protect));
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(LiveAudioManager::start_game_studio_capture_monitor());
    const bool reported = logged(mark, "[AUDIO] The game's Studio update import is read-only");
    // Monitor passes are run by hand from here on: the forty that raise a warning would take ten seconds.
    auto count = [](uint64_t since, const char* text) {
        std::string log(1 << 20, '\0');
        uint64_t next_seq = 0;
        log.resize(nativemods::logger_read_since(since, log.data(), log.size(), &next_seq));
        int n = 0;
        for (size_t at = log.find(text); at != std::string::npos; at = log.find(text, at + 1)) ++n;
        return n;
    };
    auto check_passes = [](int n) {
        while (n-- > 0) LiveAudioManager::run_capture_check_for_tests();
    };
    check_passes(45);
    const int read_only_reports = count(mark, "[AUDIO] The game's Studio update import is read-only");
    const int read_only_unconfirmed = count(mark, "[AUDIO] Cannot confirm game volume capture");
    CHECK(VirtualProtect(img, sizeof(img), writable_protect, &writable_protect));
    // Once writable the import is wrapped, and a wrapper that nothing calls is reported like any other.
    check_passes(45);
    const int rewrapped_unconfirmed = count(mark, "[AUDIO] Cannot confirm game volume capture");
    LiveAudioManager::stop_game_studio_capture();
    CHECK(reported && slots[2] == bound && read_only_reports == 1 && read_only_unconfirmed == 0 &&
          rewrapped_unconfirmed == 1);

    // A wrapped import that no update goes through is reported once, and so is the recovery.
    mark = log_mark();
    CHECK(LiveAudioManager::capture_game_studio_system(img) && slots[2] == wrapper);
    CHECK(LiveAudioManager::start_game_studio_capture_monitor());
    check_passes(45);
    CHECK(count(mark, "[AUDIO] Cannot confirm game volume capture") == 1);
    CHECK(count(mark, "[AUDIO] Captured both game volume sliders") == 0);
    CHECK(update(&game_studio) == 0);
    check_passes(3);
    CHECK(count(mark, "[AUDIO] Captured both game volume sliders") == 1);
    LiveAudioManager::stop_game_studio_capture();

    // Another hook that stays in the slot is named as the reason.
    mark = log_mark();
    t::g_chained_next = bound;
    slots[2] = prior_hook;
    CHECK(LiveAudioManager::capture_game_studio_system(img));
    CHECK(LiveAudioManager::start_game_studio_capture_monitor());
    check_passes(45);
    CHECK(count(mark, "[AUDIO] The game's Studio update import is not bound to FMOD Studio") == 1);
    CHECK(count(mark, "[AUDIO] Cannot confirm game volume capture") == 0);
    LiveAudioManager::stop_game_studio_capture();
    CHECK(slots[2] == prior_hook);
    slots[2] = bound;

    // No delay-import directory: nothing to wrap.
    nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT] = {0, 0};
    CHECK(!LiveAudioManager::capture_game_studio_system(img));

    LiveAudioManager::reset_game_studio_capture_for_tests();
#endif
    ++g_tests_passed;
    std::printf("  [OK] mod sounds follow the game's volume\n");
    return 0;
}

namespace nativemods { LiveAudioManager& shim_audio_for_tests(); }

#if defined(_WIN32)

// Child mode of test_exit_with_audio_lock_held: exits while another thread holds the audio lock.
int exit_with_audio_lock_held() {
    HANDLE held = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::thread([held] {
        nativemods::shim_audio_for_tests().mutex_for_tests().lock();
        SetEvent(held);
        Sleep(INFINITE);
    }).detach();
    WaitForSingleObject(held, INFINITE);
    std::exit(23);
}

// Process exit must not run the shim's teardown: a thread that will never run again may hold its locks.
int test_exit_with_audio_lock_held() {
    wchar_t exe[MAX_PATH];
    CHECK(GetModuleFileNameW(nullptr, exe, MAX_PATH) > 0);
    std::wstring cmd = L"\"" + std::wstring(exe) + L"\" --exit-with-audio-lock";
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    CHECK(CreateProcessW(exe, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi));
    const bool exited = WaitForSingleObject(pi.hProcess, 20000) == WAIT_OBJECT_0;
    if (!exited) TerminateProcess(pi.hProcess, 1);
    DWORD code = 0;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    CHECK(exited && code == 23);
    ++g_tests_passed;
    std::printf("  [OK] process exit with the audio lock held\n");
    return 0;
}

// Opt in on a D3D12-capable desktop with nativemods_shim_tests.exe --dx12-restart.
int test_dx12_swapchain_restart() {
    using Microsoft::WRL::ComPtr;
    using namespace nativemods::overlay;
    const auto d3d12 = LoadLibraryW(L"d3d12.dll");
    CHECK(d3d12);
    const auto create_device = reinterpret_cast<PFN_D3D12_CREATE_DEVICE>(
        reinterpret_cast<void*>(GetProcAddress(d3d12, "D3D12CreateDevice")));
    CHECK(create_device);
    ComPtr<IDXGIFactory2> factory;
    CHECK(SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))));
    ComPtr<ID3D12Device> device;
    CHECK(SUCCEEDED(create_device(nullptr, D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device))));

    struct Fixture {
        nativemods::HookEngine hooks;
        HWND window = CreateWindowExW(0, L"STATIC", L"DX12 restart", WS_OVERLAPPEDWINDOW,
                                      0, 0, 128, 128, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
        HWND other = CreateWindowExW(0, L"STATIC", L"DX12 secondary", WS_OVERLAPPEDWINDOW,
                                     0, 0, 128, 128, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
        ~Fixture() {
            dx12_shutdown(&hooks);
            OverlayRuntime::instance().detach_window();
            DestroyWindow(other);
            DestroyWindow(window);
        }
    } fixture;
    CHECK(fixture.window && fixture.other);
    CHECK(dx12_try_install_hooks(&fixture.hooks));

    D3D12_COMMAND_QUEUE_DESC qd{};
    qd.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = desc.Height = 64;
    desc.BufferCount = 2;
    desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    for (int i = 0; i < 3; ++i) {
        ComPtr<ID3D12CommandQueue> queue;
        CHECK(SUCCEEDED(device->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue))));
        ComPtr<IDXGISwapChain1> sc;
        CHECK(SUCCEEDED(factory->CreateSwapChainForHwnd(queue.Get(), fixture.window, &desc, nullptr, nullptr, &sc)));
        CHECK(!dx12_is_active());
        CHECK(SUCCEEDED(sc->Present(0, 0)));
        CHECK(dx12_is_active());
        if (i == 0) {
            ComPtr<IDXGISwapChain1> other;
            CHECK(SUCCEEDED(factory->CreateSwapChainForHwnd(queue.Get(), fixture.other, &desc, nullptr, nullptr, &other)));
            CHECK(dx12_is_active());
        }
        // Drop the application's references before creating the replacement on the same HWND.
    }
    std::printf("DX12 SWAPCHAIN RESTART PASSED!\n");
    return 0;
}
#endif

int test_pre_area_pending_connection_selection_and_token_continuity() {
    using nativemods::LiveConnectionOffsets;
    using nativemods::compute_live_connection_token;
    using nativemods::find_offset;
    using nativemods::select_live_connection_ptrs;

    // 1. Verify address table exposes all 5 pre-area connection struct offsets across all builds.
    for (nm_build_id_t bid : {NM_BUILD_3_29_3D_328228, NM_BUILD_3_29_3C_327984, NM_BUILD_3_29_3C_328126}) {
        const auto* o_pend = find_offset(bid, "network.app.pending_instance_client");
        const auto* o_act  = find_offset(bid, "network.app.instance_client");
        const auto* o_st   = find_offset(bid, "network.instance_client.state");
        const auto* o_cs   = find_offset(bid, "network.instance_client.connect_stamp");
        const auto* o_ciph = find_offset(bid, "network.socket.cipher");
        const auto* o_open = find_offset(bid, "network.socket.write_open");
        CHECK(o_pend && o_pend->offset == 0x340u);
        CHECK(o_act  && o_act->offset  == 0x348u);
        CHECK(o_st   && o_st->offset   == 0xC3A0u);
        CHECK(o_cs   && o_cs->offset   == 0xC400u);
        CHECK(o_ciph && o_ciph->offset == 0x1B8u);
        CHECK(o_open && o_open->offset == 0x250u);
    }

    auto always_readable = [](const void* p, size_t) -> bool { return p != nullptr; };
    LiveConnectionOffsets off{};

    std::vector<uint8_t> app(0x360u, 0);
    std::vector<uint8_t> inst_a(0xC500u, 0);
    std::vector<uint8_t> inst_b(0xC500u, 0);
    std::vector<uint8_t> sock_a(0x300u, 0);
    std::vector<uint8_t> sock_b(0x300u, 0);
    uint64_t fake_cipher_a = 0x11111111ULL;
    uint64_t fake_cipher_b = 0x22222222ULL;

    auto set_ptr = [](std::vector<uint8_t>& buf, size_t offset, void* val) {
        std::memcpy(buf.data() + offset, &val, sizeof(val));
    };
    auto set_u32 = [](std::vector<uint8_t>& buf, size_t offset, uint32_t val) {
        std::memcpy(buf.data() + offset, &val, sizeof(val));
    };
    auto set_u64 = [](std::vector<uint8_t>& buf, size_t offset, uint64_t val) {
        std::memcpy(buf.data() + offset, &val, sizeof(val));
    };

    void* out_inst = nullptr;
    void* out_sock = nullptr;
    uint64_t out_stamp = 0;

    // 2. Login/character-select screen: both slots null -> false.
    CHECK(!select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));

    // 3. Initial login connecting on App+0x340 BEFORE S->C 0x0011 (cipher == nullptr): MUST NOT select!
    set_ptr(app, off.pending_instance_off, inst_a.data());
    set_u32(inst_a, off.state_off, 2u);
    set_u64(inst_a, off.connect_stamp_off, 0xABCDE001ULL);
    set_ptr(inst_a, off.sock_off, sock_a.data());
    sock_a[off.write_open_off] = 1u;
    CHECK(!select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));

    // 4. S->C 0x0011 installs Salsa20 cipher at sock+0x1B8 (pre-0x001d):
    //    - allow_pending=true selects pending (App+0x340) immediately for ClientHandshake!
    //    - allow_pending=false (chat) still rejects pre-area socket!
    set_ptr(sock_a, off.cipher_off, &fake_cipher_a);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());
    CHECK(out_sock == sock_a.data());
    CHECK(out_stamp == 0xABCDE001ULL);
    const uint64_t pre_area_token = compute_live_connection_token(out_inst, out_sock, out_stamp);
    CHECK(pre_area_token != 0ull);
    CHECK(!select_live_connection_ptrs(app.data(), off, false, always_readable, &out_inst, &out_sock, &out_stamp));

    // 5. S->C 0x001d promotes exact same InstanceClient from App+0x340 -> App+0x348 (state 2 -> 3):
    //    Token MUST remain identical (no redundant re-handshake or disconnect flicker!).
    set_ptr(app, off.pending_instance_off, nullptr);
    set_ptr(app, off.active_instance_off, inst_a.data());
    set_u32(inst_a, off.state_off, 3u);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());
    CHECK(out_sock == sock_a.data());
    CHECK(compute_live_connection_token(out_inst, out_sock, out_stamp) == pre_area_token);
    CHECK(select_live_connection_ptrs(app.data(), off, false, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());

    // 6. Zone transition: new pending InstanceClient (inst_b) on App+0x340 while old inst_a still on App+0x348.
    //    Before inst_b receives 0x0011 (cipher == nullptr), selection stays on inst_a!
    set_ptr(app, off.pending_instance_off, inst_b.data());
    set_u32(inst_b, off.state_off, 2u);
    set_u64(inst_b, off.connect_stamp_off, 0xABCDE002ULL);
    set_ptr(inst_b, off.sock_off, sock_b.data());
    sock_b[off.write_open_off] = 1u;
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());

    //    Once inst_b receives 0x0011 (cipher != nullptr), allow_pending=true switches immediately to inst_b,
    //    producing a distinct connection token while allow_pending=false (chat) stays on active inst_a!
    set_ptr(sock_b, off.cipher_off, &fake_cipher_b);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_b.data());
    CHECK(out_sock == sock_b.data());
    CHECK(out_stamp == 0xABCDE002ULL);
    const uint64_t next_area_token = compute_live_connection_token(out_inst, out_sock, out_stamp);
    CHECK(next_area_token != 0ull && next_area_token != pre_area_token);
    CHECK(select_live_connection_ptrs(app.data(), off, false, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());

    // 7. Refused / disconnected pending connection (state == 1 or write_open == 0) is skipped cleanly.
    set_u32(inst_b, off.state_off, 1u);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());

    set_u32(inst_b, off.state_off, 2u);
    sock_b[off.write_open_off] = 0u;
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());

    // Clear active as well -> returns false cleanly.
    sock_a[off.write_open_off] = 0u;
    CHECK(!select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));

    // 8. Poisoned / corrupt InstanceClient.state values (anything outside {2, 3}, e.g. freed heap 0xFEEEFEEE)
    //    must be rejected on pending (falling back to active) and on active (returning false).
    sock_a[off.write_open_off] = 1u;
    sock_b[off.write_open_off] = 1u;
    for (uint32_t bad_state : {0u, 1u, 4u, 0xFEEEFEEEu, 0xFFFFFFFFu}) {
        set_u32(inst_b, off.state_off, bad_state);
        CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
        CHECK(out_inst == inst_a.data());
    }
    set_u32(inst_a, off.state_off, 0xDDDDDDDDu);
    CHECK(!select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    set_u32(inst_a, off.state_off, 3u);
    set_u32(inst_b, off.state_off, 2u);

    // 9. Unreadable / dangling cipher pointer must be rejected (SocketStream::Flush dereferences [cipher] vtable).
    static const void* s_blocked_ptr = nullptr;
    s_blocked_ptr = &fake_cipher_b;
    auto reject_blocked_cipher = [](const void* p, size_t) -> bool {
        return p != nullptr && p != s_blocked_ptr;
    };
    CHECK(select_live_connection_ptrs(app.data(), off, true, reject_blocked_cipher, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());
    s_blocked_ptr = nullptr;

    // 10. Pointer+offset wraparound overflow near UINTPTR_MAX must return false without invoking readable().
    static bool s_readable_called = false;
    s_readable_called = false;
    auto forbid_readable = [](const void*, size_t) -> bool {
        s_readable_called = true;
        return true;
    };
    void* near_max = reinterpret_cast<void*>(std::numeric_limits<uintptr_t>::max() - 0x10u);
    CHECK(!select_live_connection_ptrs(near_max, off, true, forbid_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(!s_readable_called);

    // Corrupt instance pointer near UINTPTR_MAX on pending falls back cleanly to active.
    set_ptr(app, off.pending_instance_off, near_max);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());
    set_ptr(app, off.pending_instance_off, inst_b.data());

    // Corrupt sock pointer near UINTPTR_MAX on pending falls back cleanly to active.
    set_ptr(inst_b, off.sock_off, near_max);
    CHECK(select_live_connection_ptrs(app.data(), off, true, always_readable, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_a.data());
    set_ptr(inst_b, off.sock_off, sock_b.data());

    // 11. Unreadable connect_stamp degrades gracefully to stamp=0 while still producing a non-zero token.
    static const void* s_blocked_stamp = nullptr;
    s_blocked_stamp = inst_b.data() + off.connect_stamp_off;
    auto reject_stamp = [](const void* p, size_t) -> bool {
        return p != nullptr && p != s_blocked_stamp;
    };
    CHECK(select_live_connection_ptrs(app.data(), off, true, reject_stamp, &out_inst, &out_sock, &out_stamp));
    CHECK(out_inst == inst_b.data());
    CHECK(out_sock == sock_b.data());
    CHECK(out_stamp == 0ull);
    CHECK(compute_live_connection_token(out_inst, out_sock, out_stamp) != 0ull);
    s_blocked_stamp = nullptr;

    ++g_tests_passed;
    return 0;
}

static int test_passive_tree_class_reconcile() {
    using namespace nativemods::passive_tree_class_patch;

    // 1. should_reconcile_class_byte guards.
    CHECK(!should_reconcile_class_byte(0x05u, 0x00u, 0u));    // pre-0x0033 uninitialized
    CHECK(!should_reconcile_class_byte(0x05u, 0x00u, 101u));  // invalid level > 100
    CHECK(!should_reconcile_class_byte(0x05u, 0x07u, 50u));   // invalid base class 7
    CHECK(!should_reconcile_class_byte(0x05u, 0x47u, 50u));   // invalid base class 7 + ascendancy
    CHECK(!should_reconcile_class_byte(0x00u, 0x00u, 50u));   // unswapped Marauder no-op
    CHECK(!should_reconcile_class_byte(0x46u, 0x46u, 80u));   // unswapped Ascendant no-op
    CHECK(should_reconcile_class_byte(0x05u, 0x00u, 1u));     // Shadow visual vs Marauder lvl 1
    CHECK(should_reconcile_class_byte(0x00u, 0x40u, 75u));    // Marauder visual vs Juggernaut
    CHECK(should_reconcile_class_byte(0x02u, 0xC6u, 90u));    // Ranger visual vs ascended Scion (bits 6..7)
    CHECK(should_reconcile_class_byte(0x00u, 0x20u, 100u));   // bit 5 (ascendancy bit 2)
    CHECK(should_reconcile_class_byte(0x05u, 0x46u, 60u));    // Shadow visual vs Ascendant

    // 2. ScopedByteSwap restore, no-op, LIFO nesting, and guard-cleanup recovery.
    {
        uint8_t byte_val = 0x05u;
        {
            ScopedByteSwap outer;
            CHECK(!outer.active());
            CHECK(!outer.try_apply(nullptr, 0x05u, 0x40u));
            CHECK(!outer.try_apply(&byte_val, 0x05u, 0x05u));
            CHECK(outer.try_apply(&byte_val, 0x05u, 0x40u));
            CHECK(outer.active());
            CHECK(byte_val == 0x40u);
            {
                ScopedByteSwap inner;
                CHECK(!should_reconcile_class_byte(byte_val, 0x40u, 75u));
                CHECK(!inner.try_apply(&byte_val, byte_val, 0x40u));
                CHECK(!inner.active());
            }
            CHECK(byte_val == 0x40u);
        }
        CHECK(byte_val == 0x05u);

        struct FaultCtx { uint8_t* ptr; };
        FaultCtx fctx{&byte_val};
        nm_status_t fault_st = nativemods::invoke_guarded([](void* raw) -> int64_t {
            auto* c = static_cast<FaultCtx*>(raw);
            ScopedByteSwap swap;
            if (!swap.try_apply(c->ptr, *c->ptr, 0x40u)) {
                return 0;
            }
#if defined(_WIN32)
            *static_cast<volatile int*>(nullptr) = 1;
#else
            throw nativemods::SimulatedMsvcException("simulated fault");
#endif
            return 1;
        }, &fctx, nullptr, nullptr);
        CHECK(fault_st == NM_ERR_GAME_EXCEPTION);
        CHECK(byte_val == 0x05u);
    }

    // 2a. Direct push_guard_cleanup / pop_guard_cleanup LIFO recovery, non-LIFO reclaim,
    //     and capacity limit checks.
    {
        struct OrderLog {
            int count    = 0;
            int items[4] = {};
        };
        static OrderLog s_log;
        s_log = OrderLog{};
        auto log_cb = [](uintptr_t arg0, uint64_t arg1) noexcept {
            auto* log = reinterpret_cast<OrderLog*>(arg0);
            if (log && log->count < 4) {
                log->items[log->count++] = static_cast<int>(arg1);
            }
        };
        auto noop_cb = [](uintptr_t, uint64_t) noexcept {};

        struct LifoCtx {
            nativemods::GuardCleanupFn cb = nullptr;
            bool t1_ok = false;
            bool t2_ok = false;
        };
        LifoCtx lctx{+log_cb, false, false};

        nm_status_t lifo_st = nativemods::invoke_guarded([](void* raw) -> int64_t {
            auto* ctx = static_cast<LifoCtx*>(raw);
            const size_t t1 = nativemods::push_guard_cleanup(
                ctx->cb, reinterpret_cast<uintptr_t>(&s_log), 1u);
            const size_t t2 = nativemods::push_guard_cleanup(
                ctx->cb, reinterpret_cast<uintptr_t>(&s_log), 2u);
            ctx->t1_ok = (t1 != nativemods::kInvalidGuardCleanupToken);
            ctx->t2_ok = (t2 != nativemods::kInvalidGuardCleanupToken);
#if defined(_WIN32)
            *static_cast<volatile int*>(nullptr) = 1;
#else
            throw nativemods::SimulatedMsvcException("simulated cleanup fault");
#endif
            return 0;
        }, &lctx, nullptr, nullptr);
        CHECK(lctx.t1_ok);
        CHECK(lctx.t2_ok);
        CHECK(lifo_st == NM_ERR_GAME_EXCEPTION);
        CHECK(s_log.count == 2);
        CHECK(s_log.items[0] == 2);
        CHECK(s_log.items[1] == 1);

        // Non-LIFO pop must reclaim the entire stack once both entries are deactivated.
        const size_t ta = nativemods::push_guard_cleanup(noop_cb, 0u, 0u);
        const size_t tb = nativemods::push_guard_cleanup(noop_cb, 0u, 0u);
        CHECK(ta != nativemods::kInvalidGuardCleanupToken);
        CHECK(tb != nativemods::kInvalidGuardCleanupToken);
        nativemods::pop_guard_cleanup(ta);
        nativemods::pop_guard_cleanup(tb);

        size_t tokens[256] = {};
        for (size_t i = 0; i < 256u; ++i) {
            tokens[i] = nativemods::push_guard_cleanup(noop_cb, 0u, i);
            CHECK(tokens[i] != nativemods::kInvalidGuardCleanupToken);
        }
        CHECK(nativemods::push_guard_cleanup(noop_cb, 0u, 256u) ==
              nativemods::kInvalidGuardCleanupToken);
        for (size_t i = 256u; i > 0u; --i) {
            nativemods::pop_guard_cleanup(tokens[i - 1u]);
        }
    }

    // 2b. verify_target_span_in_range bounds and wraparound checks.
    CHECK(verify_target_span_in_range(0x1000u, 0x1000u, 0x1010u, "48895c2420488954"));
    CHECK(!verify_target_span_in_range(0x100Cu, 0x1000u, 0x1010u, "48895c2420488954"));
    CHECK(!verify_target_span_in_range(0x1000u, 0x1000u, 0x1010u, nullptr));
    CHECK(!verify_target_span_in_range(0x1000u, 0x1000u, 0x1010u, ""));
    CHECK(!verify_target_span_in_range(0x1000u, 0x1000u, 0x1010u, "abc"));
    CHECK(!verify_target_span_in_range(0x0FFFu, 0x1000u, 0x1010u, "9090"));
    CHECK(!verify_target_span_in_range(0x1000u, 0x1010u, 0x1000u, "9090"));

    // 3. find_passive_tree_class_locations uniqueness and fail-closed behavior.
    const std::vector<uint8_t> set_session_pat = {
        0x48, 0x89, 0x5C, 0x24, 0x20, 0x48, 0x89, 0x54, 0x24, 0x10,
        0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x8D, 0xAC, 0x24, 0x10, 0xFF, 0xFF,
    };
    const std::vector<uint8_t> can_alloc_pat = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10,
        0x48, 0x89, 0x74, 0x24, 0x18, 0x57, 0x41, 0x56, 0x41, 0x57,
        0x48, 0x83, 0xEC, 0x40, 0x49, 0x8B, 0xF8, 0x48, 0x8B, 0xF2, 0x4C, 0x8B,
    };
    const std::vector<uint8_t> center_pat = {
        0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10, 0x48, 0x89, 0x70, 0x20,
        0x57, 0x48, 0x81, 0xEC, 0xB0, 0x00, 0x00, 0x00,
        0x0F, 0x29, 0x70, 0xE8, 0x0F, 0x29, 0x78, 0xD8,
    };
    PassiveTreeClassLocations loc{};
    CHECK(!find_passive_tree_class_locations(nullptr, 128u, loc));
    std::vector<uint8_t> tiny(16u, 0xCCu);
    CHECK(!find_passive_tree_class_locations(tiny.data(), tiny.size(), loc));

    std::vector<uint8_t> code(256u, 0xCCu);
    const size_t off_ss = 16u;
    const size_t off_ca = 80u;
    const size_t off_cs = 160u;
    std::memcpy(code.data() + off_ss, set_session_pat.data(), set_session_pat.size());
    std::memcpy(code.data() + off_ca, can_alloc_pat.data(), can_alloc_pat.size());
    CHECK(!find_passive_tree_class_locations(code.data(), code.size(), loc)); // missing 3rd

    std::memcpy(code.data() + off_cs, center_pat.data(), center_pat.size());
    CHECK(find_passive_tree_class_locations(code.data(), code.size(), loc));
    CHECK(loc.set_session_offset == off_ss);
    CHECK(loc.node_can_allocate_offset == off_ca);
    CHECK(loc.center_on_start_offset == off_cs);

    // Duplicate pattern must fail closed.
    std::vector<uint8_t> dup = code;
    dup.resize(320u, 0xCCu);
    std::memcpy(dup.data() + 260u, center_pat.data(), center_pat.size());
    CHECK(!find_passive_tree_class_locations(dup.data(), dup.size(), loc));

    // 4. Raw detour (body=nullptr, UntilUnload) composes cleanly with install_inline_chain
    //    PRE/POST hooks using a 19-byte hex spanning stolen prefix + live tail.
    {
        using nativemods::HookEngine;
        using TestFn = int (*)(int);
        static nativemods::HookOriginal<TestFn> s_orig;
        static int s_raw_hits  = 0;
        static int s_pre_hits  = 0;
        static int s_post_hits = 0;
        s_orig.reset();
        s_raw_hits  = 0;
        s_pre_hits  = 0;
        s_post_hits = 0;

        void* page = HookEngine::alloc_exec_page(4096u);
        CHECK(page != nullptr);
        auto* fn_bytes = static_cast<uint8_t*>(page);
        std::memset(fn_bytes, 0x90, 12u);
        fn_bytes[12] = 0x48u; fn_bytes[13] = 0x89u; fn_bytes[14] = 0xC0u; // mov rax, rax
#if defined(_WIN32)
        // lea eax, [rcx+5]; ret
        fn_bytes[15] = 0x8Du; fn_bytes[16] = 0x41u;
        fn_bytes[17] = 0x05u; fn_bytes[18] = 0xC3u;
        FlushInstructionCache(GetCurrentProcess(), page, 4096u);
        const char* kFullHex = "9090909090909090909090904889c08d4105c3";
#else
        // lea eax, [rdi+5]; ret
        fn_bytes[15] = 0x8Du; fn_bytes[16] = 0x47u;
        fn_bytes[17] = 0x05u; fn_bytes[18] = 0xC3u;
        __builtin___clear_cache(static_cast<char*>(page), static_cast<char*>(page) + 4096u);
        const char* kFullHex = "9090909090909090909090904889c08d4705c3";
#endif
        uint8_t pristine[19];
        std::memcpy(pristine, fn_bytes, sizeof(pristine));
        const uint64_t addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(page));

        auto raw_detour = [](int x) -> int {
            ++s_raw_hits;
            TestFn orig = s_orig.load();
            return orig ? orig(x) : -1;
        };
        auto pre_cb  = [](nm_hook_context_t*, void*) { ++s_pre_hits; };
        auto post_cb = [](nm_hook_context_t*, void*) { ++s_post_hits; };

        HookEngine engine;
        nm_hook_handle_t raw_h  = NM_HOOK_INVALID;
        nm_hook_handle_t pre_h  = NM_HOOK_INVALID;
        nm_hook_handle_t post_h = NM_HOOK_INVALID;
        CHECK(engine.install_inline(
                  addr, kFullHex, reinterpret_cast<void*>(+raw_detour),
                  s_orig.slot(), &raw_h, nullptr,
                  HookEngine::ContinuationLifetime::UntilUnload) == NM_OK);
        CHECK(engine.install_inline_chain(
                  addr, kFullHex, NM_HOOK_PHASE_PRE, 0, pre_cb, nullptr, &pre_h) == NM_OK);
        CHECK(engine.install_inline_chain(
                  addr, kFullHex, NM_HOOK_PHASE_POST, 0, post_cb, nullptr, &post_h) == NM_OK);

        uint8_t readback[19] = {};
        engine.read_original_bytes(addr, readback, sizeof(readback));
        CHECK(std::memcmp(readback, pristine, sizeof(pristine)) == 0);

        auto fn = reinterpret_cast<TestFn>(page);
        CHECK(fn(10) == 15);
        CHECK(s_raw_hits == 1);
        CHECK(s_pre_hits == 1);
        CHECK(s_post_hits == 1);

        CHECK(engine.remove(post_h) == NM_OK);
        CHECK(engine.remove(pre_h) == NM_OK);
        CHECK(engine.remove(raw_h) == NM_OK);
        // Non-unload sweep must retain UntilUnload continuation for late callers.
        engine.sweep_retired_now(false);
        TestFn retained_orig = s_orig.load();
        CHECK(retained_orig != nullptr && retained_orig(10) == 15);
        s_orig.reset();
        engine.sweep_retired_now(true);
        HookEngine::free_exec_page(page, 4096u);
    }

    ++g_tests_passed;
    return 0;
}

static int test_passive_tree_find_connected_nodes_patch() {
    using namespace nativemods::passive_tree_patch;

    // 1. Build a synthetic .text image containing both nodeMap.find and FindConnectedNodes.
    const std::vector<uint8_t> node_map_find = {
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24, 0x20, 0x57, 0x48, 0x83, 0xEC, 0x20, 0x48,
        0x8B, 0x41, 0x08, 0x49, 0x8B, 0xF0, 0x48, 0x8B, 0xDA, 0x48, 0x8B, 0xF9, 0x48, 0x39, 0x01, 0x75,
        0x16, 0x48, 0x89, 0x02, 0x48, 0x8B, 0xC2, 0x48, 0x8B, 0x5C, 0x24, 0x40, 0x48, 0x8B, 0x74, 0x24,
        0x48, 0x48, 0x83, 0xC4, 0x20, 0x5F, 0xC3, 0x48, 0x89, 0x6C, 0x24, 0x38, 0x48, 0x8B, 0xD6, 0x48,
        0xBD, 0x15, 0x7C, 0x4A, 0x7F, 0xB9, 0x79, 0x37, 0x9E, 0xE8, 0x11, 0x22, 0x33, 0x44, 0x4C, 0x8B,
        0x57, 0x18, 0x48, 0x8B, 0xC8, 0x48, 0x8B, 0xC5, 0x48, 0x8B, 0x6C, 0x24, 0x38, 0x48, 0xF7, 0xE1,
        0x0F, 0xB6, 0x4F, 0x3E, 0x4C, 0x8B, 0xC0, 0x4C, 0x33, 0xC2, 0x45, 0x0F, 0xB6, 0xC8, 0x49, 0xD3,
        0xE8, 0x41, 0x0F, 0xBA, 0xE9, 0x08, 0x41, 0x8B, 0xC0, 0x45, 0x3B, 0x0C, 0xC2, 0x75, 0x2F, 0x41,
        0x8B, 0x44, 0xC2, 0x04, 0x48, 0x8D, 0x0C, 0x40, 0x48, 0x8B, 0x07, 0x48, 0x8D, 0x14, 0xC8, 0x48,
        0x8B, 0x04, 0xC8, 0x48, 0x39, 0x06
    };
    const std::vector<uint8_t> entry_bytes = {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24, 0x20, 0x57,
        0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, 0x48, 0x83, 0xEC, 0x60, 0x4D, 0x8B, 0xE1
    };
    const std::vector<uint8_t> load_holder = {0x48, 0x8B, 0x86, 0x60, 0x01, 0x00, 0x00};
    const std::vector<uint8_t> bug2_ctx = {
        0x48, 0x8B, 0x48, 0x28, 0xE8, 0x02, 0x2C, 0x01, 0x00,
        0xBA, 0xEA, 0x00, 0x00, 0x00,
        0x49, 0x8B, 0xCD, 0xE8, 0xF5, 0x06, 0x25, 0xFE,
        0x48, 0x8B, 0xB6, 0xA0, 0x02, 0x00, 0x00
    };
    const std::vector<uint8_t> bug1_block = {
        0x49, 0x8D, 0x4E, 0x08, 0xE8, 0xC6, 0x08, 0x23, 0xFE, 0x49, 0x8B, 0x46, 0x08, 0x48, 0x8B, 0x48,
        0x28, 0x4D, 0x8B, 0x06, 0x4C, 0x2B, 0x01, 0x48, 0xB8, 0x2F, 0xE0, 0xF5, 0x36, 0xFA, 0x43, 0x21,
        0xB9, 0x49, 0xF7, 0xE8, 0x4D, 0x8D, 0x0C, 0x10, 0x49, 0xC1, 0xF9, 0x08, 0x49, 0x8B, 0xC1, 0x48,
        0xC1, 0xE8, 0x3F, 0x4C, 0x03, 0xC8, 0x4D, 0x3B, 0x4F, 0x18, 0x73, 0x6A
    };

    auto make_image = [&]() {
        std::vector<uint8_t> img(0x600, 0xCC);
        std::memcpy(img.data() + 0x040, node_map_find.data(), node_map_find.size());
        std::memcpy(img.data() + 0x200, entry_bytes.data(), entry_bytes.size());
        std::memcpy(img.data() + 0x293, load_holder.data(), load_holder.size());
        std::memcpy(img.data() + 0x2B5, bug2_ctx.data(), bug2_ctx.size());
        std::memcpy(img.data() + 0x331, bug1_block.data(), bug1_block.size());
        return img;
    };

    // Valid image matches exact offsets.
    {
        std::vector<uint8_t> img = make_image();
        MatchLocations loc{};
        CHECK(find_patch_locations(img.data(), img.size(), loc));
        CHECK(loc.node_map_find_offset == 0x040u);
        CHECK(loc.entry_offset == 0x200u);
        CHECK(loc.bug2_imm_offset == 0x2BFu);
        CHECK(loc.bug1_offset == 0x331u);
    }

    // Fail-closed: corrupting Bug 2 immediate (0xea -> 0xeb) rejects the image.
    {
        std::vector<uint8_t> img = make_image();
        img[0x2BF] = 0xEB;
        MatchLocations loc{};
        CHECK(!find_patch_locations(img.data(), img.size(), loc));
    }

    // Fail-closed: corrupting [rsi + 0x160] load rejects the image.
    {
        std::vector<uint8_t> img = make_image();
        img[0x296] = 0x68;
        MatchLocations loc{};
        CHECK(!find_patch_locations(img.data(), img.size(), loc));
    }

    // Fail-closed: duplicate Bug 1 pattern rejects the image.
    {
        std::vector<uint8_t> img = make_image();
        img.resize(0x800, 0xCC);
        std::memcpy(img.data() + 0x600, bug1_block.data(), bug1_block.size());
        MatchLocations loc{};
        CHECK(!find_patch_locations(img.data(), img.size(), loc));
    }

    // Fail-closed: duplicate nodeMap.find pattern rejects the image.
    {
        std::vector<uint8_t> img = make_image();
        img.resize(0x800, 0xCC);
        std::memcpy(img.data() + 0x600, node_map_find.data(), node_map_find.size());
        MatchLocations loc{};
        CHECK(!find_patch_locations(img.data(), img.size(), loc));
    }

    // Fail-closed: null or short buffer rejects cleanly.
    {
        MatchLocations loc{};
        CHECK(!find_patch_locations(nullptr, 0x600, loc));
        uint8_t tiny[16]{};
        CHECK(!find_patch_locations(tiny, sizeof(tiny), loc));
    }

    // Fail-closed: missing entry prologue rejects the image.
    {
        std::vector<uint8_t> img = make_image();
        img[0x200] = 0x90;
        MatchLocations loc{};
        CHECK(!find_patch_locations(img.data(), img.size(), loc));
    }

    // 2. Verify Bug 1 x64 patch byte encoding.
    {
        uint8_t patch[kBug1PatchSize]{};
        const uint64_t addr = 0x1122334455667788ULL;
        build_bug1_patch_bytes(addr, patch);
        CHECK(patch[0] == 0x4C && patch[1] == 0x89 && patch[2] == 0xF1); // mov rcx, r14
        CHECK(patch[3] == 0x48 && patch[4] == 0xB8);                     // movabs rax, imm64
        uint64_t encoded_addr = 0;
        std::memcpy(&encoded_addr, patch + 5, sizeof(encoded_addr));
        CHECK(encoded_addr == addr);
        CHECK(patch[13] == 0xFF && patch[14] == 0xD0);                   // call rax
        CHECK(patch[15] == 0x49 && patch[16] == 0x89 && patch[17] == 0xC1); // mov r9, rax
        for (size_t i = 18; i < kBug1PatchSize; ++i) {
            CHECK(patch[i] == 0x90);
        }
    }

    // 3. Verify resolve_cluster_slot_node_index_with on hit, miss, and null guards.
    {
        struct FakeNode {
            uint8_t  pad[kGraphNodeIndexOffset];
            uint32_t index;
        };
        struct FakeMapEntry {
            const void* key;
            uint64_t    reserved;
            FakeNode*   node;
        };
        struct FakeNodeMap {
            FakeMapEntry* begin;
            FakeMapEntry* end;
        };
        struct FakeMainGraph {
            uint8_t     pad[kMainGraphNodeMapOffset];
            FakeNodeMap node_map;
        };
        struct FakeHolder {
            uint8_t        pad[kHolderMainGraphOffset];
            FakeMainGraph* main_graph;
        };
        struct FakeTree {
            uint8_t     pad[kTreeMainGraphHolderOffset];
            FakeHolder* holder;
        };

        int dummy_ps_row_custom = 5728;
        int dummy_ps_row_missing = 9999;
        FakeNode custom_node{};
        custom_node.index = 4196u;
        FakeMapEntry entries[1] = {{&dummy_ps_row_custom, 0u, &custom_node}};
        FakeMainGraph main_graph{};
        main_graph.node_map.begin = entries;
        main_graph.node_map.end   = entries + 1;
        FakeHolder holder{};
        holder.main_graph = &main_graph;
        FakeTree tree{};
        tree.holder = &holder;

        auto fake_find = [](const void* map_ptr, void** out_it, const void* key_ptr) -> void* {
            const auto* m = static_cast<const FakeNodeMap*>(map_ptr);
            const void* wanted_key = *static_cast<const void* const*>(key_ptr);
            for (FakeMapEntry* p = m->begin; p != m->end; ++p) {
                if (p->key == wanted_key) {
                    *out_it = p;
                    return out_it;
                }
            }
            *out_it = m->end;
            return out_it;
        };

        const void* slot_row_hit[1]  = {&dummy_ps_row_custom};
        const void* slot_row_miss[1] = {&dummy_ps_row_missing};
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, slot_row_hit) == 4196u);
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, slot_row_miss) == UINT64_MAX);
        CHECK(resolve_cluster_slot_node_index_with(nullptr, fake_find, slot_row_hit) == UINT64_MAX);
        CHECK(resolve_cluster_slot_node_index_with(&tree, nullptr, slot_row_hit) == UINT64_MAX);
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, nullptr) == UINT64_MAX);

        auto fake_find_null_it = [](const void*, void** out_it, const void*) -> void* {
            *out_it = nullptr;
            return out_it;
        };
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find_null_it, slot_row_hit) == UINT64_MAX);

        entries[0].node = nullptr;
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, slot_row_hit) == UINT64_MAX);
        entries[0].node = &custom_node;

        holder.main_graph = nullptr;
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, slot_row_hit) == UINT64_MAX);
        tree.holder = nullptr;
        CHECK(resolve_cluster_slot_node_index_with(&tree, fake_find, slot_row_hit) == UINT64_MAX);
    }

    // 4. Verify AtlasPassiveTreeMasteryClick signature scanner and NULL AtlasSubTree guard.
    {
        const std::vector<uint8_t> atlas_entry = {
            0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x18, 0x48, 0x89, 0x50, 0x10, 0x48, 0x89, 0x48, 0x08,
            0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
            0x48, 0x8D, 0x6C, 0x24, 0x90, 0x48, 0x81, 0xEC, 0x70, 0x01, 0x00, 0x00,
            0x0F, 0x29, 0x70, 0xB8, 0x49, 0x8B, 0xD8, 0x48, 0x8B, 0xF2, 0x48, 0x8B, 0xF9
        };
        const std::vector<uint8_t> atlas_crash = {
            0x48, 0x8B, 0x86, 0x98, 0x02, 0x00, 0x00,
            0x48, 0x8B, 0x58, 0x08,
            0x48, 0x8D, 0x8B, 0xD4, 0x00, 0x00, 0x00,
            0xE8, 0x34, 0x88, 0x78, 0xFF,
            0x4C, 0x8B, 0xA3, 0xCC, 0x00, 0x00, 0x00,
            0x4C, 0x2B, 0x20,
            0x49, 0xC1, 0xFC, 0x03
        };

        auto make_atlas_img = [&]() {
            std::vector<uint8_t> img(0x400, 0xCC);
            std::memcpy(img.data() + 0x080, atlas_entry.data(), atlas_entry.size());
            std::memcpy(img.data() + 0x1B5, atlas_crash.data(), atlas_crash.size());
            return img;
        };

        // Valid image matches exact entry + crash-site offsets (delta 0x135).
        {
            std::vector<uint8_t> img = make_atlas_img();
            AtlasMasteryClickLocation aloc{};
            CHECK(find_atlas_mastery_click_location(img.data(), img.size(), aloc));
            CHECK(aloc.entry_offset == 0x080u);
            CHECK(aloc.crash_site_offset == 0x1B5u);
        }

        // Fail-closed: corrupting AtlasSubTree offset rejects the image.
        {
            std::vector<uint8_t> img = make_atlas_img();
            img[0x1B5 + 14] = 0xDC; // 0xd4 -> 0xdc
            AtlasMasteryClickLocation aloc{};
            CHECK(!find_atlas_mastery_click_location(img.data(), img.size(), aloc));
        }

        // Fail-closed: duplicate crash-site pattern rejects the image.
        {
            std::vector<uint8_t> img = make_atlas_img();
            img.resize(0x600, 0xCC);
            std::memcpy(img.data() + 0x400, atlas_crash.data(), atlas_crash.size());
            AtlasMasteryClickLocation aloc{};
            CHECK(!find_atlas_mastery_click_location(img.data(), img.size(), aloc));
        }

        // Fail-closed: missing entry prologue or null/short buffer rejects cleanly.
        {
            std::vector<uint8_t> img = make_atlas_img();
            img[0x080] = 0x90;
            AtlasMasteryClickLocation aloc{};
            CHECK(!find_atlas_mastery_click_location(img.data(), img.size(), aloc));
            CHECK(!find_atlas_mastery_click_location(nullptr, 0x400, aloc));
            uint8_t tiny[16]{};
            CHECK(!find_atlas_mastery_click_location(tiny, sizeof(tiny), aloc));
        }

        // Pointer chain guard: only true when node_ui -> graphNode -> row -> (+0xcc && +0xd4) are non-null.
        struct FakePassiveRow {
            uint8_t bytes[0xE0];
        };
        struct FakeGraphNode {
            uint8_t          pad[kGraphNodeRowOffset];
            FakePassiveRow*  row;
        };
        struct FakeNodeUi {
            uint8_t        pad[kNodeUiGraphNodeOffset];
            FakeGraphNode* graph_node;
        };

        int dummy_subtree_row = 1;
        int dummy_subtree_tbl = 2;
        FakePassiveRow row{};
        const void* row_ptr = &dummy_subtree_row;
        const void* tbl_ptr = &dummy_subtree_tbl;
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeRow, &row_ptr, sizeof(row_ptr));
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeTbl, &tbl_ptr, sizeof(tbl_ptr));
        FakeGraphNode gnode{};
        gnode.row = &row;
        FakeNodeUi nui{};
        nui.graph_node = &gnode;

        CHECK(atlas_mastery_node_has_subtree(&nui));

        // Null table ptr (+0xd4) -> rejected (prevents 0x140129838 crash).
        const void* null_ptr = nullptr;
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeTbl, &null_ptr, sizeof(null_ptr));
        CHECK(!atlas_mastery_node_has_subtree(&nui));
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeTbl, &tbl_ptr, sizeof(tbl_ptr));

        // Null row ptr (+0xcc) -> rejected.
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeRow, &null_ptr, sizeof(null_ptr));
        CHECK(!atlas_mastery_node_has_subtree(&nui));
        std::memcpy(row.bytes + kPassiveRowAtlasSubTreeRow, &row_ptr, sizeof(row_ptr));

        // Null intermediate pointers -> rejected.
        gnode.row = nullptr;
        CHECK(!atlas_mastery_node_has_subtree(&nui));
        nui.graph_node = nullptr;
        CHECK(!atlas_mastery_node_has_subtree(&nui));
        CHECK(!atlas_mastery_node_has_subtree(nullptr));
    }

    // 7. Ascendancy jewel radius layering patch (RenderAscendancyPanels + DrawJewelRadii + DrawJewelRadius).
    {
        const uint8_t panels_bytes[] = {
            0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10, 0x48, 0x89, 0x70, 0x18,
            0x55, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57,
            0x48, 0x8D, 0xA8, 0x18, 0xFC, 0xFF, 0xFF,
            0x48, 0x81, 0xEC, 0xC0, 0x04, 0x00, 0x00,
        };
        const uint8_t radii_bytes[] = {
            0x48, 0x8B, 0xC4, 0x44, 0x89, 0x40, 0x18,
            0x55, 0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
            0x48, 0x8D, 0x6C, 0x24, 0x88,
            0x48, 0x81, 0xEC, 0x78, 0x01, 0x00, 0x00,
        };
        const uint8_t radius_bytes[] = {
            0x4C, 0x8B, 0xDC, 0x56,
            0x48, 0x81, 0xEC, 0x80, 0x00, 0x00, 0x00,
            0x49, 0x89, 0x53, 0x10, 0x4C, 0x8B, 0xD2,
            0x48, 0x83, 0xBA, 0x88, 0x06, 0x00, 0x00, 0x00,
        };

        // Verify whole-instruction stolen lengths (>= 14B) on both hooked prologues.
        CHECK(nativemods::HookEngine::compute_stolen_length(panels_bytes, 14) == 15);
        CHECK(nativemods::HookEngine::compute_stolen_length(radius_bytes, 14) == 15);

        std::vector<uint8_t> buf(0x400, 0xCC);
        constexpr size_t kPanelsOff = 0x40;
        constexpr size_t kRadiiOff  = 0x120;
        constexpr size_t kRadiusOff = 0x240;
        std::memcpy(buf.data() + kPanelsOff, panels_bytes, sizeof(panels_bytes));
        std::memcpy(buf.data() + kRadiiOff,  radii_bytes,  sizeof(radii_bytes));
        std::memcpy(buf.data() + kRadiusOff, radius_bytes, sizeof(radius_bytes));

        AscendancyJewelRadiusLocations loc{};
        CHECK(find_ascendancy_jewel_radius_locations(buf.data(), buf.size(), loc));
        CHECK(loc.render_ascendancy_panels_offset == kPanelsOff);
        CHECK(loc.draw_jewel_radii_offset         == kRadiiOff);
        CHECK(loc.draw_jewel_radius_offset        == kRadiusOff);

        // Fail-closed: duplicate signature must reject.
        {
            auto dup = buf;
            std::memcpy(dup.data() + 0x300, radius_bytes, sizeof(radius_bytes));
            AscendancyJewelRadiusLocations bad{};
            CHECK(!find_ascendancy_jewel_radius_locations(dup.data(), dup.size(), bad));
        }
        // Fail-closed: missing signature or null/tiny buffer must reject.
        {
            auto missing = buf;
            missing[kPanelsOff] ^= 0xFF;
            AscendancyJewelRadiusLocations bad{};
            CHECK(!find_ascendancy_jewel_radius_locations(missing.data(), missing.size(), bad));
            CHECK(!find_ascendancy_jewel_radius_locations(nullptr, 0x400, bad));
            uint8_t tiny[16]{};
            CHECK(!find_ascendancy_jewel_radius_locations(tiny, sizeof(tiny), bad));
        }

        // Ascendancy socket classification via row->AscendancyKey (+0x66) or group->IsAscendancy (+0x8c).
        struct FakeAscRow   { uint8_t bytes[0x80]; };
        struct FakeAscGroup { uint8_t bytes[0xA0]; };
        struct FakeAscGraphNode {
            uint8_t       pad0[kGraphNodeRowOffset];
            FakeAscRow*   row;
            uint8_t       pad1[kGraphNodeGroupOffset - kGraphNodeRowOffset - sizeof(void*)];
            FakeAscGroup* group;
        };
        struct FakeAscNodeUi {
            uint8_t           pad[kNodeUiGraphNodeOffset];
            FakeAscGraphNode* graph_node;
        };

        FakeAscRow       row{};
        FakeAscGroup     grp{};
        FakeAscGraphNode gnode{};
        gnode.row   = &row;
        gnode.group = &grp;
        FakeAscNodeUi nui{};
        nui.graph_node = &gnode;

        CHECK(!jewel_radius_node_is_ascendancy(&nui));
        CHECK(!jewel_radius_node_is_ascendancy(nullptr));

        uint64_t asc_key = 7u;
        std::memcpy(row.bytes + kPassiveRowAscendancyKey, &asc_key, sizeof(asc_key));
        CHECK(jewel_radius_node_is_ascendancy(&nui));

        asc_key = 0u;
        std::memcpy(row.bytes + kPassiveRowAscendancyKey, &asc_key, sizeof(asc_key));
        CHECK(!jewel_radius_node_is_ascendancy(&nui));

        grp.bytes[kGroupIsAscendancyOffset] = 1u;
        CHECK(jewel_radius_node_is_ascendancy(&nui));

        // Pass filter truth table.
        CHECK(should_draw_jewel_radius_for_pass(0u, false, false));
        CHECK(should_draw_jewel_radius_for_pass(0u, true,  false));
        CHECK(should_draw_jewel_radius_for_pass(0u, true,  true));
        CHECK(should_draw_jewel_radius_for_pass(1u, false, false));  // main-tree in pre-panel pass
        CHECK(!should_draw_jewel_radius_for_pass(1u, true, false));  // Ascendancy skipped before panel
        CHECK(!should_draw_jewel_radius_for_pass(1u, false, true));  // main-tree skipped in post-panel pass
        CHECK(should_draw_jewel_radius_for_pass(1u, true,  true));   // Ascendancy drawn after panel
    }

    // Ascendancy mastery popup positioning (OpenMasteryPopup + GetAbsolutePosition).
    {
        const uint8_t open_sig[] = {
            0x48, 0x8B, 0xC4,
            0x48, 0x89, 0x58, 0x08,
            0x48, 0x89, 0x70, 0x18,
            0x48, 0x89, 0x78, 0x20,
            0x48, 0x89, 0x50, 0x10,
            0x55, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
            0x48, 0x8D, 0xA8, 0x88, 0xFD, 0xFF, 0xFF,
            0x48, 0x81, 0xEC, 0x50, 0x03, 0x00, 0x00,
            0x0F, 0x29, 0x70, 0xC8,
        };
        const uint8_t abs_sig[] = {
            0x40, 0x53, 0x56, 0x57,
            0x48, 0x83, 0xEC, 0x20,
            0x48, 0x8B, 0xB9, 0xE0, 0x01, 0x00, 0x00,
            0x48, 0x8B, 0xF2,
            0x48, 0x8B, 0xD9,
            0x48, 0x85, 0xFF,
            0x75, 0x17,
            0xF2, 0x0F, 0x10, 0x81, 0x50, 0x01, 0x00, 0x00,
            0x48, 0x8B, 0xC2,
            0xF2, 0x0F, 0x11, 0x02,
            0x48, 0x83, 0xC4, 0x20,
            0x5F, 0x5E, 0x5B,
        };
        CHECK(nativemods::HookEngine::compute_stolen_length(open_sig, 14) == 15);
        const uint8_t radii_prologue[] = {
            0x48, 0x8B, 0xC4, 0x44, 0x89, 0x40, 0x18, 0x55,
            0x53, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55,
        };
        CHECK(nativemods::HookEngine::compute_stolen_length(radii_prologue, 14) == 15);

        std::vector<uint8_t> popup_buf(0x400, 0xCC);
        std::memcpy(popup_buf.data() + 0x40, open_sig, sizeof(open_sig));
        std::memcpy(popup_buf.data() + 0x180, abs_sig, sizeof(abs_sig));

        AscendancyMasteryPopupLocations ploc{};
        CHECK(find_ascendancy_mastery_popup_locations(popup_buf.data(), popup_buf.size(), ploc));
        CHECK(ploc.open_mastery_popup_offset == 0x40u);
        CHECK(ploc.get_abs_pos_offset == 0x180u);

        // Duplicate signature fails closed.
        auto dup_buf = popup_buf;
        std::memcpy(dup_buf.data() + 0x280, open_sig, sizeof(open_sig));
        CHECK(!find_ascendancy_mastery_popup_locations(dup_buf.data(), dup_buf.size(), ploc));

        // Missing signature fails closed.
        auto miss_buf = popup_buf;
        miss_buf[0x180] = 0x90;
        CHECK(!find_ascendancy_mastery_popup_locations(miss_buf.data(), miss_buf.size(), ploc));

        // Position math check (live 30151 values).
        const float node_abs[2]      = {2068.5f, 1147.8f};
        const float node_wh[2]       = {176.0f, 176.0f};
        const float popup_abs[2]     = {1387.8f, -4501.7f};
        const float popup_cur_pos[2] = {-31.7f, -6469.6f};
        float       new_pos[2]{};
        CHECK(compute_ascendancy_mastery_popup_pos(
            node_abs, 0.6f, node_wh, popup_abs, 1.0f, 315.0f, popup_cur_pos, 0.0f, new_pos));
        // Expected screen target: x = (2068.5 + 176) * 0.6 = 1346.7, y = 1147.8 * 0.6 + 88 * 0.6 - 157.5 = 583.98.
        const float new_abs_x = popup_abs[0] + (new_pos[0] - popup_cur_pos[0]);
        const float new_abs_y = popup_abs[1] + (new_pos[1] - popup_cur_pos[1]);
        CHECK(std::abs(new_abs_x - 1346.7f) < 0.05f);
        CHECK(std::abs(new_abs_y - 583.98f) < 0.05f);

        // Enclosing Ascendancy panel right edge clamp (min_screen_x > node_right_screen).
        CHECK(compute_ascendancy_mastery_popup_pos(
            node_abs, 0.6f, node_wh, popup_abs, 1.0f, 315.0f, popup_cur_pos, 1520.0f, new_pos));
        const float clamped_abs_x = popup_abs[0] + (new_pos[0] - popup_cur_pos[0]);
        CHECK(std::abs(clamped_abs_x - 1520.0f) < 0.05f);

        // Non-unit popup scale and invalid inputs.
        CHECK(compute_ascendancy_mastery_popup_pos(
            node_abs, 0.35f, node_wh, popup_abs, 0.5f, 315.0f, popup_cur_pos, 0.0f, new_pos));
        const float scaled_screen_x = (popup_abs[0] + (new_pos[0] - popup_cur_pos[0])) * 0.5f;
        CHECK(std::abs(scaled_screen_x - (2068.5f + 176.0f) * 0.35f) < 0.05f);
        CHECK(!compute_ascendancy_mastery_popup_pos(
            node_abs, 0.0f, node_wh, popup_abs, 1.0f, 315.0f, popup_cur_pos, 0.0f, new_pos));
        CHECK(!compute_ascendancy_mastery_popup_pos(
            node_abs, 0.6f, node_wh, popup_abs, 0.0f, 315.0f, popup_cur_pos, 0.0f, new_pos));
        CHECK(!compute_ascendancy_mastery_popup_pos(
            nullptr, 0.6f, node_wh, popup_abs, 1.0f, 315.0f, popup_cur_pos, 0.0f, new_pos));
    }

    // Atlas/Genesis jewel socket allocation redirect: signature scan + fail-closed + selection logic.
    {
        std::vector<uint8_t> sock_buf(0x400, 0xCC);
        const uint8_t get_main_sig[] = {
            0x48, 0x8B, 0x81, 0x20, 0x03, 0x00, 0x00,
            0x48, 0x85, 0xC0,
            0x74, 0x08,
            0x48, 0x8B, 0x80, 0xE0, 0xC2, 0x00, 0x00,
            0xC3,
        };
        const uint8_t call_site_sig[] = {
            0x48, 0x8B, 0xD0,
            0x48, 0x8D, 0x4D, 0xB0,
            0xE8, 0x11, 0x22, 0x33, 0x44,
            0x90,
            0x48, 0x8D, 0x55, 0xB0,
            0x48, 0x8B, 0x4C, 0x24, 0x70,
            0xE8, 0x00, 0x00, 0x00, 0x00, // patched below to target 0x200
            0x0F, 0xB6, 0xD8,
            0x48, 0x8D, 0x4D, 0xB0,
            0xE8, 0x55, 0x66, 0x77, 0x88,
            0x84,
        };
        const uint8_t is_alloc_prologue[] = {
            0x48, 0x89, 0x5C, 0x24, 0x08,
            0x55, 0x56, 0x57,
            0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
        };
        std::memcpy(sock_buf.data() + 0x40, get_main_sig, sizeof(get_main_sig));
        std::memcpy(sock_buf.data() + 0x100, call_site_sig, sizeof(call_site_sig));
        std::memcpy(sock_buf.data() + 0x200, is_alloc_prologue, sizeof(is_alloc_prologue));
        const uint8_t base_is_alloc_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20,
            0x48, 0x83, 0x3A, 0x00, 0x48, 0x8B, 0xFA, 0x48, 0x8B, 0xD9,
            0x74, 0x47, 0x4C, 0x8D, 0x42, 0x10, 0x48, 0x8B, 0x91, 0x80,
            0x01, 0x00, 0x00, 0x48, 0x8B, 0x89, 0x78, 0x01, 0x00, 0x00, 0xE8,
        };
        std::memcpy(sock_buf.data() + 0x280, base_is_alloc_sig, sizeof(base_is_alloc_sig));
        const int32_t rel = static_cast<int32_t>(0x200 - (0x100 + 22 + 5));
        std::memcpy(sock_buf.data() + 0x100 + 22 + 1, &rel, sizeof(rel));

        AtlasJewelSocketLocations sloc{};
        CHECK(find_atlas_jewel_socket_locations(sock_buf.data(), sock_buf.size(), sloc));
        CHECK(sloc.get_main_tree_state_offset == 0x40u);
        CHECK(sloc.is_allocated_offset == 0x200u);
        CHECK(sloc.base_is_allocated_offset == 0x280u);

        // Duplicate signature fails closed.
        auto dup_buf = sock_buf;
        std::memcpy(dup_buf.data() + 0x300, get_main_sig, sizeof(get_main_sig));
        CHECK(!find_atlas_jewel_socket_locations(dup_buf.data(), dup_buf.size(), sloc));

        // Mismatched IsAllocated prologue fails closed.
        auto bad_prologue = sock_buf;
        bad_prologue[0x200] = 0x90;
        CHECK(!find_atlas_jewel_socket_locations(bad_prologue.data(), bad_prologue.size(), sloc));

        // Missing BasePassiveTreeState::IsAllocated fails closed.
        auto bad_base = sock_buf;
        bad_base[0x280] = 0x90;
        CHECK(!find_atlas_jewel_socket_locations(bad_base.data(), bad_base.size(), sloc));

        // select_tree_state_for_node_ref checks.
        std::vector<uint8_t> fake_cd(0xc400, 0);
        int main_tree_obj = 1, atlas_tree_0 = 2, atlas_tree_1 = 3, genesis_tree_obj = 4, other_tree = 5;
        void* p_main    = &main_tree_obj;
        void* p_atlas0  = &atlas_tree_0;
        void* p_atlas1  = &atlas_tree_1;
        void* p_genesis = &genesis_tree_obj;
        std::memcpy(fake_cd.data() + kClientDataMainTreeOffset, &p_main, sizeof(p_main));
        fake_cd[kClientDataActiveAtlasIdxOffset] = 1u;
        std::memcpy(fake_cd.data() + kClientDataAtlasTreesBaseOffset + 0u * kClientDataAtlasTreeStride, &p_atlas0, sizeof(p_atlas0));
        std::memcpy(fake_cd.data() + kClientDataAtlasTreesBaseOffset + 1u * kClientDataAtlasTreeStride, &p_atlas1, sizeof(p_atlas1));
        std::memcpy(fake_cd.data() + kClientDataGenesisTreeOffset, &p_genesis, sizeof(p_genesis));

        std::vector<uint8_t> row_buf(0x100, 0);
        const void* row_ptr = row_buf.data();
        const void* node_ref = &row_ptr;

        // SkillType 0 (Main) -> no redirect.
        uint32_t st = 0;
        std::memcpy(row_buf.data() + kPassiveRowSkillTypeOffset, &st, sizeof(st));
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), p_main) == nullptr);

        // SkillType 1 (Atlas) -> active Atlas preset (idx 1).
        st = kPassiveSkillTypeAtlas;
        std::memcpy(row_buf.data() + kPassiveRowSkillTypeOffset, &st, sizeof(st));
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), p_main) == p_atlas1);

        // Switch active Atlas preset to idx 0.
        fake_cd[kClientDataActiveAtlasIdxOffset] = 0u;
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), p_main) == p_atlas0);

        // Out-of-range active Atlas preset -> fail closed (nullptr).
        fake_cd[kClientDataActiveAtlasIdxOffset] = kClientDataMaxAtlasTreeSlots;
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), p_main) == nullptr);
        fake_cd[kClientDataActiveAtlasIdxOffset] = 1u;

        // SkillType 2 (Genesis) -> Genesis tree.
        st = kPassiveSkillTypeGenesis;
        std::memcpy(row_buf.data() + kPassiveRowSkillTypeOffset, &st, sizeof(st));
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), p_main) == p_genesis);

        // Mismatched / non-main tree_state -> no redirect.
        CHECK(select_tree_state_for_node_ref(&other_tree, node_ref, fake_cd.data(), p_main) == nullptr);
        CHECK(select_tree_state_for_node_ref(p_main, node_ref, fake_cd.data(), &other_tree) == nullptr);
    }

    // 7. Genesis Tree (BrequelSkillTreeCanvas::UpdateNode) lazy JewelSlotUI SetClientData patch.
    {
        const uint8_t update_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x10,
            0x48, 0x89, 0x74, 0x24, 0x18,
            0x55, 0x57, 0x41, 0x56,
            0x48, 0x8B, 0xEC,
            0x48, 0x83, 0xEC, 0x60,
            0x49, 0x8B, 0xD8,
            0x48, 0x8B, 0xF2,
            0x48, 0x8B, 0xF9,
            0x48, 0x83,
        };
        const uint8_t set_cd_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x18,
            0x57,
            0x48, 0x83, 0xEC, 0x20,
            0x48, 0x83, 0xB9, 0x78, 0x07, 0x00, 0x00, 0x00,
            0x48, 0x8B, 0xFA,
            0x48, 0x8B, 0xD9,
            0x0F, 0x84, 0x9C, 0x00, 0x00, 0x00,
            0x48, 0x8B,
        };
        std::vector<uint8_t> code(0x400u, 0xCCu);
        std::memcpy(code.data() + 0x40u, update_sig, sizeof(update_sig));
        std::memcpy(code.data() + 0x180u, set_cd_sig, sizeof(set_cd_sig));

        BrequelJewelSlotLocations loc{};
        CHECK(find_brequel_jewel_slot_locations(code.data(), code.size(), loc));
        CHECK(loc.brequel_update_node_offset == 0x40u);
        CHECK(loc.node_set_client_data_offset == 0x180u);

        // Duplicate signature -> fail closed.
        std::memcpy(code.data() + 0x280u, update_sig, sizeof(update_sig));
        CHECK(!find_brequel_jewel_slot_locations(code.data(), code.size(), loc));

        // Pure helper checks.
        std::vector<uint8_t> fake_canvas(0x700u, 0);
        std::vector<uint8_t> fake_node(0x800u, 0);
        int cd_sentinel = 1;
        int slot_sentinel = 2;
        void* p_cd = &cd_sentinel;
        void* p_slot = &slot_sentinel;
        int32_t slot_idx = 63;
        int32_t no_slot = -1;

        std::memcpy(fake_canvas.data() + kCanvasClientDataOffset, &p_cd, sizeof(p_cd));
        std::memcpy(fake_node.data() + kNodeUiJewelSlotIndexOffset, &slot_idx, sizeof(slot_idx));

        void* out_cd = nullptr;
        CHECK(should_init_brequel_jewel_slot_client_data(fake_canvas.data(), fake_node.data(), out_cd));
        CHECK(out_cd == p_cd);

        // Non-jewel node (slot_idx == -1) -> false.
        std::memcpy(fake_node.data() + kNodeUiJewelSlotIndexOffset, &no_slot, sizeof(no_slot));
        CHECK(!should_init_brequel_jewel_slot_client_data(fake_canvas.data(), fake_node.data(), out_cd));
        std::memcpy(fake_node.data() + kNodeUiJewelSlotIndexOffset, &slot_idx, sizeof(slot_idx));

        // Already has JewelSlotUI -> false.
        std::memcpy(fake_node.data() + kNodeUiJewelSlotPtrOffset, &p_slot, sizeof(p_slot));
        CHECK(!should_init_brequel_jewel_slot_client_data(fake_canvas.data(), fake_node.data(), out_cd));
        void* null_p = nullptr;
        std::memcpy(fake_node.data() + kNodeUiJewelSlotPtrOffset, &null_p, sizeof(null_p));

        // Already has m_clientData -> false.
        std::memcpy(fake_node.data() + kNodeUiClientDataOffset, &p_cd, sizeof(p_cd));
        CHECK(!should_init_brequel_jewel_slot_client_data(fake_canvas.data(), fake_node.data(), out_cd));
        std::memcpy(fake_node.data() + kNodeUiClientDataOffset, &null_p, sizeof(null_p));

        // Canvas has null m_clientData -> false.
        std::memcpy(fake_canvas.data() + kCanvasClientDataOffset, &null_p, sizeof(null_p));
        CHECK(!should_init_brequel_jewel_slot_client_data(fake_canvas.data(), fake_node.data(), out_cd));
    }

    // Genesis Tree jewel pickup bypass (MainInventoryGridUI::SendPickUpItem).
    {
        static constexpr uint8_t send_pickup_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10,
            0x48, 0x89, 0x7C, 0x24, 0x18, 0x55, 0x41, 0x54, 0x41, 0x55,
            0x41, 0x56, 0x41, 0x57, 0x48, 0x8D, 0x6C, 0x24, 0xD0, 0x48,
            0x81, 0xEC, 0x30, 0x01, 0x00, 0x00, 0x41, 0x0F, 0xB7, 0xD8,
            0x44, 0x8B, 0xE2, 0x48, 0x8B, 0xF1, 0x48, 0x8D,
        };
        static constexpr uint8_t get_ui_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10,
            0x48, 0x89, 0x7C, 0x24, 0x18, 0x41, 0x56, 0x48, 0x83, 0xEC,
            0x40, 0x48, 0x8D, 0x4C, 0x24, 0x30, 0xE8, 0xC1, 0xC8, 0xF7,
            0xFF, 0x48,
        };
        static constexpr uint8_t get_base_sig[] = {
            0x48, 0x89, 0x5C, 0x24, 0x18, 0x57, 0x48, 0x83, 0xEC, 0x20,
            0x48, 0x8B, 0xF9, 0x48, 0x83, 0xC1, 0x08, 0xE8, 0x1A, 0x88,
            0xFE, 0xFF, 0x48, 0x8B, 0xD8, 0x4C, 0x8D, 0x44, 0x24, 0x30,
            0x48, 0x8D,
        };
        std::vector<uint8_t> code(0x800u, 0xCCu);
        const size_t send_off = 0x100u;
        const size_t ui_off   = 0x480u;
        const size_t base_off = 0x500u;
        const size_t lookup_target = 0x580u;
        const size_t client_send_target = 0x600u;
        std::memcpy(code.data() + send_off, send_pickup_sig, sizeof(send_pickup_sig));
        std::memcpy(code.data() + ui_off, get_ui_sig, sizeof(get_ui_sig));
        std::memcpy(code.data() + base_off, get_base_sig, sizeof(get_base_sig));

        const size_t lookup_call_off = send_off + 0xA4u;
        const int32_t lookup_rel = static_cast<int32_t>(lookup_target - (lookup_call_off + 5u));
        code[lookup_call_off] = 0xE8u;
        std::memcpy(code.data() + lookup_call_off + 1u, &lookup_rel, sizeof(lookup_rel));

        const size_t client_call_off = send_off + 0x2B5u;
        const int32_t client_rel = static_cast<int32_t>(client_send_target - (client_call_off + 5u));
        code[client_call_off] = 0xE8u;
        std::memcpy(code.data() + client_call_off + 1u, &client_rel, sizeof(client_rel));

        BrequelJewelPickupLocations ploc{};
        CHECK(find_brequel_jewel_pickup_locations(code.data(), code.size(), ploc));
        CHECK(ploc.main_inv_send_pickup_offset == send_off);
        CHECK(ploc.main_inv_lookup_item_offset == lookup_target);
        CHECK(ploc.client_send_pickup_offset == client_send_target);
        CHECK(ploc.get_ingame_ui_offset == ui_off);
        CHECK(ploc.get_base_comp_offset == base_off);

        // Corrupt call opcode -> fail closed.
        code[client_call_off] = 0x90u;
        CHECK(!find_brequel_jewel_pickup_locations(code.data(), code.size(), ploc));

        // BaseItemTypes.Id UTF-16 prefix check.
        auto to_u16 = [](const char* s) {
            std::vector<uint16_t> out;
            while (*s) out.push_back(static_cast<uint16_t>(static_cast<uint8_t>(*s++)));
            out.push_back(0u);
            return out;
        };
        const auto jewel_id = to_u16("Metadata/Items/Jewels/JewelPrismatic");
        const auto fruit_id = to_u16("Metadata/Items/Brequel/BrequelFruit");
        CHECK(is_jewel_base_item_id(jewel_id.data()));
        CHECK(!is_jewel_base_item_id(fruit_id.data()));
        CHECK(!is_jewel_base_item_id(nullptr));
    }

    ++g_tests_passed;
    return 0;
}



int test_atlas_cluster_jewels() {
    using namespace nativemods;

    // An ascendancy wheel bound to the Atlas graph does not take the cluster renderer over; every other control does.
    CHECK(atlas_tracks_renderer(0x1000u, 0u) && atlas_tracks_renderer(0u, 0u));
    CHECK(atlas_tracks_renderer(0x1000u, 0x2000u) && !atlas_tracks_renderer(0x2000u, 0x2000u));
    CHECK(nm_atlas_set_renderer_skip_vtable(nullptr) == NM_ERR_NOT_INITIALIZED);

    {
        int a = 0, b = 0;
        AtlasPendingSync sync;
        std::vector<uint16_t> ids{235};
        const auto old = sync.replace(&a);
        CHECK(sync.publish(&a, old, ids));
        const auto other = sync.replace(&b);
        CHECK(!sync.take(&b, other, 235));
        sync.retire(&a);
        const auto recycled = sync.replace(&a);
        CHECK(!sync.take(&a, old, 235) && !sync.take(&a, recycled, 235));
        ids = {235};
        CHECK(sync.publish(&a, recycled, ids));
        const auto empty = sync.replace(&a);
        CHECK(!sync.publish(&a, recycled, ids));
        CHECK(!sync.take(&a, empty, 235));
        ids = {235};
        CHECK(sync.publish(&b, other, ids));
        CHECK(sync.take(&b, other, 235) && !sync.take(&b, other, 235));
        sync.retire(nullptr);
        CHECK(sync.revision(&b) == 0);

        const uint16_t repeated[]{50000, 235, 235, 50000, 234};
        std::vector<uint16_t> allocated;
        for (int pass = 0; pass < 2; ++pass) {
            std::vector<uint16_t> stock, clusters;
            atlas_partition_ids(repeated, std::size(repeated), [](auto id) { return id == 50000; }, stock, clusters);
            allocated = stock;
            for (auto id : clusters) allocated.insert(std::lower_bound(allocated.begin(), allocated.end(), id), id);
            CHECK((allocated == std::vector<uint16_t>{234, 235, 50000}));
            CHECK(10 - allocated.size() == 7);
        }
        CHECK(std::erase(allocated, 50000) == 1 && allocated.size() == 2);

        void* edge[]{&a, &b};
        void* edges[257]{};
        std::fill_n(edges, 257, static_cast<void*>(edge));
        auto visit = [&](void* node) { return node == &b; };
        CHECK(atlas_visit_edges(edges, edges + 256, 1, visit));
        CHECK(!atlas_visit_edges(edges, edges + 257, 1, visit));
        edges[1] = nullptr;
        CHECK(!atlas_visit_edges(edges, edges + 2, 1, visit));

        AtlasAttachment attached;
        int adds = 0;
        attached.bind(&a, &b, [] { return false; });
        attached.bind(&a, &b, [&] { ++adds; return true; });
        attached.bind(&a, &b, [&] { ++adds; return true; });
        CHECK(adds == 1);
        attached.bind(&a, &a, [] { return false; });
        attached.bind(&a, &b, [&] { ++adds; return true; });
        attached.bind(&a, &b, [&] { ++adds; return true; });
        CHECK(adds == 2);
        CHECK(atlas_unspent_points(INT32_MIN, 1, 0) == 0);
        CHECK(atlas_unspent_points(INT32_MAX, 0, 1) == 0);
        CHECK(atlas_unspent_points(2, 0, -1) == 0);
        CHECK(atlas_unspent_points(1, 1, 0) == 0);
        CHECK(atlas_unspent_points(5, 3, 1) == 3);

        uint8_t flag = 7;
        void* owner = &a;
        CHECK(!atlas_retry_build(owner, flag, &b, [] { return 0; }));
        CHECK(owner == &a && flag == 7);
        CHECK(!atlas_retry_build(owner, flag, &b, []() -> uint8_t { throw SimulatedMsvcException("build"); }));
        CHECK(owner == &a && flag == 7);
        int destroys = 0;
        atlas_visit_owned([] { throw SimulatedMsvcException("callback"); }, [&] { ++destroys; });
        CHECK(destroys == 1);

        alignas(void*) uint8_t bytes[65 * sizeof(void*)]{};
        CHECK(!atlas_valid_span(bytes, bytes + 3, 2, 4096));
        CHECK(!atlas_valid_span(bytes + 1, bytes + 3, 2, 4096));
        CHECK(!atlas_valid_span(bytes, bytes + sizeof(bytes), sizeof(void*), 64));
        CHECK(atlas_valid_span(bytes, bytes + 64 * sizeof(void*), sizeof(void*), 64));
    }
    const std::vector<uint16_t> alloc = {234, 235, 29045, 50000};
    CHECK(atlas_allocated_contains(alloc.data(), alloc.data() + alloc.size(), 234));
    CHECK(atlas_allocated_contains(alloc.data(), alloc.data() + alloc.size(), 50000));
    CHECK(!atlas_allocated_contains(alloc.data(), alloc.data() + alloc.size(), 236));
    CHECK(!atlas_allocated_contains(nullptr, nullptr, 234));

    const uint16_t nb_entry[] = {50000, 235};
    const uint16_t nb_next[]  = {235, 237};
    const uint16_t nb_far[]   = {237, 238};
    CHECK(!atlas_can_allocate_cluster_node(alloc.data(), alloc.data() + alloc.size(), 5, 234, nb_entry, 2));
    CHECK(!atlas_can_allocate_cluster_node(alloc.data(), alloc.data() + alloc.size(), 0, 236, nb_next, 2));
    CHECK(atlas_can_allocate_cluster_node(alloc.data(), alloc.data() + alloc.size(), 2, 236, nb_next, 2));
    CHECK(!atlas_can_allocate_cluster_node(alloc.data(), alloc.data() + alloc.size(), 2, 239, nb_far, 2));

    auto ring_neighbors = [](uint16_t id, std::vector<AtlasClusterNeighbor>& out) {
        if (id == 234) {
            out.push_back({50000, false});
            out.push_back({235, true});
            out.push_back({236, true});
        } else if (id == 235) {
            out.push_back({234, true});
            out.push_back({236, true});
        } else if (id == 236) {
            out.push_back({235, true});
            out.push_back({234, true});
        }
        return true;
    };
    CHECK(atlas_can_refund_cluster_node(alloc.data(), alloc.data() + alloc.size(), 235, ring_neighbors));
    CHECK(!atlas_can_refund_cluster_node(alloc.data(), alloc.data() + alloc.size(), 234, ring_neighbors));
    const std::vector<uint16_t> single = {234, 50000};
    CHECK(!atlas_can_refund_cluster_node(single.data(), single.data() + single.size(), 234,
        [](uint16_t, auto&) { return false; }));
    CHECK(!atlas_can_refund_static_node({234, 235}, 234, [](uint16_t, auto&, bool&) { return false; }));
    CHECK(atlas_can_refund_cluster_node(single.data(), single.data() + single.size(), 234, ring_neighbors));
    const std::vector<uint16_t> cycle = {234, 235, 236, 50000};
    CHECK(atlas_can_refund_cluster_node(cycle.data(), cycle.data() + cycle.size(), 235, ring_neighbors));
    CHECK(atlas_can_refund_cluster_node(cycle.data(), cycle.data() + cycle.size(), 236, ring_neighbors));
    CHECK(!atlas_can_refund_cluster_node(cycle.data(), cycle.data() + cycle.size(), 234, ring_neighbors));

    CHECK(atlas_should_block_socket_refund(true, true));
    CHECK(!atlas_should_block_socket_refund(true, false));
    CHECK(!atlas_should_block_socket_refund(false, true));

    // Nested cluster socket refund guard (Case 2).
    {
        int cg_large = 0, cg_medium = 0;
        const std::vector<AtlasClusterNodeNeighbor> same_cg_only = {
            {true, &cg_large},
            {false, nullptr},
        };
        const std::vector<AtlasClusterNodeNeighbor> with_child_cg = {
            {true, &cg_large},
            {true, &cg_medium},
        };
        const std::vector<AtlasClusterNodeNeighbor> with_unknown_cg = {
            {true, &cg_large},
            {true, nullptr},
        };
        // Cluster jewel socket with a child/foreign cluster neighbor is blocked.
        CHECK(atlas_should_block_nested_socket_refund(true, &cg_large, with_child_cg));
        CHECK(atlas_should_block_nested_socket_refund(true, &cg_large, with_unknown_cg));
        // Empty cluster jewel socket (only same-cg and/or static neighbors) is allowed.
        CHECK(!atlas_should_block_nested_socket_refund(true, &cg_large, same_cg_only));
        CHECK(!atlas_should_block_nested_socket_refund(true, &cg_large, {}));
        // Ordinary cluster notable/small node is never blocked by the nested socket guard.
        CHECK(!atlas_should_block_nested_socket_refund(false, &cg_large, with_child_cg));
        // Missing owner cg returns false from the pure predicate (caller fails closed).
        CHECK(!atlas_should_block_nested_socket_refund(true, nullptr, with_child_cg));
        // Connectivity still decides for empty socket / ordinary node.
        const std::vector<uint16_t> nested_empty = {234, 235, 50000};
        auto nested_empty_nb = [](uint16_t id, std::vector<AtlasClusterNeighbor>& out) {
            if (id == 234) {
                out.push_back({50000, false});
                out.push_back({235, true});
            } else if (id == 235) {
                out.push_back({234, true});
            }
            return true;
        };
        CHECK(atlas_can_refund_cluster_node(nested_empty.data(), nested_empty.data() + nested_empty.size(), 235, nested_empty_nb));
        CHECK(!atlas_can_refund_cluster_node(nested_empty.data(), nested_empty.data() + nested_empty.size(), 234, nested_empty_nb));
    }

    int dummy_main = 0, dummy_atlas = 0;
    CHECK(atlas_cluster_filter_matches_view(&dummy_atlas, &dummy_atlas));
    CHECK(!atlas_cluster_filter_matches_view(&dummy_main, &dummy_atlas));
    CHECK(!atlas_cluster_filter_matches_view(nullptr, &dummy_atlas));

    // Pending replay ownership vs attached-view matching (Live39).
    int owner_graph = 0, active_graph = 0, other_graph = 0;
    CHECK(atlas_cluster_owner_matches_atlas(&active_graph, &active_graph, nullptr, nullptr));
    CHECK(atlas_cluster_owner_matches_atlas(&owner_graph, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_cluster_owner_matches_atlas(&owner_graph, &active_graph, &dummy_main, &dummy_atlas));
    CHECK(!atlas_cluster_owner_matches_atlas(&owner_graph, &active_graph, nullptr, &dummy_atlas));
    CHECK(!atlas_cluster_owner_matches_atlas(nullptr, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_cluster_owner_matches_atlas(&owner_graph, nullptr, &dummy_atlas, &dummy_atlas));
    CHECK(atlas_replay_matches(&active_graph, nullptr, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_replay_matches(&owner_graph, nullptr, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(atlas_replay_matches(&owner_graph, &active_graph, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_replay_matches(&owner_graph, &other_graph, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_replay_matches(&owner_graph, &active_graph, &active_graph, &dummy_main, &dummy_atlas));
    CHECK(!atlas_replay_matches(nullptr, &active_graph, &active_graph, &dummy_atlas, &dummy_atlas));
    CHECK(!atlas_replay_matches(&owner_graph, &active_graph, nullptr, &dummy_atlas, &dummy_atlas));

    // Multi-socket Atlas cluster slots (>= 60) validated renderer-clone detach fallback.
    int direct_r = 0, tracked_r = 0, atlas_obj = 0, clone_graph = 0, other_clone = 0;
    // Direct validated renderer wins for any slot.
    CHECK(atlas_select_detach_renderer(&direct_r, 59u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &direct_r);
    CHECK(atlas_select_detach_renderer(&direct_r, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &direct_r);
    // Slots 60, 61, 62 fall back to tracked renderer only when bound clone matches and is validated.
    CHECK(atlas_is_cluster_detach_clone_slot(60u));
    CHECK(atlas_is_cluster_detach_clone_slot(61u));
    CHECK(atlas_is_cluster_detach_clone_slot(62u));
    CHECK(!atlas_is_cluster_detach_clone_slot(11u));
    CHECK(!atlas_is_cluster_detach_clone_slot(59u));
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    CHECK(atlas_select_detach_renderer(nullptr, 61u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    CHECK(atlas_select_detach_renderer(nullptr, 62u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    // In-session re-socket live helper uses the same multi-socket validated clone fallback.
    CHECK(atlas_select_live_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    CHECK(atlas_select_live_renderer(nullptr, 61u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    CHECK(atlas_select_live_renderer(nullptr, 62u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &tracked_r);
    CHECK(atlas_select_live_renderer(&direct_r, 59u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == &direct_r);
    CHECK(atlas_select_live_renderer(nullptr, 11u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_live_renderer(nullptr, 59u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_live_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &other_clone, &clone_graph, true) == nullptr);
    CHECK(atlas_select_live_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, false) == nullptr);
    // Negative controls: stock main-tree slots (11, 59), missing atlas/tracked/bound, mismatched clone, or invalid clone.
    CHECK(atlas_select_detach_renderer(nullptr, 11u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, 59u, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, nullptr, &tracked_r, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, nullptr, &clone_graph, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, nullptr, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &other_clone, &clone_graph, true) == nullptr);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, &clone_graph, false) == nullptr);

    // Atomic AtlasBindingState: clone retirement, owner-gated clear, and attach rotation immunity.
    int atlas_a = 0, atlas_b = 0, psg_a = 0, psg_b = 0, rend_a = 0, rend_b = 0;
    AtlasBindingState binding;
    binding.set_main_psg(&psg_b);
    binding.bind_renderer_atlas(&rend_b, &atlas_b);
    bool needs_attach = false;
    CHECK(binding.begin_attach(&rend_b, &atlas_b, needs_attach));
    CHECK(needs_attach);
    CHECK(binding.finish_attach_if_owner(&rend_b, &atlas_b, true, &clone_graph));
    auto snap = binding.snapshot();
    CHECK(snap.active_atlas == &atlas_b);
    CHECK(snap.main_psg == &psg_b);
    CHECK(snap.atlas_renderer == &rend_b);
    CHECK(snap.control_bound == &clone_graph);
    CHECK(snap.attached_rend == &rend_b);
    CHECK(snap.attached_graph == &atlas_b);

    // Clone graph destruction retires control_bound even when clone != active_atlas.
    CHECK(!binding.retire_atlas(&other_clone));
    CHECK(binding.snapshot().control_bound == &clone_graph);
    CHECK(!binding.retire_atlas(&clone_graph));
    snap = binding.snapshot();
    CHECK(snap.control_bound == nullptr);
    CHECK(snap.active_atlas == &atlas_b);
    CHECK(snap.atlas_renderer == &rend_b);
    CHECK(atlas_select_detach_renderer(nullptr, kAtlasClusterDetachCloneSlot, &atlas_obj, &tracked_r, &clone_graph, snap.control_bound, true) == nullptr);

    // Re-arm control_bound and verify owner-gated clear preserves rotated binding.
    CHECK(binding.begin_attach(&rend_b, &atlas_b, needs_attach));
    CHECK(!needs_attach);
    CHECK(binding.finish_attach_if_owner(&rend_b, &atlas_b, false, &clone_graph));
    CHECK(!binding.clear_if_owner(&atlas_a, nullptr, nullptr));
    CHECK(!binding.clear_if_owner(nullptr, &psg_a, nullptr));
    CHECK(!binding.clear_if_owner(nullptr, nullptr, &rend_a));
    snap = binding.snapshot();
    CHECK(snap.atlas_renderer == &rend_b);
    CHECK(snap.control_bound == &clone_graph);
    CHECK(snap.attached_rend == &rend_b);
    CHECK(snap.attached_graph == &atlas_b);

    // Stale finish_attach_if_owner after binding rotation must not overwrite the new binding.
    CHECK(!binding.finish_attach_if_owner(&rend_a, &atlas_a, true, &other_clone));
    snap = binding.snapshot();
    CHECK(snap.atlas_renderer == &rend_b);
    CHECK(snap.control_bound == &clone_graph);
    CHECK(snap.attached_rend == &rend_b);
    CHECK(snap.attached_graph == &atlas_b);

    // Matching owner clears all renderer fields atomically.
    CHECK(binding.clear_if_owner(&atlas_b, &psg_b, &rend_b));
    snap = binding.snapshot();
    CHECK(snap.atlas_renderer == nullptr);
    CHECK(snap.control_bound == nullptr);
    CHECK(snap.attached_rend == nullptr);
    CHECK(snap.attached_graph == nullptr);
    CHECK(snap.active_atlas == &atlas_b);
    CHECK(snap.main_psg == &psg_b);

    // retire_atlas(active_atlas) clears active_atlas and renderer state together.
    binding.bind_renderer_atlas(&rend_b, &atlas_b);
    CHECK(binding.retire_atlas(&atlas_b));
    snap = binding.snapshot();
    CHECK(snap.active_atlas == nullptr);
    CHECK(snap.atlas_renderer == nullptr);
    CHECK(snap.main_psg == &psg_b);

    // Per-graph remove isolation runs all remaining graphs even when index 0 faults,
    // while renderer invalidation stops further remove calls.
    int remove_calls = 0;
    CHECK(atlas_remove_all_guarded(3, [&](size_t) { ++remove_calls; }, [] { return true; }));
    CHECK(remove_calls == 3);
    int seen_after_fault = 0;
    CHECK(!atlas_remove_all_guarded(
        3,
        [&](size_t i) {
            if (i == 0) throw SimulatedMsvcException("remove0");
            ++seen_after_fault;
        },
        [] { return true; }));
    CHECK(seen_after_fault == 2);
    bool renderer_valid = true;
    int seen_before_stop = 0;
    CHECK(!atlas_remove_all_guarded(
        3,
        [&](size_t i) {
            ++seen_before_stop;
            if (i == 0) renderer_valid = false;
        },
        [&] { return renderer_valid; }));
    CHECK(seen_before_stop == 1);

    // Teardown node-map validation (guards Graph_RemoveClusterGraph 0x996D40 AV on dying renderer+0x1438).
    {
        struct SyntheticNodeMapEntry {
            SyntheticNodeMapEntry* next = nullptr;
            SyntheticNodeMapEntry* prev = nullptr;
            uint32_t key = 0;
            uint32_t pad = 0;
            void* ui_node = nullptr;
        };
        std::vector<uint8_t> rend_buf(0x1440, 0);
        SyntheticNodeMapEntry head{};
        SyntheticNodeMapEntry n1{};
        SyntheticNodeMapEntry dead{};
        const auto all_readable = [](const void* p, size_t n) noexcept { return p != nullptr && n > 0; };
        const auto reject_dead = [&](const void* p, size_t n) noexcept {
            return p != nullptr && n > 0 && p != &dead;
        };

        // Null renderer or null head.
        CHECK(!atlas_renderer_node_map_readable(nullptr, all_readable));
        CHECK(!atlas_renderer_node_map_readable(rend_buf.data(), all_readable));

        // Empty self-linked sentinel is readable.
        head.next = &head;
        auto* head_ptr = &head;
        std::memcpy(rend_buf.data() + kRendererNodeMapHeadOffset, &head_ptr, sizeof(void*));
        CHECK(atlas_renderer_node_map_readable(rend_buf.data(), all_readable));

        // Valid 1-entry circular list; verify exact 0x20 byte length checked on entries.
        head.next = &n1;
        n1.next = &head;
        size_t entry_checked_bytes = 0;
        const auto record_entry_size = [&](const void* p, size_t n) noexcept {
            if (p == &n1) entry_checked_bytes = n;
            return p != nullptr && n > 0;
        };
        CHECK(atlas_renderer_node_map_readable(rend_buf.data(), record_entry_size));
        CHECK(entry_checked_bytes == kRendererNodeMapUiNodeOffset + sizeof(void*));
        CHECK(entry_checked_bytes == 0x20);

        // Non-head cycle hitting kMaxRendererNodeMapEntries fails closed.
        SyntheticNodeMapEntry n2{};
        n1.next = &n2;
        n2.next = &n1;
        size_t cycle_entry_checks = 0;
        const auto count_entry_checks = [&](const void* p, size_t n) noexcept {
            if (p == &n1 || p == &n2) ++cycle_entry_checks;
            return p != nullptr && n > 0;
        };
        CHECK(!atlas_renderer_node_map_readable(rend_buf.data(), count_entry_checks));
        CHECK(cycle_entry_checks == kMaxRendererNodeMapEntries);

        // Null next pointer fails closed.
        n1.next = nullptr;
        CHECK(!atlas_renderer_node_map_readable(rend_buf.data(), all_readable));

        // Dangling/unreadable entry fails closed before Graph_RemoveClusterGraph dereferences [rbx+0x10].
        head.next = &dead;
        dead.next = &head;
        CHECK(!atlas_renderer_node_map_readable(rend_buf.data(), reject_dead));

        // Unreadable head fails closed.
        const auto reject_head = [&](const void* p, size_t n) noexcept {
            return p != nullptr && n > 0 && p != &head;
        };
        CHECK(!atlas_renderer_node_map_readable(rend_buf.data(), reject_head));
    }

    CHECK(atlas_should_flip_cluster_group_bg(1, 3));
    CHECK(atlas_should_flip_cluster_group_bg(1, 7));
    CHECK(!atlas_should_flip_cluster_group_bg(0, 3));
    CHECK(!atlas_should_flip_cluster_group_bg(0, 7));
    CHECK(!atlas_should_flip_cluster_group_bg(1, 0));
    CHECK(!atlas_should_flip_cluster_group_bg(1, 2));
    CHECK(!atlas_should_flip_cluster_group_bg(1, 8));

    // Hover-map stale node pruning (Atlas cluster medallion-click UAF 0x009a0cab).
    {
        struct SyntheticNodeMapEntry {
            SyntheticNodeMapEntry* next = nullptr;
            SyntheticNodeMapEntry* prev = nullptr;
            uint32_t key = 0;
            uint32_t pad = 0;
            void* ui_node = nullptr;
        };
        static_assert(offsetof(SyntheticNodeMapEntry, key) == kRendererNodeMapKeyOffset);
        static_assert(offsetof(SyntheticNodeMapEntry, ui_node) == kRendererNodeMapUiNodeOffset);

        struct SyntheticHoverEntry {
            SyntheticHoverEntry* next = nullptr;
            SyntheticHoverEntry* prev = nullptr;
            uint32_t key = 0;
            uint32_t pad = 0;
            void** vec_begin = nullptr;
            void** vec_end = nullptr;
            void** vec_cap = nullptr;
        };
        static_assert(offsetof(SyntheticHoverEntry, vec_begin) == kRendererHoverMapVecBeginOffset);
        static_assert(offsetof(SyntheticHoverEntry, vec_end) == kRendererHoverMapVecEndOffset);

        struct SyntheticCgNodeEntry {
            uint64_t a = 0;
            void* graph_node = nullptr;
            uint64_t c = 0;
        };
        static_assert(sizeof(SyntheticCgNodeEntry) == kClusterGraphNodeEntryStride);
        static_assert(offsetof(SyntheticCgNodeEntry, graph_node) == kClusterGraphNodePtrOffset);

        auto always_writable = [](const void*, size_t) noexcept { return true; };
        auto read_id = [](void* gn, uint32_t& out_id) noexcept {
            out_id = *static_cast<const uint32_t*>(gn);
            return true;
        };

        // Null inputs are safe no-ops.
        CHECK(atlas_prune_cluster_nodes_from_hover_map(nullptr, nullptr, read_id, always_writable) == 0u);

        uint32_t id10 = 10u;
        uint32_t id20 = 20u;
        SyntheticCgNodeEntry cg_nodes[2] = {{0, &id10, 0}, {0, &id20, 0}};
        std::vector<uint8_t> cg_buf(0x40, 0);
        *reinterpret_cast<SyntheticCgNodeEntry**>(cg_buf.data() + kClusterGraphNodesBeginOffset) = cg_nodes;
        *reinterpret_cast<SyntheticCgNodeEntry**>(cg_buf.data() + kClusterGraphNodesEndOffset) = cg_nodes + 2;

        int ui_a = 1, ui_b = 2, ui_other1 = 3, ui_other2 = 4;
        SyntheticNodeMapEntry node_head{};
        SyntheticNodeMapEntry node_10{nullptr, nullptr, 10u, 0u, &ui_a};
        SyntheticNodeMapEntry node_20{nullptr, nullptr, 20u, 0u, &ui_b};
        SyntheticNodeMapEntry node_99{nullptr, nullptr, 99u, 0u, &ui_other1};
        node_head.next = &node_10;
        node_10.next = &node_20;
        node_20.next = &node_99;
        node_99.next = &node_head;

        void* vec1[4] = {&ui_other1, &ui_a, &ui_b, &ui_other2};
        void* vec2[1] = {&ui_a};
        SyntheticHoverEntry hover_head{};
        SyntheticHoverEntry hover_1{nullptr, nullptr, 100u, 0u, vec1, vec1 + 4, vec1 + 4};
        SyntheticHoverEntry hover_2{nullptr, nullptr, 200u, 0u, vec2, vec2 + 1, vec2 + 1};
        SyntheticHoverEntry hover_empty{nullptr, nullptr, 300u, 0u, nullptr, nullptr, nullptr};
        SyntheticHoverEntry hover_inverted{nullptr, nullptr, 400u, 0u, vec1 + 2, vec1 + 1, vec1 + 4};
        hover_head.next = &hover_1;
        hover_1.next = &hover_2;
        hover_2.next = &hover_empty;
        hover_empty.next = &hover_inverted;
        hover_inverted.next = &hover_head;

        std::vector<uint8_t> rend_buf(0x1500, 0);
        *reinterpret_cast<SyntheticNodeMapEntry**>(rend_buf.data() + kRendererNodeMapHeadOffset) = &node_head;
        *reinterpret_cast<SyntheticHoverEntry**>(rend_buf.data() + kRendererHoverMapHeadOffset) = &hover_head;

        // Read-only write check leaves vectors untouched.
        auto never_writable = [](const void*, size_t) noexcept { return false; };
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, never_writable) == 0u);
        CHECK(hover_1.vec_end == vec1 + 4);
        CHECK(hover_2.vec_end == vec2 + 1);

        // Normal prune removes ui_a and ui_b in-place, preserves unrelated nodes, and skips empty/inverted spans.
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 3u);
        CHECK(hover_1.vec_end == vec1 + 2);
        CHECK(vec1[0] == &ui_other1 && vec1[1] == &ui_other2);
        CHECK(hover_2.vec_end == vec2);
        CHECK(hover_empty.vec_begin == nullptr && hover_empty.vec_end == nullptr);
        CHECK(hover_inverted.vec_begin == vec1 + 2 && hover_inverted.vec_end == vec1 + 1);

        // Second prune is an idempotent no-op.
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 0u);

        // Cyclic node map and hover map terminate cleanly at loop caps.
        SyntheticNodeMapEntry node_cyc{};
        node_cyc.next = &node_cyc;
        node_cyc.key = 10u;
        node_cyc.ui_node = &ui_a;
        node_head.next = &node_cyc;
        SyntheticHoverEntry hover_cyc{};
        hover_cyc.next = &hover_cyc;
        hover_cyc.vec_begin = nullptr;
        hover_cyc.vec_end = nullptr;
        hover_head.next = &hover_cyc;
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 0u);

        // Duplicate ui_node pointers across node-map entries and within the same hover vector are all removed.
        SyntheticNodeMapEntry dup_10a{nullptr, nullptr, 10u, 0u, &ui_a};
        SyntheticNodeMapEntry dup_10b{nullptr, nullptr, 10u, 0u, &ui_a};
        node_head.next = &dup_10a;
        dup_10a.next = &dup_10b;
        dup_10b.next = &node_head;
        void* dup_vec[3] = {&ui_a, &ui_other1, &ui_a};
        SyntheticHoverEntry hover_dup{nullptr, nullptr, 500u, 0u, dup_vec, dup_vec + 3, dup_vec + 3};
        hover_head.next = &hover_dup;
        hover_dup.next = &hover_head;
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 2u);
        CHECK(hover_dup.vec_end == dup_vec + 1);
        CHECK(dup_vec[0] == &ui_other1);

        // Non-matching hover-map buckets must NOT invoke is_writable() (avoids VirtualQuery storm).
        void* clean_vec[2] = {&ui_other1, &ui_other2};
        SyntheticHoverEntry hover_clean{nullptr, nullptr, 501u, 0u, clean_vec, clean_vec + 2, clean_vec + 2};
        hover_head.next = &hover_clean;
        hover_clean.next = &hover_head;
        size_t writable_calls = 0;
        auto counting_writable = [&](const void*, size_t) noexcept {
            ++writable_calls;
            return true;
        };
        CHECK(atlas_prune_cluster_nodes_from_hover_map(rend_buf.data(), cg_buf.data(), read_id, counting_writable) == 0u);
        CHECK(writable_calls == 0u);

        // Ground-truth renderer+0x1438 cluster presence check (prevents duplicate AddClusterGraph across renderers).
        CHECK(!atlas_renderer_has_cluster_graph(nullptr, nullptr, read_id));
        CHECK(atlas_renderer_has_cluster_graph(rend_buf.data(), cg_buf.data(), read_id));
        dup_10a.ui_node = nullptr;
        dup_10b.ui_node = nullptr;
        CHECK(!atlas_renderer_has_cluster_graph(rend_buf.data(), cg_buf.data(), read_id));

        // renderer+0x6D0 jewel-socket vector prune: removes ALL matching entries (including duplicates)
        // so Graph_RemoveClusterGraph cannot leave a dangling nested socket for GetAbsPos(NULL).
        struct SyntheticJewelSocketEntry {
            void* node;
            float x;
            float y;
        };
        static_assert(sizeof(SyntheticJewelSocketEntry) == kRendererJewelSocketEntryStride);
        uint32_t id10_alias = 10u;
        uint32_t id99 = 99u;
        SyntheticJewelSocketEntry sockets[4] = {
            {&id10, 1.0f, 2.0f},
            {&id99, 3.0f, 4.0f},
            {&id10_alias, 5.0f, 6.0f},
            {&id20, 7.0f, 8.0f},
        };
        *reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsBeginOffset) = sockets;
        *reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsEndOffset) = sockets + 4;
        CHECK(atlas_prune_cluster_nodes_from_jewel_sockets(nullptr, nullptr, read_id, always_writable) == 0u);
        CHECK(atlas_prune_cluster_nodes_from_jewel_sockets(rend_buf.data(), cg_buf.data(), read_id, never_writable) == 0u);
        CHECK(*reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsEndOffset) == sockets + 4);
        CHECK(atlas_prune_cluster_nodes_from_jewel_sockets(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 3u);
        CHECK(*reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsEndOffset) == sockets + 1);
        CHECK(sockets[0].node == &id99);
        CHECK(atlas_prune_cluster_nodes_from_jewel_sockets(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 0u);
        // Inverted span is ignored safely.
        *reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsBeginOffset) = sockets + 2;
        *reinterpret_cast<SyntheticJewelSocketEntry**>(rend_buf.data() + kRendererJewelSocketsEndOffset) = sockets + 1;
        CHECK(atlas_prune_cluster_nodes_from_jewel_sockets(rend_buf.data(), cg_buf.data(), read_id, always_writable) == 0u);
    }

    // Bug C: slot-60 stale control_bound recovery on detach, dtor unbind predicate, and begin_attach preserving control_bound.
    {
        int r_direct = 0, r_tracked = 0, g_bound = 0, g_active = 0, g_other = 0;
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  &r_direct, 59u, &r_tracked, &g_bound, true) == &r_direct);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, kAtlasClusterDetachCloneSlot, &r_tracked, &g_bound, true) == &r_tracked);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, 61u, &r_tracked, &g_bound, true) == &r_tracked);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, 62u, &r_tracked, &g_bound, true) == &r_tracked);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, kAtlasClusterDetachCloneSlot, &r_tracked, &g_bound, false) == nullptr);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, 11u, &r_tracked, &g_bound, true) == nullptr);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, 59u, &r_tracked, &g_bound, true) == nullptr);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, kAtlasClusterDetachCloneSlot, nullptr, &g_bound, true) == nullptr);
        CHECK(atlas_select_detach_renderer_with_stale_control(
                  nullptr, kAtlasClusterDetachCloneSlot, &r_tracked, nullptr, true) == nullptr);

        AtlasBindingSnapshot dtor_snap{};
        dtor_snap.active_atlas  = &g_active;
        dtor_snap.control_bound = &g_bound;
        CHECK(atlas_should_unbind_on_dtor(&g_active, dtor_snap));
        CHECK(atlas_should_unbind_on_dtor(&g_bound, dtor_snap));
        CHECK(!atlas_should_unbind_on_dtor(&g_other, dtor_snap));
        CHECK(!atlas_should_unbind_on_dtor(nullptr, dtor_snap));

        // begin_attach must not clobber control_bound to nullptr if the attach fails before finish_attach_if_owner.
        AtlasBindingState attach_state;
        attach_state.bind_renderer_atlas(&r_tracked, &g_active);
        bool needs_attach_flag = false;
        CHECK(attach_state.begin_attach(&r_tracked, &g_active, needs_attach_flag));
        CHECK(needs_attach_flag);
        CHECK(attach_state.finish_attach_if_owner(&r_tracked, &g_active, true, &g_bound));
        CHECK(attach_state.snapshot().control_bound == &g_bound);
        CHECK(attach_state.begin_attach(&r_tracked, &g_active, needs_attach_flag));
        CHECK(!needs_attach_flag);
        CHECK(attach_state.snapshot().control_bound == &g_bound);

        // Overflow / negative bounds for atlas_unspent_points.
        CHECK(atlas_unspent_points(INT32_MAX, 0, INT32_MAX) == 0);
        CHECK(atlas_unspent_points(0, INT32_MAX, 0) == 0);
        CHECK(atlas_unspent_points(-5, 0, 10) == 0);
        CHECK(atlas_unspent_points(10, -1, 0) == 0);
        CHECK(atlas_unspent_points(0, 0, 5) == 5);

        // Bug A: jewel-socket allocation feedback redirect gating.
        CHECK(atlas_should_redirect_jewel_socket_feedback(1, 1));
        CHECK(atlas_should_redirect_jewel_socket_feedback(1, 2));
        CHECK(!atlas_should_redirect_jewel_socket_feedback(1, 0)); // normal Atlas node
        CHECK(!atlas_should_redirect_jewel_socket_feedback(0, 1)); // regular tree jewel socket
        CHECK(!atlas_should_redirect_jewel_socket_feedback(0, 0)); // regular tree normal node
        CHECK(!atlas_should_redirect_jewel_socket_feedback(2, 1)); // non-Atlas SkillType

        // M5 Bug 1: preserve active Atlas renderer staggered OnNodeAllocated queue across preset swaps.
        {
            uint8_t rend_a[kGraphRendererStaggeredOffset + 8]{};
            uint8_t rend_b[kGraphRendererStaggeredOffset + 8]{};
            void* q_a = rend_a + kGraphRendererStaggeredOffset;
            void* q_b = rend_b + kGraphRendererStaggeredOffset;
            CHECK(atlas_should_skip_clear_staggered_anims(true, rend_a, q_a));
            CHECK(!atlas_should_skip_clear_staggered_anims(false, rend_a, q_a));
            CHECK(!atlas_should_skip_clear_staggered_anims(true, rend_a, q_b));
            CHECK(!atlas_should_skip_clear_staggered_anims(true, rend_a, rend_a + kGraphRendererStaggeredOffset - 1));
            CHECK(!atlas_should_skip_clear_staggered_anims(true, nullptr, q_a));
            CHECK(!atlas_should_skip_clear_staggered_anims(true, rend_a, nullptr));
        }

        // Bug A: in-place MSVC wstring rewrite for Atlas jewel-socket sound feedback.
        {
            const std::wstring_view expected_ws =
                L"Audio/Sound Effects/UI/Atlas/AtlasPassiveTree/AtlasPassiveTravel.ogg";
            const std::wstring_view repl_ws =
                L"Audio/Sound Effects/UI/PassiveTree/PassiveTreeJewel.ogg";
            auto writable_all = [](const void*, size_t) noexcept { return true; };

            wchar_t buf[80]{};
            std::wmemcpy(buf, expected_ws.data(), expected_ws.size());
            buf[expected_ws.size()] = L'\0';
            AtlasMsvcWstring ws{};
            ws.ptr  = buf;
            ws.size = expected_ws.size();
            ws.cap  = 79;

            // Exact match rewrites in-place and preserves cap.
            CHECK(atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));
            CHECK(ws.size == repl_ws.size());
            CHECK(ws.cap == 79);
            CHECK(std::wstring_view(ws.ptr, ws.size) == repl_ws);
            CHECK(ws.ptr[ws.size] == L'\0');

            // Shorter/longer size mismatch rejected.
            ws.size = expected_ws.size() - 1;
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));
            ws.size = expected_ws.size() + 1;
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));

            // Replacement longer than expected rejected.
            std::wmemcpy(buf, expected_ws.data(), expected_ws.size());
            ws.size = expected_ws.size();
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(
                &ws, expected_ws, L"Audio/Sound Effects/UI/Atlas/AtlasPassiveTree/AtlasPassiveTravelExtra.ogg", writable_all));

            // SSO / small cap rejected.
            ws.cap = 7;
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));
            ws.cap = expected_ws.size() - 1;
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));

            // Non-matching content rejected.
            ws.cap = 79;
            std::wmemcpy(buf, expected_ws.data(), expected_ws.size());
            buf[0] = L'X';
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));

            // Null ptr / null ws / non-writable rejected.
            ws.ptr = nullptr;
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(&ws, expected_ws, repl_ws, writable_all));
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(nullptr, expected_ws, repl_ws, writable_all));
            ws.ptr = buf;
            std::wmemcpy(buf, expected_ws.data(), expected_ws.size());
            CHECK(!atlas_rewrite_msvc_wstring_if_shorter(
                &ws, expected_ws, repl_ws, [](const void*, size_t) noexcept { return false; }));
        }
        // Live67 SetGraph Atlas duplicate-edge leak & duplicate Live AddClusterGraph prevention.
        {
            int rend = 0, other_rend = 0, atlas1 = 0, atlas2 = 0, cg1 = 0, cg2 = 0;
            void* rend_bound = nullptr;
            AtlasBindingState state;
            int live_edges = 0;

            CHECK(!atlas_should_unbind_on_set_graph(nullptr, &atlas1, nullptr, state.snapshot()));
            CHECK(!atlas_should_unbind_on_set_graph(&rend, &atlas1, rend_bound, state.snapshot()));

            // Helper simulating detour_graph_set_graph for (renderer, graph), where orig is a no-op
            // when rend_bound == graph.
            auto sim_set_graph = [&](void* r, void* g) -> int {
                if (atlas_should_unbind_on_set_graph(r, g, rend_bound, state.snapshot())) {
                    if (state.is_cg_attached(r, &cg1)) {
                        live_edges -= 18;
                        CHECK(state.mark_cg_detached(r, &cg1));
                    }
                    CHECK(state.clear_if_owner(nullptr, nullptr, r));
                }
                // Simulate Graph_SetGraph (0x1409955c0): no-op if bound_graph == graph.
                if (r == &rend && rend_bound != g) {
                    rend_bound = g;
                }
                if (!g) {
                    state.clear_if_owner(nullptr, nullptr, r);
                    return 0;
                }
                state.bind_renderer_atlas(r, g);
                bool needs = false;
                CHECK(state.begin_attach(r, g, needs));
                if (needs && !state.is_cg_attached(r, &cg1)) {
                    live_edges += 18;
                    CHECK(state.mark_cg_attached(r, &cg1));
                }
                CHECK(state.finish_attach_if_owner(r, g, needs, g));
                return 0;
            };

            // Initial SetGraph Atlas attaches cg1 once (18 edges).
            CHECK(sim_set_graph(&rend, &atlas1) == 0);
            // Same-graph SetGraph is a no-op or clone-swap in Graph_SetGraph: must NOT detach,
            // even when renderer+0x728 holds a newly allocated clone pointer != &atlas1.
            int atlas1_clone = 0;
            CHECK(!atlas_should_unbind_on_set_graph(&rend, &atlas1, rend_bound, state.snapshot()));
            CHECK(!atlas_should_unbind_on_set_graph(&rend, &atlas1, &atlas1_clone, state.snapshot()));
            // Different-graph or null SetGraph MUST detach.
            CHECK(atlas_should_unbind_on_set_graph(&rend, &atlas2, rend_bound, state.snapshot()));
            CHECK(atlas_should_unbind_on_set_graph(&rend, &atlas2, &atlas1_clone, state.snapshot()));
            CHECK(atlas_should_unbind_on_set_graph(&rend, nullptr, rend_bound, state.snapshot()));
            CHECK(!atlas_should_unbind_on_set_graph(&other_rend, &atlas2, rend_bound, state.snapshot()));
            CHECK(!atlas_should_unbind_on_set_graph(&other_rend, nullptr, rend_bound, state.snapshot()));
            CHECK(state.is_cg_attached(&rend, &cg1));
            CHECK(!state.is_cg_attached(&other_rend, &cg1));
            CHECK(!state.mark_cg_attached(&other_rend, &cg2));
            CHECK(!state.mark_cg_attached(&rend, &cg1)); // duplicate rejected
            CHECK(state.attached_cg_count() == 1u);
            CHECK(live_edges == 18);

            // Duplicate Live AddClusterGraph for already-attached cg1 detaches first and re-adds once.
            if (state.is_cg_attached(&rend, &cg1)) {
                live_edges -= 18;
                CHECK(state.mark_cg_detached(&rend, &cg1));
            }
            live_edges += 18;
            CHECK(state.mark_cg_attached(&rend, &cg1));
            CHECK(state.attached_cg_count() == 1u);
            CHECK(live_edges == 18);

            // Repeated same-graph SetGraph Atlas never detaches or climbs past 18 edges.
            for (int i = 0; i < 5; ++i) {
                CHECK(sim_set_graph(&rend, &atlas1) == 0);
                CHECK(state.attached_cg_count() == 1u);
                CHECK(state.is_cg_attached(&rend, &cg1));
                CHECK(live_edges == 18);
            }

            // Switching to a different graph or null detaches active state cleanly.
            CHECK(sim_set_graph(&rend, &atlas2) == 0);
            CHECK(state.attached_cg_count() == 1u);
            CHECK(live_edges == 18);
            CHECK(sim_set_graph(&rend, nullptr) == 0);
            CHECK(state.attached_cg_count() == 0u);
            CHECK(live_edges == 0);

            // Re-attach on atlas1 for remaining checks.
            CHECK(sim_set_graph(&rend, &atlas1) == 0);
            CHECK(state.attached_cg_count() == 1u);
            CHECK(live_edges == 18);

            // Second cg attaches/detaches independently, and retire_atlas clears tracking.
            CHECK(state.mark_cg_attached(&rend, &cg2));
            CHECK(state.attached_cg_count() == 2u);
            CHECK(state.mark_cg_detached(&rend, &cg1));
            CHECK(!state.is_cg_attached(&rend, &cg1));
            CHECK(state.is_cg_attached(&rend, &cg2));
            CHECK(state.attached_cg_count() == 1u);
            CHECK(state.retire_atlas(&atlas1));
            CHECK(state.attached_cg_count() == 0u);
            CHECK(!state.is_cg_attached(&rend, &cg2));

            // reset() clears attached cluster graphs.
            state.bind_renderer_atlas(&rend, &atlas1);
            CHECK(state.mark_cg_attached(&rend, &cg1));
            CHECK(state.attached_cg_count() == 1u);
            state.reset();
            CHECK(state.attached_cg_count() == 0u);
            CHECK(!state.is_cg_attached(&rend, &cg1));

            // bind_renderer_atlas() clears attached cluster graphs on atlas or renderer switch,
            // and preserves them when rebinding the same (renderer, atlas) pair.
            state.bind_renderer_atlas(&rend, &atlas1);
            CHECK(state.mark_cg_attached(&rend, &cg1));
            state.bind_renderer_atlas(&rend, &atlas1);
            CHECK(state.attached_cg_count() == 1u);
            CHECK(state.is_cg_attached(&rend, &cg1));
            state.bind_renderer_atlas(&rend, &atlas2);
            CHECK(state.attached_cg_count() == 0u);
            CHECK(!state.is_cg_attached(&rend, &cg1));
            CHECK(state.mark_cg_attached(&rend, &cg2));
            state.bind_renderer_atlas(&other_rend, &atlas2);
            CHECK(state.attached_cg_count() == 0u);
            CHECK(!state.is_cg_attached(&other_rend, &cg2));

            // kMaxAttachedClusterGraphs (256) capacity boundary.
            state.reset();
            state.bind_renderer_atlas(&rend, &atlas1);
            int cgs[kMaxAttachedClusterGraphs + 1]{};
            for (size_t i = 0; i < kMaxAttachedClusterGraphs; ++i) {
                CHECK(state.mark_cg_attached(&rend, &cgs[i]));
            }
            CHECK(state.attached_cg_count() == kMaxAttachedClusterGraphs);
            CHECK(!state.mark_cg_attached(&rend, &cgs[kMaxAttachedClusterGraphs]));
            CHECK(state.attached_cg_count() == kMaxAttachedClusterGraphs);
            CHECK(state.mark_cg_detached(&rend, &cgs[0]));
            CHECK(state.attached_cg_count() == kMaxAttachedClusterGraphs - 1u);
            CHECK(state.mark_cg_attached(&rend, &cgs[kMaxAttachedClusterGraphs]));
            CHECK(state.attached_cg_count() == kMaxAttachedClusterGraphs);
            CHECK(state.is_cg_attached(&rend, &cgs[kMaxAttachedClusterGraphs]));
            state.reset();

            // clear_if_owner matches attached_rend when atlas_renderer differs, without clobbering atlas_renderer.
            state.bind_renderer_atlas(&rend, &atlas1);
            bool needs = false;
            CHECK(state.begin_attach(&rend, &atlas1, needs));
            CHECK(state.finish_attach_if_owner(&rend, &atlas1, true, &atlas1));
            state.bind_renderer_atlas(&other_rend, &atlas2);
            CHECK(atlas_should_unbind_on_set_graph(&rend, &atlas2, &atlas1, state.snapshot()));
            CHECK(atlas_should_unbind_on_set_graph(&rend, nullptr, &atlas1, state.snapshot()));
            CHECK(!atlas_should_unbind_on_set_graph(&rend, &atlas1, &atlas1, state.snapshot()));
            CHECK(state.clear_if_owner(nullptr, nullptr, &rend));
            CHECK(state.snapshot().atlas_renderer == &other_rend);
            CHECK(state.snapshot().attached_rend == nullptr);
            CHECK(state.snapshot().attached_graph == nullptr);
            CHECK(!atlas_should_unbind_on_set_graph(&rend, &atlas2, &atlas1, state.snapshot()));
        }
    }

    atlas_cluster_on_area_loading_enter();

    // Cross-tree jewel socket compatibility predicate (Inventory::CanPlaceItem).
    {
        // All 4 cross-tree combinations for cluster jewels.
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, true));   // (Atlas socket, Atlas cluster) -> allow
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, false)); // (Atlas socket, regular cluster) -> reject
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, false));   // (Regular socket, regular cluster) -> allow
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, true));   // (Regular socket, Atlas cluster) -> reject

        // Normal (non-cluster) jewels pass through untouched on all socket types.
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, false, false));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, false, false));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeGenesis, false, false));

        // Genesis sockets (SkillType == 2) pass through untouched for all cluster jewels.
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeGenesis, true, false));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeGenesis, true, true));

        // Atlas vs regular Voices theme/marker recognition.
        const bool atlas_voices_by_skill_type = atlas_is_atlas_cluster_jewel(true, kPassiveSkillTypeAtlasVal, L"voices_unique", false);
        const bool atlas_voices_by_prefix     = atlas_is_atlas_cluster_jewel(true, kPassiveSkillTypeRegular, L"atlas_voices_unique", false);
        const bool atlas_voices_by_marker     = atlas_is_atlas_cluster_jewel(false, kPassiveSkillTypeRegular, nullptr, true);
        const bool regular_voices             = atlas_is_atlas_cluster_jewel(false, kPassiveSkillTypeRegular, nullptr, false);
        const bool regular_cluster_theme      = atlas_is_atlas_cluster_jewel(true, kPassiveSkillTypeRegular, L"affliction_axe_damage", false);

        CHECK(atlas_voices_by_skill_type);
        CHECK(atlas_voices_by_prefix);
        CHECK(atlas_voices_by_marker);
        CHECK(!regular_voices);
        CHECK(!regular_cluster_theme);

        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, atlas_voices_by_skill_type));
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, atlas_voices_by_skill_type));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, atlas_voices_by_prefix));
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, atlas_voices_by_prefix));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, atlas_voices_by_marker));
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, atlas_voices_by_marker));
        CHECK(!atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeAtlasVal, true, regular_voices));
        CHECK(atlas_check_cross_tree_jewel_socket(kPassiveSkillTypeRegular, true, regular_voices));

        // Verified 1-based Stats.dat IDs passed to LocalStats+0x18 vtbl[0] (GetStat).
        // Marker stat ID defaults to 0 (disabled) so stock stat 11115 is never misclassified.
        CHECK(kClusterJewelThemeStatId == 11079u);
        CHECK(kAtlasJewelMarkerStatId == 0u);

        // R4 Finding #2: fail-closed CanPlaceItem predicate.
        // (a) cls_ok == false on non-Genesis socket -> reject.
        CHECK(atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeRegular, false, false, false));
        CHECK(atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeAtlasVal, false, false, false));
        CHECK(atlas_should_reject_can_place_jewel(false, kPassiveSkillTypeRegular, false, false, false));
        // (b) regular cluster jewel with unreadable socket -> reject.
        CHECK(atlas_should_reject_can_place_jewel(false, kPassiveSkillTypeRegular, true, true, false));
        // (c) atlas cluster jewel with unreadable socket -> reject.
        CHECK(atlas_should_reject_can_place_jewel(false, kPassiveSkillTypeRegular, true, true, true));
        // (d) normal jewel (successfully classified): allowed on regular/unreadable socket, rejected on Atlas socket (Core LE#2579 Items.cs:686).
        CHECK(!atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeRegular, true, false, false));
        CHECK(atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeAtlasVal, true, false, false));
        CHECK(!atlas_should_reject_can_place_jewel(false, kPassiveSkillTypeRegular, true, false, false));
        // Genesis socket remains allowed even if cls_ok == false.
        CHECK(!atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeGenesis, false, false, false));
        CHECK(!atlas_should_reject_can_place_jewel(true, kPassiveSkillTypeGenesis, true, true, true));

        // R4 Finding #3: slot >= 60 build action when owner is already Atlas vs non-Atlas.
        CHECK(atlas_cluster_build_action(59u, false, false, false) == AtlasClusterBuildAction::CallOrig);
        CHECK(atlas_cluster_build_action(60u, true, false, false) == AtlasClusterBuildAction::CallOrig);
        CHECK(atlas_cluster_build_action(60u, true, false, true) == AtlasClusterBuildAction::CallOrig);
        CHECK(atlas_cluster_build_action(60u, false, true, true) == AtlasClusterBuildAction::RetryWithAtlas);
        CHECK(atlas_cluster_build_action(60u, false, false, false) == AtlasClusterBuildAction::FailClosed);
        CHECK(atlas_cluster_build_action(60u, false, true, false) == AtlasClusterBuildAction::FailClosed);
    }

    HookEngine engine;
    CHECK(!install_atlas_cluster_hooks(NM_BUILD_UNKNOWN, 0x140000000ULL, engine));
    CHECK(!install_atlas_cluster_hooks(NM_BUILD_3_29_3C_327984, 0x140000000ULL, engine));
    CHECK(!install_atlas_cluster_hooks(NM_BUILD_3_29_3D_328228, 0, engine));
    uninstall_atlas_cluster_hooks(&engine);

    // Item 3: HookBatch<N>::install preserves State::Retry across rollback when add() overflows and remove() fails.
    {
        HookBatch<1> batch;
        int remove_calls = 0;
        int reset_calls = 0;
        auto remove_fn = [&](nm_hook_handle_t h) {
            ++remove_calls;
            return h != 2; // fail removal of overflowing handle 2, succeed on handle 1
        };
        auto reset_fn = [&] { ++reset_calls; };
        bool added1 = false;
        bool added2 = true;
        const bool ok = batch.install(
            [&](auto&& add) {
                added1 = add(1);
                added2 = add(2); // overflows N=1, remove(2) fails -> State::Retry
                return false;
            },
            remove_fn,
            reset_fn);
        CHECK(added1);
        CHECK(!added2);
        CHECK(!ok);
        CHECK(!batch.ready());
        // A second install must NOT succeed because State::Retry was preserved (not clobbered to Idle).
        bool second_armed = false;
        const bool ok2 = batch.install(
            [&](auto&&) {
                second_armed = true;
                return true;
            },
            remove_fn,
            reset_fn);
        CHECK(!ok2);
        CHECK(!second_armed);
        CHECK(remove_calls >= 2);
    }

    // Item 20/24: ScopedUint32Swap preserves concurrent delta on restore.
    {
        uint32_t field = 10u;
        {
            ScopedUint32Swap swap(&field, 5u);
            CHECK(swap.swapped());
            CHECK(field == 5u);
            field = 7u; // concurrent +2 update
        }
        CHECK(field == 12u);

        uint32_t field_unchanged = 10u;
        {
            ScopedUint32Swap swap(&field_unchanged, 5u);
            CHECK(field_unchanged == 5u);
        }
        CHECK(field_unchanged == 10u);
    }

    ++g_tests_passed;
    return 0;
}

int test_atlas_cluster_registration_api() {
    using namespace nativemods;

    // Reset to clean state and verify fail-closed before initialization.
    atlas_cluster_reset_registrations();
    CHECK(nm_atlas_cluster_register_also_grant(10u, 20u) == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_cluster_clear_also_grants() == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("src_", "dst_") == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_cluster_clear_empty_node_rewrites() == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_cluster_set_marker_stat_id(999u) == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == 0u);

    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ULL, 0x10000u, nullptr) == NM_OK);

    // Defaults: empty rule tables, marker defaults to kAtlasJewelMarkerStatId.
    CHECK(atlas_cluster_also_grant_count() == 0u);
    CHECK(atlas_cluster_empty_node_rewrite_count() == 0u);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == kAtlasJewelMarkerStatId);

    // Also-grant validation, upsert, snapshot copy, clear.
    CHECK(nm_atlas_cluster_register_also_grant(0u, 100u) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_also_grant(100u, 0u) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_also_grant(100u, 100u) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_also_grant(500u, 1500u) == NM_OK);
    CHECK(nm_atlas_cluster_register_also_grant(501u, 1501u) == NM_OK);
    CHECK(atlas_cluster_also_grant_count() == 2u);
    // Upsert existing key: moves updated entry to the back (deterministic last-writer-wins order).
    CHECK(nm_atlas_cluster_register_also_grant(500u, 2500u) == NM_OK);
    CHECK(atlas_cluster_also_grant_count() == 2u);
    std::vector<AtlasAlsoGrantPair> pairs;
    CHECK(atlas_cluster_copy_also_grant_pairs(pairs) == 2u);
    CHECK(pairs[0].reused_stat_id == 501u && pairs[0].target_stat_id == 1501u);
    CHECK(pairs[1].reused_stat_id == 500u && pairs[1].target_stat_id == 2500u);

    // Repeated re-registration of the same reused_stat_id does not grow size and keeps latest target.
    for (uint32_t i = 0; i < 1000u; ++i) {
        CHECK(nm_atlas_cluster_register_also_grant(501u, 3000u + i) == NM_OK);
    }
    CHECK(atlas_cluster_also_grant_count() == 2u);
    CHECK(atlas_cluster_copy_also_grant_pairs(pairs) == 2u);
    CHECK(pairs[0].reused_stat_id == 500u && pairs[0].target_stat_id == 2500u);
    CHECK(pairs[1].reused_stat_id == 501u && pairs[1].target_stat_id == 3999u);

    // Also-grants are unbounded (matching Core LE#2579 ordered registration semantics).
    CHECK(nm_atlas_cluster_clear_also_grants() == NM_OK);
    for (uint32_t i = 1; i <= 300u; ++i) {
        CHECK(nm_atlas_cluster_register_also_grant(i, i + 10000u) == NM_OK);
    }
    CHECK(atlas_cluster_also_grant_count() == 300u);
    CHECK(nm_atlas_cluster_clear_also_grants() == NM_OK);
    CHECK(atlas_cluster_also_grant_count() == 0u);

    // Empty-node rewrite validation (null, empty, too long, invalid UTF-8).
    CHECK(nm_atlas_cluster_register_empty_node_rewrite(nullptr, "target_node") == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("src_", nullptr) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("", "target_node") == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("src_", "") == NM_ERR_INVALID_ARG);
    std::string too_long(kMaxAtlasNodeIdChars + 1, 'a');
    CHECK(nm_atlas_cluster_register_empty_node_rewrite(too_long.c_str(), "target") == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("src_", too_long.c_str()) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("\xFF\xFE", "target") == NM_ERR_INVALID_ARG);
    // Non-BMP UTF-8 length cap counts UTF-16 code units on all platforms (65 emojis = 130 > 128).
    std::string too_many_emojis;
    too_many_emojis.reserve(65u * 4u);
    for (size_t i = 0; i < 65u; ++i) {
        too_many_emojis.append("\xF0\x9F\x98\x80");
    }
    CHECK(nm_atlas_cluster_register_empty_node_rewrite(too_many_emojis.c_str(), "target") == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("src_", too_many_emojis.c_str()) == NM_ERR_INVALID_ARG);
    // 64 emojis = 128 UTF-16 code units fits the cap exactly.
    std::string max_emojis = too_many_emojis.substr(0, 64u * 4u);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite(max_emojis.c_str(), "target") == NM_OK);
    // Odd UTF-16 boundary: 127 ASCII bytes + 1 4-byte emoji (129 > 128 UTF-16 code units).
    std::string odd_utf16_overflow(127u, 'a');
    odd_utf16_overflow.append("\xF0\x9F\x98\x80");
    CHECK(nm_atlas_cluster_register_empty_node_rewrite(odd_utf16_overflow.c_str(), "target") == NM_ERR_INVALID_ARG);
    // Valid prefix followed by a UTF-16 surrogate (U+D800).
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("a\xED\xA0\x80", "target") == NM_ERR_INVALID_ARG);
    // Truncated multi-byte sequence at the NUL terminator.
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("a\xC2", "target") == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_cluster_clear_empty_node_rewrites() == NM_OK);

    // Prefix matching, longest-prefix-wins, upsert, bounds cap.
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("empty_", "generic_target") == NM_OK);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("empty_special_", "special_target") == NM_OK);
    std::wstring matched;
    CHECK(atlas_cluster_match_empty_node_rewrite(L"empty_01", 8, matched));
    CHECK(matched == L"generic_target");
    CHECK(atlas_cluster_match_empty_node_rewrite(L"empty_special_01", 16, matched));
    CHECK(matched == L"special_target");
    CHECK(!atlas_cluster_match_empty_node_rewrite(L"other_01", 8, matched));
    // Upsert.
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("empty_special_", "updated_target") == NM_OK);
    CHECK(atlas_cluster_empty_node_rewrite_count() == 2u);
    CHECK(atlas_cluster_match_empty_node_rewrite(L"empty_special_01", 16, matched));
    CHECK(matched == L"updated_target");

    // Empty-node rewrite bounds cap.
    CHECK(nm_atlas_cluster_clear_empty_node_rewrites() == NM_OK);
    for (size_t i = 0; i < kMaxAtlasEmptyNodeRewrites; ++i) {
        std::string key = "rule_" + std::to_string(i) + "_";
        CHECK(nm_atlas_cluster_register_empty_node_rewrite(key.c_str(), "dst") == NM_OK);
    }
    CHECK(atlas_cluster_empty_node_rewrite_count() == kMaxAtlasEmptyNodeRewrites);
    CHECK(nm_atlas_cluster_register_empty_node_rewrite("overflow_", "dst") == NM_ERR_QUEUE_FULL);
    CHECK(nm_atlas_cluster_clear_empty_node_rewrites() == NM_OK);
    CHECK(atlas_cluster_empty_node_rewrite_count() == 0u);

    // Marker stat ID stacking & 0 no-op (matching Core LE#2579 SetMarkerStatId semantics).
    CHECK(nm_atlas_cluster_set_marker_stat_id(12345u) == NM_OK);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == 12345u);
    CHECK(nm_atlas_cluster_set_marker_stat_id(0u) == NM_OK);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == 12345u);
    CHECK(nm_atlas_cluster_set_marker_stat_id(54321u) == NM_OK);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == 54321u);
    atlas_cluster_remove_marker_stat_id(54321u);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == 12345u);
    atlas_cluster_remove_marker_stat_id(12345u);
    CHECK(nm_atlas_cluster_get_marker_stat_id() == kAtlasJewelMarkerStatId);

    // Multi-threaded stress check.
    {
        std::atomic<bool> ok{true};
        std::vector<std::thread> threads;
        for (int t = 0; t < 4; ++t) {
            threads.emplace_back([&, t]() {
                for (uint32_t i = 1; i <= 50; ++i) {
                    const uint32_t key = static_cast<uint32_t>(t * 100) + i;
                    auto st = nm_atlas_cluster_register_also_grant(key, key + 5000u);
                    if (st != NM_OK) ok.store(false);
                    std::vector<AtlasAlsoGrantPair> tmp;
                    (void)atlas_cluster_copy_also_grant_pairs(tmp);
                    std::wstring out;
                    (void)atlas_cluster_match_empty_node_rewrite(L"empty_01", 8, out);
                    (void)nm_atlas_cluster_set_marker_stat_id(key);
                    (void)nm_atlas_cluster_get_marker_stat_id();
                }
            });
        }
        for (auto& th : threads) th.join();
        CHECK(ok.load());
    }

    // Shutdown resets registrations back to clean defaults.
    CHECK(nm_shutdown() == NM_OK);
    CHECK(atlas_cluster_also_grant_count() == 0u);
    CHECK(atlas_cluster_empty_node_rewrite_count() == 0u);
    CHECK(atlas_cluster_get_marker_stat_id() == kAtlasJewelMarkerStatId);

    ++g_tests_passed;
    return 0;
}

int test_atlas_cluster_hardening_guards() {
    using namespace nativemods;

    // 1. atlas_cluster_copy_also_grant_pairs snapshots registered pairs into vector.
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ULL, 0x10000u, nullptr) == NM_OK);
    CHECK(nm_atlas_cluster_register_also_grant(101u, 202u) == NM_OK);
    std::vector<AtlasAlsoGrantPair> buf;
    CHECK(atlas_cluster_copy_also_grant_pairs(buf) == 1u);
    CHECK(buf.size() == 1u && buf[0].reused_stat_id == 101u && buf[0].target_stat_id == 202u);
    CHECK(nm_shutdown() == NM_OK);

    // 2. atlas_cg_is_atlas_slot fails closed on null, unreadable, and non-Atlas slot (< 60).
    uint8_t fake_cg[0x60]{};
    auto always_ok = [](const void*, size_t) { return true; };
    auto always_bad = [](const void*, size_t) { return false; };
    CHECK(!atlas_cg_is_atlas_slot(nullptr, 0x58, always_ok));
    CHECK(!atlas_cg_is_atlas_slot(fake_cg, 0x58, always_bad));
    *reinterpret_cast<uint32_t*>(fake_cg + 0x58) = 59u;
    CHECK(!atlas_cg_is_atlas_slot(fake_cg, 0x58, always_ok));
    *reinterpret_cast<uint32_t*>(fake_cg + 0x58) = 60u;
    CHECK(atlas_cg_is_atlas_slot(fake_cg, 0x58, always_ok));

    // 3. ScopedRestore restores state on both normal exit and thrown exception.
    int val = 10;
    {
        ScopedRestore restore([&] { val = 10; });
        val = 42;
    }
    CHECK(val == 10);
    try {
        ScopedRestore restore([&] { val = 10; });
        val = 99;
        throw std::runtime_error("boom");
    } catch (const std::runtime_error&) {
    }
    CHECK(val == 10);

    // 4. HookBatch<N>::install enforces capacity bounds, removes the overflowing handle, and rolls back.
    HookBatch<1> batch;
    std::vector<nm_hook_handle_t> removed_handles;
    int reset_calls = 0;
    const bool installed = batch.install(
        [](auto add) { return add(static_cast<nm_hook_handle_t>(1u)) &&
                              add(static_cast<nm_hook_handle_t>(2u)); },
        [&](nm_hook_handle_t h) { removed_handles.push_back(h); return true; },
        [&] { ++reset_calls; });
    CHECK(!installed);
    CHECK(!batch.ready());
    CHECK(removed_handles.size() == 2u);
    CHECK(removed_handles[0] == static_cast<nm_hook_handle_t>(2u));
    CHECK(removed_handles[1] == static_cast<nm_hook_handle_t>(1u));
    CHECK(reset_calls == 1);

    // 5. atlas_cluster_has_nested_child ignores null/self, detects direct child, fails closed on error.
    int dummy_root = 1;
    int dummy_child = 2;
    CHECK(!atlas_cluster_has_nested_child(nullptr, [](void*, void**, size_t, size_t& n) { n = 0; return true; }));
    CHECK(!atlas_cluster_has_nested_child(&dummy_root, [&](void*, void** out, size_t, size_t& n) {
        out[0] = nullptr;
        out[1] = &dummy_root;
        n = 2;
        return true;
    }));
    CHECK(atlas_cluster_has_nested_child(&dummy_root, [&](void*, void** out, size_t, size_t& n) {
        out[0] = &dummy_child;
        n = 1;
        return true;
    }));
    CHECK(atlas_cluster_has_nested_child(&dummy_root, [](void*, void**, size_t, size_t&) {
        return false;
    }));

    ++g_tests_passed;
    return 0;
}

int test_atlas_central_widgets_registry_and_abi() {
    using namespace nativemods;

    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ULL, 0x10000u, nullptr) == NM_OK);

    // Zero hardcoded widgets by default!
    CHECK(atlas_widget_registry_count() == 0u);
    CHECK(atlas_widget_registry_snapshot().empty());
    CHECK(!atlas_widget_dispatch_click(1u));

    // Invalid descriptors rejected fail-closed.
    nm_atlas_widget_desc_t bad{};
    uint32_t wid = 0;
    CHECK(nm_atlas_widget_register(nullptr, &wid) == NM_ERR_INVALID_ARG);
    CHECK(nm_atlas_widget_register(&bad, &wid) == NM_ERR_INVALID_ARG);
    bad.struct_size = sizeof(bad);
    bad.kind = 999u;
    CHECK(nm_atlas_widget_register(&bad, &wid) == NM_ERR_INVALID_ARG);
    bad.kind = NM_ATLAS_WIDGET_BEACON;
    CHECK(nm_atlas_widget_register(&bad, nullptr) == NM_ERR_INVALID_ARG);

    // Register a beacon widget via C ABI.
    nm_atlas_widget_desc_t beacon{};
    beacon.struct_size = sizeof(beacon);
    beacon.kind = NM_ATLAS_WIDGET_BEACON;
    beacon.progress = 3;
    beacon.max_progress = 10;
    beacon.is_active = 0;
    beacon.offset_x = -80.0f;
    beacon.offset_y = 24.0f;
    std::snprintf(beacon.title, sizeof(beacon.title), "Custom Beacon");
    std::snprintf(beacon.tooltip, sizeof(beacon.tooltip), "Track custom boss maps");
    std::snprintf(beacon.active_tooltip, sizeof(beacon.active_tooltip), "Active: boss witnessing maps");

    uint32_t beacon_id = 0;
    const uint64_t gen0 = atlas_widget_registry_generation();
    CHECK(nm_atlas_widget_register(&beacon, &beacon_id) == NM_OK);
    CHECK(beacon_id != 0u);
    CHECK(atlas_widget_registry_count() == 1u);
    CHECK(atlas_widget_registry_generation() == gen0 + 1u);

    const auto half = atlas_progress(100, 200);
    CHECK(half.count == 100 && half.fill == 0.5f);
    CHECK(atlas_progress(0, 0).fill == 0.0f && atlas_progress(0, 200).fill == 0.0f);
    CHECK(atlas_progress(201, 200).fill == 1.0f);

#if defined(_WIN32)
    auto* pages = static_cast<uint8_t*>(VirtualAlloc(nullptr, 8192, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHECK(pages);
    auto* tracker = pages + 4096 - 0x328;
    *reinterpret_cast<void**>(pages + 0x2d8) = pages + 4096;
    DWORD previous = 0;
    CHECK(VirtualProtect(pages + 4096, 4096, PAGE_READONLY, &previous));
    CHECK(!atlas_beacon_writable(pages));
    CHECK(VirtualProtect(pages + 4096, 4096, PAGE_READWRITE | PAGE_GUARD, &previous));
    CHECK(!atlas_supply_game_state(tracker, pages));
    CHECK(!*reinterpret_cast<void**>(tracker + 0x308));
    CHECK(VirtualProtect(pages + 4096, 4096, PAGE_READWRITE, &previous));
    CHECK(atlas_beacon_writable(pages) && atlas_supply_game_state(tracker, pages));
    CHECK(*reinterpret_cast<void**>(tracker + 0x308) == pages && tracker[0x328] == 1);
    CHECK(VirtualFree(pages, 0, MEM_RELEASE));
#endif

    auto failed = beacon;
    failed.progress = 8;
    std::snprintf(failed.title, sizeof(failed.title), "Changed");
    std::memset(failed.tooltip, 'x', sizeof(failed.tooltip) - 1);
    t_fail_alloc_in = 0; // Short title fits inline, long tooltip needs storage.
    const auto status = nm_atlas_widget_update(beacon_id, &failed);
    t_fail_alloc_in = -1;
    CHECK(status == NM_ERR_ALLOC_FAILED && atlas_widget_registry_generation() == gen0 + 1u);

    // Register a counter plaque widget via C ABI.
    nm_atlas_widget_desc_t counter{};
    counter.struct_size = sizeof(counter);
    counter.kind = NM_ATLAS_WIDGET_COUNTER;
    counter.offset_x = 0.0f;
    counter.offset_y = 90.0f;
    std::snprintf(counter.text, sizeof(counter.text), "4/12");
    std::snprintf(counter.tooltip, sizeof(counter.tooltip), "Bonus objectives completed");

    uint32_t counter_id = 0;
    CHECK(nm_atlas_widget_register(&counter, &counter_id) == NM_OK);
    CHECK(counter_id != 0u && counter_id != beacon_id);
    CHECK(atlas_widget_registry_count() == 2u);

    const auto unchanged = atlas_widget_registry_snapshot().front();
    CHECK(unchanged.widget_id == beacon_id && unchanged.progress == beacon.progress);
    CHECK(unchanged.title == beacon.title && unchanged.tooltip == beacon.tooltip);

    // Update beacon progress & active state.
    beacon.progress = 10;
    beacon.is_active = 1;
    CHECK(nm_atlas_widget_update(beacon_id, &beacon) == NM_OK);
    CHECK(nm_atlas_widget_update(999999u, &beacon) == NM_ERR_NOT_FOUND);
    const auto snap = atlas_widget_registry_snapshot();
    CHECK(snap.size() == 2u);
    CHECK(snap[0].widget_id == beacon_id && snap[0].progress == 10 && snap[0].is_active);
    CHECK(snap[1].widget_id == counter_id && snap[1].text == "4/12");

    // Click callback dispatch.
    struct ClickState { uint32_t last_id = 0; int count = 0; } click_state{};
    auto on_click = [](uint32_t id, void* ud) {
        auto* st = static_cast<ClickState*>(ud);
        st->last_id = id;
        st->count++;
    };
    CHECK(nm_atlas_widget_set_click_callback(+on_click, &click_state) == NM_OK);
    CHECK(!atlas_widget_dispatch_click(counter_id));
    CHECK(atlas_widget_dispatch_click(beacon_id));
    CHECK(click_state.last_id == beacon_id && click_state.count == 1);
    CHECK(!atlas_widget_dispatch_click(999999u));

    // Unregister one, then clear all.
    CHECK(nm_atlas_widget_unregister(beacon_id) == NM_OK);
    CHECK(nm_atlas_widget_unregister(beacon_id) == NM_ERR_NOT_FOUND);
    CHECK(atlas_widget_registry_count() == 1u);
    CHECK(!atlas_widget_dispatch_click(beacon_id));

    CHECK(nm_atlas_widget_clear_all() == NM_OK);
    CHECK(atlas_widget_registry_count() == 0u);

    // UTF-8 -> UTF-16LE conversion sanity (ASCII, multi-byte, surrogate boundary, invalid sequences).
    CHECK(utf8_to_u16_bounded("Atlas 3/7") == u"Atlas 3/7");
    CHECK(utf8_to_u16_bounded("abcdefgh", 4u) == u"abcd");
    // 2-byte (é = U+00E9), 3-byte (漢 = U+6F22), 4-byte (🔥 = U+1F525 -> D83D DD25).
    CHECK(utf8_to_u16_bounded("\xC3\xA9\xE6\xBC\xA2\xF0\x9F\x94\xA5", 16u) ==
          std::u16string({0x00E9u, 0x6F22u, 0xD83Du, 0xDD25u}));
    // Never emit a lone high surrogate when max_code_units lands mid-surrogate-pair.
    CHECK(utf8_to_u16_bounded("A\xF0\x9F\x94\xA5", 2u) == u"A");
    CHECK(utf8_to_u16_bounded("A\xF0\x9F\x94\xA5", 3u) ==
          std::u16string({u'A', 0xD83Du, 0xDD25u}));
    // Invalid sequences: lone continuation, overlong 2-byte NUL, truncated 3-byte, UTF-8 surrogate (U+D800), >U+10FFFF.
    CHECK(utf8_to_u16_bounded(std::string("a\x80" "b", 3u), 16u) ==
          std::u16string({u'a', 0xFFFDu, u'b'}));
    CHECK(utf8_to_u16_bounded(std::string("\xC0\x80", 2u), 16u) ==
          std::u16string({0xFFFDu, 0xFFFDu}));
    CHECK(utf8_to_u16_bounded(std::string("\xE6\xBC", 2u), 16u) ==
          std::u16string({0xFFFDu, 0xFFFDu}));
    CHECK(utf8_to_u16_bounded(std::string("\xED\xA0\x80", 3u), 16u) ==
          std::u16string({0xFFFDu, 0xFFFDu, 0xFFFDu}));
    CHECK(utf8_to_u16_bounded(std::string("\xF4\x90\x80\x80", 4u), 16u) ==
          std::u16string({0xFFFDu, 0xFFFDu, 0xFFFDu, 0xFFFDu}));

    // Fail-closed build gate & empty pattern check.
    CHECK(nm_atlas_widgets_is_ready() == 0u);
    AtlasWidgetsPatchLocations loc{};
    CHECK(!find_atlas_widgets_patch_locations(nullptr, 0, loc));
    HookEngine engine;
    CHECK(!install_atlas_widgets_patch(NM_BUILD_UNKNOWN, 0x140000000ULL, engine));
    CHECK(!install_atlas_widgets_patch(NM_BUILD_3_29_3D_328228, 0, engine));
    CHECK(nm_atlas_widgets_is_ready() == 0u);
    uninstall_atlas_widgets_patch(&engine);

    for (int stop = 0; stop < 3; ++stop) {
        HookStartup startup;
        std::mutex mutex;
        const auto epoch = startup.epoch.load();
        HookBatch<1> batches[3];
        int handles = 0;
        auto remove = [&](auto) { --handles; return true; };
        for (int i = 0; i < 3; ++i) {
            if (i == stop) {
                std::lock_guard lock(mutex);
                ++startup.epoch;
                for (auto& batch : batches) CHECK(batch.uninstall(remove, [] {}));
            }
            if (auto stage = startup.enter(mutex, epoch)) {
                CHECK(batches[i].install([&](auto add) { ++handles; return add(42); }, remove, [] {}));
            }
        }
        CHECK(handles == 0);
        for (auto& batch : batches) CHECK(!batch.ready());
    }
    {
        HookBatch<2> batch;
        int originals = 1, attempts = 0;
        auto remove = [&](auto h) { return h == 42 && ++attempts > 1; };
        auto reset = [&] { originals = 0; };
        CHECK(!batch.install([&](auto add) {
            add(42);
            batch.uninstall(remove, reset); // shutdown between install and publication
            return true;
        }, remove, reset));
        CHECK(!batch.ready() && originals == 1 && attempts == 1);
        CHECK(batch.uninstall(remove, reset) && originals == 0 && attempts == 2);
        originals = 1;
        CHECK(batch.install([](auto add) { return add(42); }, remove, reset));
        ++batch.active;
        CHECK(!batch.uninstall(remove, reset) && originals == 1 && attempts == 2);
        --batch.active;
        CHECK(batch.uninstall(remove, reset) && originals == 0 && attempts == 3);
    }
    {
        struct Slot { uint32_t widget_id{}, kind{}; void* elem{}; int row{}; bool pos_initialized{}, initialized{}; };
        std::array<Slot, 64> slots{};
        struct Screen {
            std::array<Slot, 1> instances{};
            bool has_widgets = true;
            uint64_t synced_generation = 1;
            void* atlas_screen = nullptr;
        };
        for (uint32_t id : {0u, 1u}) {
            Screen old;
            int recycled = 0;
            old.instances[0] = {id, NM_ATLAS_WIDGET_BEACON, &recycled};
            bool stock_refresh = false;
            atlas_construct_screen(old, [&] {
                stock_refresh = old.instances[0].elem != &recycled;
                return &recycled;
            });
            CHECK(stock_refresh && old.atlas_screen == &recycled && !old.has_widgets);
        }
        int children = 0, hidden = 0;
        auto* first = atlas_widget_slot(slots, 1, NM_ATLAS_WIDGET_BEACON);
        CHECK(first != nullptr);
        first->widget_id = 1;
        first->kind = NM_ATLAS_WIDGET_BEACON;
        CHECK(!atlas_spawn_widget(*first, [&]() -> bool {
            first->elem = &first->row;
            ++children;
            throw std::bad_alloc();
        }, [&](auto&) { ++hidden; }));
        CHECK(!first->widget_id && hidden == 1);
        for (uint32_t id = 1; id <= 5000; ++id) {
            auto* slot = atlas_widget_slot(slots, id, NM_ATLAS_WIDGET_BEACON);
            CHECK(slot == first && slot->elem == &slot->row);
            slot->widget_id = id;
            slot->widget_id = 0;
        }
        CHECK(children == 1);
        uint64_t synced = atlas_widget_registry_generation();
        int copies = 0;
        auto reconcile = [&](const auto&) { ++copies; return true; };
        for (int i = 0; i < 100; ++i) atlas_reconcile_if_changed(synced, reconcile);
        CHECK(copies == 0);
        uint32_t last = 0;
        CHECK(nm_atlas_widget_register(&beacon, &last) == NM_OK);
        CHECK(nm_atlas_widget_unregister(last) == NM_OK);
        atlas_reconcile_if_changed(synced, reconcile);
        atlas_reconcile_if_changed(synced, reconcile);
        CHECK(copies == 1);
    }
    for (int failure = 0; failure < 4; ++failure) {
        struct Counter {
            uint32_t widget_id = 1;
            bool pos_initialized{}, initialized{}, attached{}, tip_attached{};
            void* elem{};
            void* tip{};
        } slot;
        int counter = 0, tooltip = 0, children = 0;
        bool visible = false, retry = false;
        auto spawn = [&] {
            auto attach = [&](void*) {
                if (!retry && failure == 0) return false;
                ++children;
                return true;
            };
            if (!atlas_ensure_child(slot.elem, slot.attached, [&] { return &counter; }, attach)) return false;
            if (!retry && failure == 1) throw std::bad_alloc();
            counter = 1;
            if (!atlas_ensure_child(slot.tip, slot.tip_attached, [&] {
                    return !retry && failure == 2 ? nullptr : &tooltip;
                }, attach)) return false;
            if (!retry && failure == 3) throw std::bad_alloc();
            tooltip = 2;
            visible = true;
            return true;
        };
        auto hide = [&](auto&) { visible = false; };
        CHECK(!atlas_spawn_widget(slot, spawn, hide));
        CHECK(!slot.initialized && !slot.widget_id && !visible);
        retry = true;
        slot.widget_id = 1;
        CHECK(atlas_spawn_widget(slot, spawn, hide));
        CHECK(slot.initialized && visible && counter == 1 && tooltip == 2 && children == 2);
    }
    {
        uint64_t synced = 0;
        int child = 0, writes = 0;
        bool visible = true;
        auto reconcile = [&](const auto&) {
            return atlas_set_beacon_line(&child, L"New title", [&](void* line, const auto&) {
                return line == &child && ++writes > 1;
            }, [&](void*, bool show) { visible = show; });
        };
        atlas_reconcile_if_changed(synced, reconcile);
        CHECK(!visible && !synced && writes == 1);
        atlas_reconcile_if_changed(synced, reconcile);
        CHECK(visible && synced == atlas_widget_registry_generation() && writes == 2);
    }
    CHECK(atlas_counter_style_flags(0x80042u) == 0x42u);
    CHECK(atlas_beacon_sprite_offset(false) == 0x330u);
    CHECK(atlas_beacon_sprite_offset(true) == 0x350u);
    {
        AtlasCounterFont stock{}, counter_font{}, tip_font{};
        uint8_t refs = 1;
        stock.ptr = u"Fontin-SmallCaps";
        stock.cap = stock.len = 16;
        stock.asset = &refs;
        stock.style[31] = 42;
        std::u16string names[2];
        size_t index = 0;
        auto assign = [&](AtlasCounterFont* dst, const char16_t* src, size_t len) {
            auto& name = names[index++];
            name.assign(src, len);
            dst->ptr = name.data();
            dst->len = dst->cap = len;
        };
        auto retain = [](uint8_t* asset) { ++*asset; };
        CHECK(copy_atlas_counter_font(counter_font, stock, assign, retain, nullptr));
        CHECK(copy_atlas_counter_font(tip_font, stock, assign, retain, nullptr));
        CHECK(!copy_atlas_counter_font(tip_font, stock, assign, retain, stock.asset));
        CHECK(refs == 3 && counter_font.asset == stock.asset && tip_font.asset == stock.asset);
        CHECK(names[0] == stock.ptr && names[1] == stock.ptr && tip_font.style == stock.style);
        CHECK(counter_font.ptr != stock.ptr && tip_font.ptr != stock.ptr && counter_font.ptr != tip_font.ptr);
        CHECK(index == 2);
        --*counter_font.asset;
        --*tip_font.asset;
        CHECK(refs == 1);
    }

    CHECK(kInventoryTypePassiveJewels == 23);
    {
        uint8_t atlas[0x20]{};
        atlas_notify_unspent_points(atlas, [](void* list, void*, void* owner) {
            if (list == static_cast<uint8_t*>(owner) + 0x18) ++*static_cast<uint8_t*>(owner);
        });
        CHECK(atlas[0] == 1);
    }
    {
        // Start node 29045 has a real row but is absent from the allocated vector.
        uint8_t start[0x55]{}, other[0x55]{}, icon[0x55]{};
        icon[0x54] = 1;
        CHECK(atlas_static_edge(nullptr, start) == AtlasStaticEdge::Root);
        CHECK(atlas_static_edge(other, start) == AtlasStaticEdge::Neighbor);
        CHECK(atlas_static_edge(other, nullptr) == AtlasStaticEdge::Neighbor);
        CHECK(atlas_static_edge(icon, start) == AtlasStaticEdge::Icon);
        const std::vector<uint16_t> allocated{100, 42692, 44775};
        auto neighbors = [&](uint16_t id, std::vector<uint16_t>& out, bool& root) {
            const auto* row = id == 100 ? other : start;
            root = atlas_static_edge(row, start) == AtlasStaticEdge::Root;
            if (id == 100) out.push_back(42692);
            if (id == 42692) out.push_back(100);
            return true;
        };
        CHECK(atlas_can_refund_static_node(allocated, 100, neighbors));
        CHECK(atlas_can_refund_static_node(allocated, 44775, neighbors));
        CHECK(!atlas_can_refund_static_node(allocated, 42692, neighbors));
    }

    CHECK(!guarded_access([] { throw SimulatedMsvcException("stale read"); }));
    CHECK(guarded_access([] {}));
#if defined(_WIN32)
    {
        auto* pages = static_cast<uint8_t*>(VirtualAlloc(nullptr, 0x30000, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        CHECK(pages != nullptr);
        DWORD old = 0;
        CHECK(VirtualProtect(pages + 0x10000, 0x10000, PAGE_READONLY, &old));
        CHECK(VirtualProtect(pages + 0x20000, 0x10000, PAGE_NOACCESS, &old));
        CHECK(ptr_writable(pages, 0x10000));
        CHECK(!ptr_writable(pages, 0));
        CHECK(!ptr_writable(nullptr, 1));
        CHECK(!ptr_writable(pages + 0xfffe, 4));
        CHECK(!ptr_writable(pages + 0x10000, sizeof(void*)));
        CHECK(ptr_writable_cached(pages, 0x10000));
        CHECK(!ptr_writable_cached(pages, 0));
        CHECK(!ptr_writable_cached(nullptr, 1));
        CHECK(!ptr_writable_cached(pages + 0xfffe, 4));
        CHECK(!ptr_writable_cached(pages + 0x10000, sizeof(void*)));
        CHECK(ptr_readable_cached(pages + 0xffff, 2));
        CHECK(ptr_readable_cached(pages, 0x20000));
        CHECK(!ptr_readable_cached(pages, 0x20001));
        CHECK(!ptr_writable_cached(pages, 0x10001));
        CHECK(VirtualProtect(pages, 0x10000, PAGE_NOACCESS, &old));
        CHECK(!guarded_access([&] { (void)*static_cast<volatile uint8_t*>(pages); }));
        int a = 0, b = 0, destroys = 0;
        void* owner = &a;
        uint8_t flag = 1;
        auto fault = [&]() -> uint8_t { return *static_cast<volatile uint8_t*>(pages); };
        CHECK(!atlas_retry_build(owner, flag, &b, fault));
        CHECK(owner == &a && flag == 1);
        atlas_visit_owned(fault, [&] { ++destroys; });
        CHECK(destroys == 1);
        CHECK(VirtualFree(pages, 0, MEM_RELEASE));
    }
#endif

    // Non-mutating static Atlas refund connectivity (used when cluster nodes are allocated).
    {
        // Graph: root <-> 10 <-> 20 <-> 30; leaf 30 refundable, bridge 20 not refundable, root-adj 10 not refundable.
        const std::vector<uint16_t> static_alloc = {10u, 20u, 30u};
        auto get_nb = [](uint16_t id, std::vector<uint16_t>& out, bool& adj_root) {
            adj_root = (id == 10u);
            if (id == 10u) { out.push_back(20u); }
            else if (id == 20u) { out.push_back(10u); out.push_back(30u); }
            else if (id == 30u) { out.push_back(20u); }
            return true;
        };
        CHECK(atlas_can_refund_static_node(static_alloc, 30u, get_nb));
        CHECK(!atlas_can_refund_static_node(static_alloc, 20u, get_nb));
        CHECK(!atlas_can_refund_static_node(static_alloc, 10u, get_nb));
        CHECK(!atlas_can_refund_static_node(static_alloc, 99u, get_nb));
    }

    // Atlas Refund-UI helpers: nested child detection, subtree cost calculation, and RAII refund swap/restore.
    {
        int large_tag = 1, med_tag = 2, small_tag = 3;
        // Direct child (Large -> Medium) and grandchild (Large -> Medium -> Small) both block pickup.
        CHECK(atlas_cluster_has_nested_child(
            &large_tag,
            [&](void* cur, void** out, size_t max_n, size_t& count) noexcept {
                count = 0;
                if (cur == &large_tag && max_n > 0) out[count++] = &med_tag;
                else if (cur == &med_tag && max_n > 0) out[count++] = &small_tag;
                return true;
            }));
        CHECK(atlas_cluster_has_nested_child(
            &med_tag,
            [&](void* cur, void** out, size_t max_n, size_t& count) noexcept {
                count = 0;
                if (cur == &med_tag && max_n > 0) out[count++] = &small_tag;
                return true;
            }));
        // Leaf Small with no child returns false.
        CHECK(!atlas_cluster_has_nested_child(
            &small_tag,
            [](void*, void**, size_t, size_t& count) noexcept {
                count = 0;
                return true;
            }));
        // Unreadable graph fails closed (true).
        CHECK(atlas_cluster_has_nested_child(
            &small_tag,
            [](void*, void**, size_t, size_t&) noexcept { return false; }));

        const AtlasClusterSubtreeNode nodes[] = {
            {1u, true,  false, false, 1},  // allocated, no IsExpansion (Atlas small passive) -> cost 0
            {2u, true,  false, true,  2},  // allocated, explicit mult 2
            {3u, true,  true,  false, 1},  // allocated just-icon, skipped
            {4u, false, false, true,  5},  // unallocated, skipped
            {5u, true,  false, true,  0},  // allocated, explicit mult 0
        };
        const auto ok_res = atlas_compute_cluster_subtree_refund(nodes, 5, false);
        CHECK(ok_res.valid == 1 && ok_res.cost == 2u);
        const AtlasClusterSubtreeNode free_only[] = {
            {1u, true, false, false, 0},   // small passive (cost 0)
            {2u, true, false, false, 0},   // notable (cost 0; Core LE#2579 charges 1 only for Socket/Keystone)
        };
        const auto free_res = atlas_compute_cluster_subtree_refund(free_only, 2, false);
        CHECK(free_res.valid == 1 && free_res.cost == 0u);
        const auto nested_res = atlas_compute_cluster_subtree_refund(nodes, 5, true);
        CHECK(nested_res.valid == 0 && nested_res.cost == 0u);
        const AtlasClusterSubtreeNode unalloc_only[] = {
            {1u, false, false, false, 1},
            {2u, true,  true,  false, 1},
        };
        const auto empty_res = atlas_compute_cluster_subtree_refund(unalloc_only, 2, false);
        CHECK(empty_res.valid == 0 && empty_res.cost == 0u);

        uint32_t refund_points = 17u;
        {
            ScopedUint32Swap swap(&refund_points, 3u);
            CHECK(refund_points == 3u);
        }
        CHECK(refund_points == 17u);

        // Sweep 5 Finding 1 & 9c: HookBatch preserves State::Retry on failed rollback/remove
        // without allowing a second install() to overwrite unremoved hooks.
        {
            HookBatch<1> batch;
            int reset_calls = 0;
            bool ok = batch.install(
                [](auto&& add) {
                    (void)add(static_cast<nm_hook_handle_t>(1));
                    return false; // fail after storing h1 -> triggers State::Retry on remove fail
                },
                [](nm_hook_handle_t) { return false; },
                [&]() { ++reset_calls; });
            CHECK(!ok);
            CHECK(!batch.ready());
            CHECK(reset_calls == 0);
            // Retry state prevents subsequent install() from arming over live hooks.
            int arm_calls = 0;
            CHECK(!batch.install(
                [&](auto&&) { ++arm_calls; return true; },
                [](nm_hook_handle_t) { return true; },
                []() {}));
            CHECK(arm_calls == 0);
            // Clean uninstall once remove succeeds returns true and resets.
            CHECK(batch.uninstall(
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; }));
            CHECK(reset_calls == 1);
        }

        // Sweep 6 Item 1: mixed-return overflow (remove(h1)==true, remove(h2)==false)
        // skips reset(), stays in State::Retry even when count == 0, and persists leaked_overflow
        // across subsequent uninstall() calls.
        {
            HookBatch<1> batch;
            int reset_calls = 0;
            bool ok = batch.install(
                [](auto&& add) {
                    (void)add(static_cast<nm_hook_handle_t>(1));
                    return add(static_cast<nm_hook_handle_t>(2)); // overflows N=1
                },
                [](nm_hook_handle_t h) { return h == static_cast<nm_hook_handle_t>(1); },
                [&]() { ++reset_calls; });
            CHECK(!ok);
            CHECK(!batch.ready());
            CHECK(reset_calls == 0);
            int arm_calls = 0;
            CHECK(!batch.install(
                [&](auto&&) { ++arm_calls; return true; },
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; }));
            CHECK(arm_calls == 0);
            CHECK(reset_calls == 0);
            // Subsequent uninstall() MUST still return false, skip reset(), and remain in State::Retry
            // because the unstored overflow handle h2 failed removal.
            CHECK(!batch.uninstall(
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; }));
            CHECK(reset_calls == 0);
            CHECK(!batch.install(
                [&](auto&&) { ++arm_calls; return true; },
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; }));
            CHECK(arm_calls == 0);
            CHECK(reset_calls == 0);
        }

        // R6 Delta Finding 2: arm(add) ignoring add() returning false and returning true after
        // overflow MUST still fail install(), roll back, and never transition to State::Ready.
        {
            HookBatch<1> batch;
            int reset_calls = 0;
            bool ok = batch.install(
                [](auto&& add) {
                    (void)add(static_cast<nm_hook_handle_t>(1));
                    (void)add(static_cast<nm_hook_handle_t>(2)); // overflows N=1; ignored
                    return true;
                },
                [](nm_hook_handle_t) { return false; },
                [&]() { ++reset_calls; });
            CHECK(!ok);
            CHECK(!batch.ready());
            CHECK(reset_calls == 0);
            CHECK(!batch.uninstall(
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; }));
            CHECK(reset_calls == 0);
        }
        {
            HookBatch<1> batch;
            int reset_calls = 0;
            bool ok = batch.install(
                [](auto&& add) {
                    (void)add(static_cast<nm_hook_handle_t>(1));
                    (void)add(static_cast<nm_hook_handle_t>(2)); // overflows N=1; ignored
                    return true;
                },
                [](nm_hook_handle_t) { return true; },
                [&]() { ++reset_calls; });
            CHECK(!ok);
            CHECK(!batch.ready());
            CHECK(reset_calls == 1);
        }

        // Sweep 5 Finding 1: Phase2Services::reset returns true on clean empty state.
        {
            HookEngine empty_hooks;
            Phase2Services p2;
            CHECK(p2.reset(&empty_hooks));
        }
        {
            ScopedUint32Swap swap(&refund_points, 3u);
            CHECK(refund_points == 3u);
            // Simulate call_orig() spending/decrementing an Atlas refund point.
            refund_points = 2u;
        }
        CHECK(refund_points == 17u);
    }

    // HookEngine Wine partial-span patch rollback on mid-loop failure.
    {
        std::array<uint8_t, 16> expected = {
            0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
            0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F,
        };
        std::array<uint8_t, 16> desired = expected;
        desired[0] = 0xE9;
        desired[1] = 0x01;
        desired[10] = 0x90;
        desired[11] = 0x90;

        // Fail on the very first write (k == 0) during reverse-order install; written_count must be 0.
        {
            std::array<uint8_t, 16> live0 = expected;
            size_t span_count0 = 0;
            size_t failed_idx0 = 99;
            size_t rolled_back0 = 99;
            size_t written_count0 = 99;
            const bool ok0 = apply_diff_spans_with_rollback(
                live0.data(), expected.data(), desired.data(), live0.size(), true,
                [](uint8_t*, const uint8_t*, size_t) { return false; },
                &span_count0, &failed_idx0, &rolled_back0, &written_count0);
            CHECK(!ok0);
            CHECK(span_count0 == 2);
            CHECK(failed_idx0 == 1);
            CHECK(rolled_back0 == 0);
            CHECK(written_count0 == 0);
            CHECK(live0 == expected);
        }

        // Fail on the second write (entry jump) during reverse-order install; body span must roll back.
        std::array<uint8_t, 16> live = expected;
        size_t write_calls = 0;
        size_t span_count = 0;
        size_t failed_idx = 99;
        size_t rolled_back = 0;
        size_t written_count = 0;
        const bool ok = apply_diff_spans_with_rollback(
            live.data(), expected.data(), desired.data(), live.size(), true,
            [&](uint8_t* dst, const uint8_t* src, size_t sz) {
                ++write_calls;
                if (write_calls == 2) return false;
                std::memcpy(dst, src, sz);
                return true;
            },
            &span_count, &failed_idx, &rolled_back, &written_count);
        CHECK(!ok);
        CHECK(span_count == 2);
        CHECK(failed_idx == 0);
        CHECK(rolled_back == 1);
        CHECK(written_count == 1);
        CHECK(live == expected);

        // Verify successful install writes body span first, then entry jump.
        std::vector<size_t> offsets;
        const bool install_ok = apply_diff_spans_with_rollback(
            live.data(), expected.data(), desired.data(), live.size(), true,
            [&](uint8_t* dst, const uint8_t* src, size_t sz) {
                offsets.push_back(static_cast<size_t>(dst - live.data()));
                std::memcpy(dst, src, sz);
                return true;
            });
        CHECK(install_ok);
        CHECK(live == desired);
        CHECK(offsets.size() == 2 && offsets[0] == 10 && offsets[1] == 0);
    }

    // Hardening: compute_ascendancy_mastery_popup_pos rejects NaN/Infinity;
    // atlas_can_allocate_cluster_node honors ignore_already_allocated.
    {
        const float node_abs[2] = {100.0f, 200.0f};
        const float node_wh[2] = {50.0f, 50.0f};
        const float popup_abs[2] = {0.0f, 0.0f};
        const float popup_cur[2] = {0.0f, 0.0f};
        float out_pos[2] = {0.0f, 0.0f};
        CHECK(!passive_tree_patch::compute_ascendancy_mastery_popup_pos(
            node_abs, std::numeric_limits<float>::quiet_NaN(), node_wh,
            popup_abs, 1.0f, 100.0f, popup_cur, 0.0f, out_pos));
        CHECK(!passive_tree_patch::compute_ascendancy_mastery_popup_pos(
            node_abs, 1.0f, node_wh,
            popup_abs, std::numeric_limits<float>::infinity(), 100.0f, popup_cur, 0.0f, out_pos));

        const uint16_t allocated[2] = {100u, 200u};
        const uint16_t neighbors[1] = {100u};
        CHECK(!atlas_can_allocate_cluster_node(allocated, allocated + 2, 1, 200u, neighbors, 1, false));
        CHECK(atlas_can_allocate_cluster_node(allocated, allocated + 2, 1, 200u, neighbors, 1, true));

        // Extreme finite offsets must be rejected to prevent base_x + offset_x overflow to +Inf.
        nm_atlas_widget_desc_t huge_off{};
        huge_off.struct_size = sizeof(huge_off);
        huge_off.kind = NM_ATLAS_WIDGET_BEACON;
        huge_off.offset_x = std::numeric_limits<float>::max();
        uint32_t huge_id = 0;
        CHECK(nm_atlas_widget_register(&huge_off, &huge_id) == NM_ERR_INVALID_ARG);
    }

    CHECK(nm_atlas_widget_register(&beacon, &beacon_id) == NM_OK);
    const auto stale_id = beacon_id;
    CHECK(nm_shutdown() == NM_OK);
    CHECK(atlas_widget_registry_count() == 0u);
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ULL, 0x10000u, nullptr) == NM_OK);
    CHECK(nm_atlas_widget_register(&beacon, &beacon_id) == NM_OK);
    CHECK(!atlas_widget_dispatch_click(beacon_id));
    CHECK(nm_atlas_widget_unregister(stale_id) == NM_ERR_NOT_FOUND);
    ClickState replacement{};
    CHECK(nm_atlas_widget_set_click_callback(+on_click, &replacement) == NM_OK);
    CHECK(nm_atlas_widget_set_click_callback(nullptr, &click_state) == NM_OK);
    CHECK(atlas_widget_dispatch_click(beacon_id) && replacement.count == 1 && click_state.count == 1);
    CHECK(nm_atlas_widget_set_click_callback(nullptr, &replacement) == NM_OK);
    CHECK(!atlas_widget_dispatch_click(beacon_id));

#if defined(NATIVEMODS_SHIM_STATIC)
    // Force a complete host replacement between admission and publication.
    hook_test::before_widget_mutation = [] {
        if (nm_shutdown() != NM_OK ||
            nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ULL, 0x10000u, nullptr) != NM_OK)
            std::abort();
    };
    CHECK(nm_atlas_widget_register(&beacon, &beacon_id) == NM_ERR_NOT_INITIALIZED);
    CHECK(atlas_widget_registry_count() == 0u);
    CHECK(nm_atlas_widget_update(beacon_id, &beacon) == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_widget_unregister(beacon_id) == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_widget_clear_all() == NM_ERR_NOT_INITIALIZED);
    CHECK(nm_atlas_widget_set_click_callback(+on_click, &click_state) == NM_ERR_NOT_INITIALIZED);
    hook_test::before_widget_mutation = nullptr;
    CHECK(nm_atlas_widget_register(&beacon, &beacon_id) == NM_OK);
    CHECK(!atlas_widget_dispatch_click(beacon_id));
#endif
    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
namespace nativemods {
void bind_frame_for_tests();
void deliver_frame_for_tests();
void query_overlay_for_tests(OverlayAndChannels& overlay);
}
#endif

// A callback may join a thread requesting teardown. Neither call can wait for
// the callback, and neither may tear down the host underneath its caller.
struct TeardownAttempt {
    nm_status_t nested = NM_OK;
    nm_status_t concurrent = NM_OK;
    nm_status_t replacement = NM_OK;

    void run() {
        nested = nm_shutdown();
        std::thread other([this] {
            concurrent = nm_shutdown();
            replacement = nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x20000000ull, 0x10000u, nullptr);
        });
        other.join();
    }

    bool rejected() const {
        return nested == NM_ERR_INVALID_ARG && concurrent == NM_ERR_ALLOC_FAILED && replacement == NM_ERR_ALLOC_FAILED;
    }
};

int test_shim_reset_failure_propagation() {
    using namespace nativemods;
    auto noop_cb = +[](nm_hook_context_t*, void*) {};
    auto dummy_fn = +[]() {};

    // Ensure HookEngine::remove_all attempts every handle, returns false when one fails,
    // preserves the failed handle, and succeeds on retry.
    {
        void* vt[4] = {
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
        };
        HookEngine hooks;
        nm_hook_handle_t h1 = NM_HOOK_INVALID;
        nm_hook_handle_t h2 = NM_HOOK_INVALID;
        CHECK(hooks.install_vtable_chain(vt, 0, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h1) == NM_OK);
        CHECK(hooks.install_vtable_chain(vt, 1, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h2) == NM_OK);
        hook_test::fail_remove.store(1, std::memory_order_release);
        CHECK(!hooks.remove_all());
        hook_test::fail_remove.store(0, std::memory_order_release);
        // Exactly one handle was removed while the failed one remained; retry clears it.
        const bool h1_left = (hooks.remove(h1) == NM_OK);
        const bool h2_left = (hooks.remove(h2) == NM_OK);
        CHECK(h1_left != h2_left);
        CHECK(hooks.remove_all());
    }

    // Verify all phase subsystems and LiveEngineHooks return false on partial uninstall,
    // attempt remaining handles, retain failed handles for retry, and succeed on retry.
    auto check_service_reset = [&](auto& svc) {
        void* vt[4] = {
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
        };
        HookEngine hooks;
        nm_hook_handle_t h1 = NM_HOOK_INVALID;
        nm_hook_handle_t h2 = NM_HOOK_INVALID;
        CHECK(hooks.install_vtable_chain(vt, 0, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h1) == NM_OK);
        CHECK(hooks.install_vtable_chain(vt, 1, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h2) == NM_OK);
        svc.add_handle_for_tests(h1);
        svc.add_handle_for_tests(h2);

        hook_test::fail_remove.store(1, std::memory_order_release);
        CHECK(!svc.reset(&hooks));
        hook_test::fail_remove.store(0, std::memory_order_release);
        CHECK(svc.pending_handle_count_for_tests() == 1u);

        CHECK(svc.reset(&hooks));
        CHECK(svc.pending_handle_count_for_tests() == 0u);
        CHECK(hooks.remove_all());
        return 0;
    };

    {
        Phase1Services p1;
        if (check_service_reset(p1) != 0) return 1;
    }
    {
        Phase2Services p2;
        if (check_service_reset(p2) != 0) return 1;
    }
    {
        Phase4Services p4;
        if (check_service_reset(p4) != 0) return 1;
    }
    {
        Phase5Services p5;
        if (check_service_reset(p5) != 0) return 1;
    }
    {
        Phase6Services p6;
        if (check_service_reset(p6) != 0) return 1;
    }
    {
        LiveEngineHooks live;
        if (check_service_reset(live) != 0) return 1;
    }

    // nm_drain_main_thread_queue must reject re-entrant nm_shutdown().
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        static nm_status_t s_reentrant_st = NM_OK;
        s_reentrant_st = NM_OK;
        auto work_cb = +[](void*) {
            s_reentrant_st = nm_shutdown();
        };
        CHECK(nm_enqueue_main_thread(work_cb, nullptr) == NM_OK);
        CHECK(nm_drain_main_thread_queue(0.016f, 4) == NM_OK);
        CHECK(s_reentrant_st == NM_ERR_INVALID_ARG);
        CHECK(nm_shutdown() == NM_OK);
    }

    // A concurrent shutdown must fail without waiting for this callback to exit.
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        nm_status_t status = NM_OK;
        auto work_cb = +[](void* p) {
            std::thread shutdown([p] { *static_cast<nm_status_t*>(p) = nm_shutdown(); });
            shutdown.join();
        };
        CHECK(nm_enqueue_main_thread(work_cb, &status) == NM_OK);
        CHECK(nm_drain_main_thread_queue(0.016f, 4) == NM_OK);
        CHECK(status == NM_ERR_ALLOC_FAILED);
        CHECK(nm_shutdown() == NM_OK);
    }

    // Teardown cannot overtake an exported channel callback or the rest of its snapshot.
    for (int route = 0; route < 4; ++route) {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        TeardownAttempt attempt;
        uint64_t token = 0;
        if (route == 0) {
            int remaining = 0;
            CHECK(nm_register_chat_channel_handler(+[](const char*, const char*, void* p) {
                static_cast<TeardownAttempt*>(p)->run();
                return 0;
            }, &attempt, &token) == NM_OK);
            CHECK(nm_register_chat_channel_handler(+[](const char*, const char*, void* p) {
                return ++*static_cast<int*>(p);
            }, &remaining, &token) == NM_OK);
            CHECK(nm_dispatch_chat_rx("sender", "first") == 1 && remaining == 1);
            CHECK(nm_dispatch_chat_rx("sender", "late") == 0 && remaining == 1);
        } else if (route == 1) {
            CHECK(nm_register_ruleset_handler(1, +[](uint32_t, const uint8_t*, uint32_t, void* p) {
                static_cast<TeardownAttempt*>(p)->run();
            }, &attempt, &token) == NM_OK);
            CHECK(nm_dispatch_ruleset_rx(1, nullptr, 0) == NM_OK);
        } else if (route == 2) {
            CHECK(nm_register_opcode_handler_group(NM_OPCODE_RESERVED_MIN, NM_OPCODE_RESERVED_MIN,
                +[](uint16_t, void*, const uint8_t*, uint32_t, void* p) {
                    static_cast<TeardownAttempt*>(p)->run();
                    return 1;
                }, &attempt, &token) == NM_OK);
            int32_t handled = 0;
            CHECK(nm_dispatch_opcode_rx(NM_OPCODE_RESERVED_MIN, nullptr, 0, &handled) == NM_OK && handled == 1);
        } else {
            CHECK(nm_set_packet_tx_override(+[](uint16_t, uint32_t, const uint8_t*, uint32_t, void* p) {
                static_cast<TeardownAttempt*>(p)->run();
                return NM_OK;
            }, &attempt) == NM_OK);
            CHECK(nm_send_ruleset_packet(1, nullptr, 0) == NM_OK);
        }
        CHECK(attempt.rejected());
        CHECK(nm_shutdown() == NM_OK);
    }

    // A binary overlay's release callback can query the host while teardown holds init_mutex.
    for (bool reinit : {false, true}) {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        struct Release : TeardownAttempt {
            nm_status_t query = NM_OK;
            std::optional<ActiveWork> late_entry;
        } release;
        uint64_t token = 0;
        CHECK(nm_register_file_overlay(+[](const char*, uint8_t** data, size_t* size, void*) {
            static uint8_t byte = 42;
            *data = &byte;
            *size = 1;
            return NM_OK;
        }, +[](uint8_t*, void* user) {
            nm_host_info_t info{};
            auto& attempt = *static_cast<Release*>(user);
            attempt.query = nm_get_host_info(&info);
            attempt.run();
            attempt.late_entry.emplace();
        }, &release, &token) == NM_OK);
        uint8_t* bytes = nullptr;
        size_t size = 0;
        CHECK(nm_resolve_file_overlay("Audio/Mods/fixture.ogg", &bytes, &size) == NM_OK);
        CHECK(size == 1 && bytes && *bytes == 42 && release.query == NM_OK);
        CHECK((reinit ? nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x20000000ull, 0x10000u, nullptr)
                      : nm_shutdown()) == NM_OK);
        CHECK(release.query == NM_ERR_NOT_INITIALIZED && release.rejected());
        // An entry denied during cleanup must stay denied even after reinit.
        CHECK(release.late_entry && !release.late_entry->admitted());
        release.late_entry.reset();
        if (reinit) CHECK(nm_shutdown() == NM_OK);
    }

#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
    // A retained entry that resumes after replacement cannot run the new host's queue.
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        bind_frame_for_tests();
        CHECK(nm_shutdown() == NM_OK);
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x20000000ull, 0x10000u, nullptr) == NM_OK);
        int frames = 0;
        CHECK(nm_enqueue_main_thread(+[](void* p) { ++*static_cast<int*>(p); }, &frames) == NM_OK);
        deliver_frame_for_tests();
        CHECK(frames == 0);
        CHECK(nm_drain_main_thread_queue(0.016f, 4) == NM_OK && frames == 1);
        CHECK(nm_shutdown() == NM_OK);
    }

    // Exercise the raw filesystem path outside a frame. Its saved resolver list is
    // live until the last callback returns, including across failed shutdown attempts.
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        OverlayAndChannels overlay;
        struct Attempt : TeardownAttempt { int older = 0; } attempt;
        uint64_t token = 0;
        CHECK(overlay.register_file_overlay(+[](const char*, uint8_t**, size_t*, void* p) {
            ++static_cast<Attempt*>(p)->older;
            return NM_ERR_NOT_FOUND;
        }, nullptr, &attempt, &token) == NM_OK);
        CHECK(overlay.register_file_overlay(+[](const char*, uint8_t**, size_t*, void* p) {
            static_cast<Attempt*>(p)->run();
            return NM_ERR_NOT_FOUND;
        }, nullptr, &attempt, &token) == NM_OK);
        query_overlay_for_tests(overlay);
        CHECK(attempt.rejected() && attempt.older == 1);
        query_overlay_for_tests(overlay);
        CHECK(attempt.older == 1); // closed admission
        CHECK(nm_shutdown() == NM_OK);
    }
#endif

    // Stale NM_ERR_HOOK_NOT_FOUND handles must not trap reset() in permanent failure.
    {
        HookEngine hooks;
        Phase1Services p1;
        p1.add_handle_for_tests(static_cast<nm_hook_handle_t>(999999));
        CHECK(p1.reset(&hooks));
        CHECK(p1.pending_handle_count_for_tests() == 0u);
    }

    // nm_shutdown() and nm_initialize_for_build() must preserve active audio state while remove_all() fails,
    // and clear it once the retry succeeds.
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_OK);
        int32_t audio_handle = 0;
        CHECK(nm_audio_play_ogg_3d("Audio/Mods/teardown_guard.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &audio_handle) == NM_OK);
        CHECK(audio_handle > 0);
        void* vt[2] = {
            reinterpret_cast<void*>(dummy_fn),
            reinterpret_cast<void*>(dummy_fn),
        };
        nm_hook_handle_t h = NM_HOOK_INVALID;
        CHECK(nm_install_vtable_chain_hook(vt, 0, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h) == NM_OK);
        hook_test::fail_remove.store(1, std::memory_order_release);
        CHECK(nm_shutdown() == NM_ERR_ALLOC_FAILED);
        hook_test::fail_remove.store(0, std::memory_order_release);
        // Active audio track MUST still be present immediately after the failed shutdown (before retry).
        int32_t playing_before_retry = 0;
        CHECK(shim_audio_for_tests().is_playing(audio_handle, &playing_before_retry) == NM_OK && playing_before_retry == 1);

        // Retry nm_shutdown() succeeds cleanly and clears audio state.
        CHECK(nm_shutdown() == NM_OK);
        int32_t playing_after_retry = 1;
        CHECK(shim_audio_for_tests().is_playing(audio_handle, &playing_after_retry) == NM_OK && playing_after_retry == 0);

        // Also test failed nm_initialize_for_build() partial teardown preserves active audio.
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_OK);
        int32_t audio_handle2 = 0;
        CHECK(nm_audio_play_ogg_3d("Audio/Mods/teardown_guard2.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &audio_handle2) == NM_OK);
        CHECK(audio_handle2 > audio_handle); // monotonic across resets
        nm_hook_handle_t h2 = NM_HOOK_INVALID;
        CHECK(nm_install_vtable_chain_hook(vt, 0, NM_HOOK_PHASE_PRE, 0, noop_cb, nullptr, &h2) == NM_OK);
        hook_test::fail_remove.store(1, std::memory_order_release);
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_ERR_ALLOC_FAILED);
        hook_test::fail_remove.store(0, std::memory_order_release);
        int32_t playing_reinit_fail = 0;
        CHECK(shim_audio_for_tests().is_playing(audio_handle2, &playing_reinit_fail) == NM_OK && playing_reinit_fail == 1);
        CHECK(nm_shutdown() == NM_OK);
        int32_t playing = 1;
        CHECK(shim_audio_for_tests().is_playing(audio_handle2, &playing) == NM_OK && playing == 0);
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x7ff610000000ull, 0x4d9a000u, nullptr) == NM_OK);
        CHECK(nm_audio_set_channel_3d(audio_handle2, 0.0f, 0.0f, 0.0f, 10.0f, 200.0f) == NM_ERR_NOT_FOUND);
        CHECK(nm_shutdown() == NM_OK);
    }

    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
int test_play_ogg_3d_failure_semantics() {
    using namespace nativemods;
    struct MockState {
        int32_t create_rc = 0;
        bool    create_null_sound = false;
        int32_t sdist_rc = 0;
        int32_t sound_release_rc = 0;
        int32_t channel_stop_rc = 0;
        int32_t play_rc = 0;
        bool    play_null_channel = false;
        int32_t cdist_rc = 0;
        int32_t cattr_rc = 0;
        int32_t cvol_rc = 0;
        int32_t cpause_rc = 0;
        int32_t is_playing_rc = 0;
        int32_t sys_release_rc = 0;
        int     sound_releases = 0;
        int     sound_releases_ok = 0;
        int     channel_stops = 0;
        int     system_releases = 0;
        int     loop_count_calls = 0;
        bool    paused = false;
        float   gain = 1.0f;
        int     fake_sound_token = 0x1111;
        int     fake_channel_token = 0x2222;
    };
    static MockState s_mock;

    auto create_sound = +[](void*, const char*, uint32_t, void*, void** out_sound) -> int32_t {
        if (s_mock.create_rc != 0) {
            *out_sound = nullptr;
            return s_mock.create_rc;
        }
        *out_sound = s_mock.create_null_sound ? nullptr : &s_mock.fake_sound_token;
        return 0;
    };
    auto play_sound = +[](void*, void*, void*, int32_t paused, void** out_channel) -> int32_t {
        s_mock.paused = paused != 0;
        if (s_mock.play_rc != 0) {
            *out_channel = nullptr;
            return s_mock.play_rc;
        }
        *out_channel = s_mock.play_null_channel ? nullptr : &s_mock.fake_channel_token;
        return 0;
    };
    auto sound_release = +[](void*) -> int32_t {
        ++s_mock.sound_releases;
        if (s_mock.sound_release_rc == 0) {
            ++s_mock.sound_releases_ok;
        }
        return s_mock.sound_release_rc;
    };
    auto sys_release = +[](void*) -> int32_t {
        ++s_mock.system_releases;
        return s_mock.sys_release_rc;
    };
    auto sound_set_minmax = +[](void*, float, float) -> int32_t {
        return s_mock.sdist_rc;
    };
    auto channel_stop = +[](void*) -> int32_t {
        ++s_mock.channel_stops;
        return s_mock.channel_stop_rc;
    };
    auto channel_set_vol = +[](void*, float gain) -> int32_t {
        if (!s_mock.cvol_rc) s_mock.gain = gain;
        return s_mock.cvol_rc;
    };
    auto channel_set_paused = +[](void*, int32_t paused) -> int32_t {
        if (!s_mock.cpause_rc) s_mock.paused = paused != 0;
        return s_mock.cpause_rc;
    };
    auto channel_set_minmax = +[](void*, float, float) -> int32_t {
        return s_mock.cdist_rc;
    };
    auto channel_set_attr = +[](void*, const void*, const void*) -> int32_t {
        return s_mock.cattr_rc;
    };
    auto loaded_dummy_attr = +[](void*, const void*, const void*) -> int32_t {
        return 0;
    };
    auto loaded_dummy_dist = +[](void*, float, float) -> int32_t {
        return 0;
    };
    auto loaded_dummy_attr_b = +[](void*, const void*, const void*) -> int32_t {
        return 0;
    };
    auto loaded_dummy_dist_b = +[](void*, float, float) -> int32_t {
        return 0;
    };
    auto sys_update = +[](void*) -> int32_t { return 0; };

    // Save and restore ALL global 3D pointers (including real_* and override flags).
    const auto orig_real_attr = LiveAudioManager::get_real_channel_3d_attr_fn_for_tests();
    const auto orig_real_dist = LiveAudioManager::get_real_channel_3d_minmax_fn_for_tests();
    const auto prev_attr = LiveAudioManager::set_channel_3d_attr_fn_for_tests(channel_set_attr);
    const auto prev_dist = LiveAudioManager::set_channel_3d_minmax_fn_for_tests(channel_set_minmax);
    struct RestoreGlobalFmodHooks {
        LiveAudioManager::ChannelSet3DAttrTestFn       orig_real_attr;
        LiveAudioManager::ChannelSet3DMinMaxDistTestFn orig_real_dist;
        LiveAudioManager::ChannelSet3DAttrTestFn       prev_attr;
        LiveAudioManager::ChannelSet3DMinMaxDistTestFn prev_dist;
        ~RestoreGlobalFmodHooks() {
            (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(nullptr);
            (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(nullptr);
            LiveAudioManager::store_loaded_3d_exports_for_tests(orig_real_attr, orig_real_dist);
            if (prev_attr != orig_real_attr) {
                (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(prev_attr);
            }
            if (prev_dist != orig_real_dist) {
                (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(prev_dist);
            }
        }
    } restore_global{orig_real_attr, orig_real_dist, prev_attr, prev_dist};

    // 1. Pre-installed test hooks must NOT be overwritten when loaded FMOD exports are stored.
    LiveAudioManager::store_loaded_3d_exports_for_tests(loaded_dummy_attr, loaded_dummy_dist);
    CHECK(LiveAudioManager::get_active_channel_3d_attr_fn_for_tests() == channel_set_attr);
    CHECK(LiveAudioManager::get_active_channel_3d_minmax_fn_for_tests() == channel_set_minmax);
    CHECK(LiveAudioManager::get_real_channel_3d_attr_fn_for_tests() == loaded_dummy_attr);
    CHECK(LiveAudioManager::get_real_channel_3d_minmax_fn_for_tests() == loaded_dummy_dist);

    // 2. When no test override is active, loading A then reloading B updates active pointers A -> B.
    (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(nullptr);
    (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(nullptr);
    LiveAudioManager::store_loaded_3d_exports_for_tests(loaded_dummy_attr, loaded_dummy_dist);
    CHECK(LiveAudioManager::get_active_channel_3d_attr_fn_for_tests() == loaded_dummy_attr);
    CHECK(LiveAudioManager::get_active_channel_3d_minmax_fn_for_tests() == loaded_dummy_dist);
    LiveAudioManager::store_loaded_3d_exports_for_tests(loaded_dummy_attr_b, loaded_dummy_dist_b);
    CHECK(LiveAudioManager::get_active_channel_3d_attr_fn_for_tests() == loaded_dummy_attr_b);
    CHECK(LiveAudioManager::get_active_channel_3d_minmax_fn_for_tests() == loaded_dummy_dist_b);

    // 2b. Restoring real FMOD pointer via set_channel_3d_*_fn_for_tests must clear is_override
    // so subsequent reloads still update active pointers.
    LiveAudioManager::store_loaded_3d_exports_for_tests(loaded_dummy_attr, loaded_dummy_dist);
    CHECK(LiveAudioManager::set_channel_3d_attr_fn_for_tests(channel_set_attr) == loaded_dummy_attr);
    CHECK(LiveAudioManager::set_channel_3d_attr_fn_for_tests(loaded_dummy_attr) == channel_set_attr);
    LiveAudioManager::store_loaded_3d_exports_for_tests(loaded_dummy_attr_b, loaded_dummy_dist_b);
    CHECK(LiveAudioManager::get_active_channel_3d_attr_fn_for_tests() == loaded_dummy_attr_b);
    CHECK(LiveAudioManager::get_active_channel_3d_minmax_fn_for_tests() == loaded_dummy_dist_b);

    // Re-install mock hooks for play_ogg_3d failure tests.
    (void)LiveAudioManager::set_channel_3d_attr_fn_for_tests(channel_set_attr);
    (void)LiveAudioManager::set_channel_3d_minmax_fn_for_tests(channel_set_minmax);

    // Register a virtual file overlay so play_ogg_3d receives non-empty audio bytes.
    // OverlayAndChannels normalizes virtual paths to lowercase before invoking callbacks.
    auto ov_cb = +[](const char* path, uint8_t** out_data, size_t* out_size, void*) -> nm_status_t {
        if (!path || std::strcmp(path, "audio/mods/fail3d.ogg") != 0) return NM_ERR_NOT_FOUND;
        auto* buf = static_cast<uint8_t*>(std::malloc(4));
        if (!buf) return NM_ERR_ALLOC_FAILED;
        buf[0] = 'O'; buf[1] = 'g'; buf[2] = 'g'; buf[3] = 'S';
        *out_data = buf;
        *out_size = 4;
        return NM_OK;
    };
    auto ov_free = +[](uint8_t* p, void*) { std::free(p); };

    OverlayAndChannels overlay;
    uint64_t ov_token = 0;
    CHECK(overlay.register_file_overlay(ov_cb, ov_free, nullptr, &ov_token) == NM_OK);

    LiveAudioManager::FmodPlay3DTestApi api{};
    api.create_sound = create_sound;
    api.play_sound = play_sound;
    api.sound_set_loop_count = +[](void* sound, int32_t count) -> int32_t {
        if (sound != &s_mock.fake_sound_token || count != -1) return 1;
        ++s_mock.loop_count_calls;
        return 0;
    };
    api.sound_release = sound_release;
    api.sound_set_3d_minmax = sound_set_minmax;
    api.channel_stop = channel_stop;
    api.channel_set_volume = channel_set_vol;
    api.channel_set_paused = channel_set_paused;
    api.system_update = sys_update;
    api.system_release = sys_release;

    int fake_sys = 0x3333;
    LiveAudioManager mgr;
    LiveAudioManager::FmodPlay3DTestApi saved_api{};
    mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay, &saved_api);
    struct ClearMgr {
        LiveAudioManager& m;
        LiveAudioManager::FmodPlay3DTestApi saved;
        ~ClearMgr() { m.clear_fmod_for_play_3d_tests(&saved); }
    } clear_mgr{mgr, saved_api};

    auto run_case = [&](const MockState& cfg, bool use_3d, nm_status_t expected, int exp_stops, int exp_releases,
                        bool null_set_paused = false) {
        s_mock = cfg;
        LiveAudioManager::FmodPlay3DTestApi case_api = api;
        if (null_set_paused) case_api.channel_set_paused = nullptr;
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, use_3d, case_api, &overlay);
        int32_t handle = 123;
        const nm_status_t st = mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &handle);
        CHECK(st == expected);
        CHECK(s_mock.channel_stops == exp_stops);
        CHECK(s_mock.sound_releases == exp_releases);
        if (expected == NM_OK) {
            CHECK(handle > 0);
        } else {
            CHECK(handle == 0);
        }
        return 0;
    };

    if (run_case(MockState{.create_rc = 31}, true, NM_ERR_INVALID_ARG, 0, 0) != 0) return 1;
    if (run_case(MockState{.create_null_sound = true}, true, NM_ERR_NOT_INITIALIZED, 0, 0) != 0) return 1;
    if (run_case(MockState{.sdist_rc = 30}, true, NM_ERR_INVALID_ARG, 0, 1) != 0) return 1;
    if (run_case(MockState{.play_rc = 30}, true, NM_ERR_INVALID_ARG, 0, 1) != 0) return 1;
    if (run_case(MockState{.play_null_channel = true}, true, NM_ERR_NOT_INITIALIZED, 0, 1) != 0) return 1;
    if (run_case(MockState{.cdist_rc = 30}, true, NM_ERR_INVALID_ARG, 1, 1) != 0) return 1;
    if (run_case(MockState{.cattr_rc = 36}, true, NM_ERR_INVALID_ARG, 1, 1) != 0) return 1;
    if (run_case(MockState{.cvol_rc = 29}, true, NM_ERR_INVALID_ARG, 1, 1) != 0) return 1;
    if (run_case(MockState{.cpause_rc = 30}, true, NM_ERR_INVALID_ARG, 1, 1) != 0) return 1;
    if (run_case(MockState{}, true, NM_ERR_NOT_INITIALIZED, 1, 1, /*null_set_paused=*/true) != 0) return 1;
    if (run_case(MockState{.cvol_rc = 29}, false, NM_ERR_INVALID_ARG, 1, 1) != 0) return 1;
    if (run_case(MockState{}, true, NM_OK, 0, 0) != 0) return 1;

    // 3. play_ogg (2D) failure must propagate FMOD error instead of synthesizing a playing fallback track.
    {
        s_mock = MockState{.cvol_rc = 29};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h2d = 123;
        CHECK(mgr.play_ogg("Audio/Mods/fail3d.ogg", 0.8f, 0, &h2d) == NM_ERR_INVALID_ARG);
        CHECK(h2d == 0);
        CHECK(s_mock.channel_stops == 1);
        CHECK(s_mock.sound_releases == 1);
    }

    // A failed setup that also fails cleanup stays silent and is retried on the next tick.
    for (bool spatial : {false, true}) {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, false, api, &overlay);
        s_mock = MockState{.sound_release_rc = 1, .channel_stop_rc = 1, .cvol_rc = 29};
        int32_t h = 123;
        const auto st = spatial
            ? mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0, 0, 0, 0.8f, 10, 200, 1, &h)
            : mgr.play_ogg("Audio/Mods/fail3d.ogg", 0.8f, 1, &h);
        CHECK(st == NM_ERR_INVALID_ARG && h == 0);
        CHECK(s_mock.loop_count_calls == 1 && s_mock.paused);
        CHECK(mgr.orphan_count_for_tests() == 1u);
        s_mock.channel_stop_rc = 0;
        mgr.tick_update();
        CHECK(s_mock.channel_stops == 2 && mgr.orphan_count_for_tests() == 1u);
        s_mock.sound_release_rc = 0;
        mgr.tick_update();
        CHECK(s_mock.channel_stops == 2 && s_mock.sound_releases_ok == 1);
        CHECK(mgr.orphan_count_for_tests() == 0u);
    }

    // 4. LiveAudioManager::set_volume must propagate FMOD error without mutating cached effective volume.
    {
        s_mock = MockState{};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t hv = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &hv) == NM_OK);
        s_mock.cvol_rc = 30;
        CHECK(mgr.set_volume(hv, 0.25f) == NM_ERR_INVALID_ARG);
        float eff = 0.0f;
        CHECK(mgr.get_effective_volume(hv, &eff) == NM_OK);
        CHECK(std::fabs(eff - 0.8f) < 1e-5f);
        s_mock.cvol_rc = 0;
        CHECK(mgr.set_volume(hv, 0.25f) == NM_OK);
        CHECK(mgr.get_effective_volume(hv, &eff) == NM_OK);
        CHECK(std::fabs(eff - 0.25f) < 1e-5f);
    }

    // Invalid sounds cannot be released again. A genuine failure must still
    // retain the sound, even if the setup error itself was INVALID_HANDLE.
    for (int32_t release_rc : {30, 1, 3}) {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{.sdist_rc = 30, .sound_release_rc = release_rc};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h_bad = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_bad) == NM_ERR_INVALID_ARG);
        CHECK(h_bad == 0);
        CHECK(mgr.orphan_count_for_tests() == (release_rc == 30 ? 0u : 1u));
        s_mock.sound_release_rc = 30;
        mgr.tick_update();
        CHECK(mgr.orphan_count_for_tests() == 0u);
        CHECK(s_mock.sound_releases == (release_rc == 30 ? 1 : 2));
        CHECK(mgr.reset() && s_mock.system_releases == 1);
    }

    // Also discharge an invalid sound that was owned by a published track.
    for (bool stop : {false, true}) {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{.sound_release_rc = 30};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h = 0;
        CHECK(mgr.play_ogg("Audio/Mods/fail3d.ogg", 0.8f, 1, &h) == NM_OK);
        if (stop) CHECK(mgr.stop(h) == NM_OK);
        CHECK(mgr.reset());
        CHECK(s_mock.sound_releases == 1 && s_mock.system_releases == 1);
    }

    // INVALID_HANDLE is terminal for systems too. Channel-only and transient
    // errors retain the system until another release succeeds.
    for (int32_t result : {30, 3, 1}) {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        s_mock = MockState{.sys_release_rc = result};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        CHECK(mgr.reset() == (result == 30));
        CHECK(mgr.has_fmod_system_for_tests() == (result != 30));
        s_mock.sys_release_rc = 0;
        CHECK(mgr.reset() && s_mock.system_releases == (result == 30 ? 1 : 2));
    }

    // Exercise the shim's own manager. Create and volume hold the audio lock,
    // while system release runs under the host initialization lock.
    for (bool during_create : {false, true}) {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        static TeardownAttempt backend, release;
        backend = {};
        release = {};
        s_mock = MockState{};
        auto callbacks = api;
        if (during_create) {
            callbacks.create_sound = +[](void*, const char*, uint32_t, void*, void** sound) -> int32_t {
                backend.run();
                *sound = &s_mock.fake_sound_token;
                return 0;
            };
        }
        callbacks.system_release = +[](void*) -> int32_t {
            release.run();
            return 30;
        };
        auto& shim = shim_audio_for_tests();
        shim.seed_fmod_for_play_3d_tests(&fake_sys, true, callbacks, &overlay);
        int32_t handle = 0;
        CHECK(nm_audio_play_ogg("Audio/Mods/fail3d.ogg", 0.8f, 1, &handle) == NM_OK && handle > 0);
        if (!during_create) {
            callbacks.channel_set_volume = +[](void*, float) -> int32_t { backend.run(); return 0; };
            shim.seed_fmod_for_play_3d_tests(&fake_sys, true, callbacks, &overlay);
            CHECK(nm_audio_set_volume(handle, 0.5f) == NM_OK);
        }
        CHECK(backend.rejected());
        CHECK((during_create ? nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x20000000ull, 0x10000u, nullptr)
                             : nm_shutdown()) == NM_OK);
        CHECK(release.rejected() && !shim.has_fmod_system_for_tests());
        shim.clear_fmod_for_play_3d_tests(&saved_api);
        if (during_create) CHECK(nm_shutdown() == NM_OK);
    }

    // 6. Genuine stop() failure must maintain strict single ownership in tracks_ (no duplicate orphan),
    // propagate error, keep fmod_system_ alive across reset() until recovery, and release each sound exactly once.
    {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h_stop = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_stop) == NM_OK);
        s_mock.channel_stop_rc = 1; // FMOD_ERR_BADCOMMAND (genuine failure in FMOD 2.03)
        s_mock.sound_release_rc = 1;
        CHECK(mgr.stop(h_stop) == NM_ERR_INVALID_DATA);
        CHECK(!s_mock.paused && s_mock.gain == 0.8f);
        CHECK(mgr.orphan_count_for_tests() == 0u);
        CHECK(!mgr.reset());
        CHECK(mgr.has_fmod_system_for_tests());
        CHECK(s_mock.system_releases == 0);
        CHECK(s_mock.sound_releases_ok == 0);
        s_mock.channel_stop_rc = 0;
        s_mock.sound_release_rc = 0;
        CHECK(mgr.reset());
        CHECK(!mgr.has_fmod_system_for_tests());
        CHECK(mgr.orphan_count_for_tests() == 0u);
        CHECK(s_mock.sound_releases_ok == 1);
        CHECK(s_mock.system_releases == 1);

        // Retry stop() succeeding followed by reset() must also release the sound exactly once.
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h_retry = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_retry) == NM_OK);
        s_mock.channel_stop_rc = 1;
        s_mock.sound_release_rc = 1;
        CHECK(mgr.stop(h_retry) == NM_ERR_INVALID_DATA);
        CHECK(mgr.orphan_count_for_tests() == 0u);
        s_mock.channel_stop_rc = 0;
        s_mock.sound_release_rc = 0;
        CHECK(mgr.stop(h_retry) == NM_OK);
        CHECK(s_mock.sound_releases_ok == 1);
        CHECK(mgr.reset());
        CHECK(s_mock.sound_releases_ok == 1);
        CHECK(s_mock.system_releases == 1);
    }

    // 6b. Naturally-ended one-shot channels (FMOD_ERR_INVALID_HANDLE=30 / FMOD_ERR_CHANNEL_STOLEN=3)
    // must NOT be recorded as permanent orphans or fail stop()/reset(), whereas 11 (FMOD_ERR_DSP_SILENCE) MUST fail.
    {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        int32_t h_ended1 = 0, h_ended2 = 0, h_dsp = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_ended1) == NM_OK);
        s_mock.channel_stop_rc = 30;
        CHECK(mgr.stop(h_ended1) == NM_OK);
        CHECK(mgr.orphan_count_for_tests() == 0u);
        s_mock.channel_stop_rc = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_ended2) == NM_OK);
        s_mock.channel_stop_rc = 3;
        CHECK(mgr.stop(h_ended2) == NM_OK);
        CHECK(mgr.orphan_count_for_tests() == 0u);
        s_mock.channel_stop_rc = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_dsp) == NM_OK);
        s_mock.channel_stop_rc = 11; // FMOD_ERR_DSP_SILENCE is NOT a stolen/expired handle in FMOD 2.03
        CHECK(mgr.stop(h_dsp) == NM_ERR_INVALID_DATA);
        s_mock.channel_stop_rc = 0;
        CHECK(mgr.reset());
    }

    // 6c. Stolen looping channels must release their sound immediately on tick_update()/is_playing()
    // and on fallback-3D set_listener_3d_attributes() BEFORE reset().
    {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{};
        LiveAudioManager::FmodPlay3DTestApi api_q = api;
        api_q.channel_is_playing = +[](void*, int32_t* out_playing) -> int32_t {
            if (out_playing) *out_playing = (s_mock.is_playing_rc == 0) ? 1 : 0;
            return s_mock.is_playing_rc;
        };
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api_q, &overlay);
        int32_t h_loop = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 1, &h_loop) == NM_OK);
        s_mock.is_playing_rc = 3; // FMOD_ERR_CHANNEL_STOLEN
        mgr.tick_update();
        CHECK(s_mock.sound_releases_ok == 1);
        int32_t loop_playing = 1;
        CHECK(mgr.is_playing(h_loop, &loop_playing) == NM_OK && loop_playing == 0);
        // Fallback-3D stolen loop must release immediately on set_listener_3d_attributes().
        s_mock.is_playing_rc = 0;
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, false, api_q, &overlay);
        int32_t h_fb_loop = 0;
        s_mock.cvol_rc = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 1, &h_fb_loop) == NM_OK);
        s_mock.cvol_rc = 3;
        CHECK(mgr.set_listener_3d_attributes(5.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, -1.0f) == NM_OK);
        CHECK(s_mock.sound_releases_ok == 2);
        int32_t fb_playing = 1;
        CHECK(mgr.is_playing(h_fb_loop, &fb_playing) == NM_OK && fb_playing == 0);
        s_mock.cvol_rc = 0;
        CHECK(mgr.reset());
    }

    // 7. INT32_MAX handle exhaustion must fail closed with NM_ERR_QUEUE_FULL instead of wrapping to 1.
    {
        mgr.clear_fmod_for_play_3d_tests(&saved_api);
        mgr.set_accepting(true);
        s_mock = MockState{};
        mgr.seed_fmod_for_play_3d_tests(&fake_sys, true, api, &overlay);
        mgr.set_next_handle_for_tests(std::numeric_limits<int32_t>::max());
        int32_t h_max = 0;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_max) == NM_OK);
        CHECK(h_max == std::numeric_limits<int32_t>::max());
        int32_t h_over = 99;
        CHECK(mgr.play_ogg_3d("Audio/Mods/fail3d.ogg", 0.0f, 0.0f, 0.0f, 0.8f, 10.0f, 200.0f, 0, &h_over) == NM_ERR_QUEUE_FULL);
        CHECK(h_over == 0);
        mgr.set_next_handle_for_tests(100);
    }

    CHECK(overlay.unregister_file_overlay(ov_token) == NM_OK);
    ++g_tests_passed;
    return 0;
}
#endif

int test_event_track_cap_synthetic() {
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);

    int32_t handles[262] = {};
    for (int i = 0; i < 262; ++i) {
        char name[64] = {};
        std::snprintf(name, sizeof(name), "event:/Mods/CapTest/Sound%d", i);
        CHECK(nm_audio_play_event(name, 0.5f, &handles[i]) == NM_OK);
        CHECK(handles[i] > 0);
    }

    int32_t active_count = 0;
    for (int i = 0; i < 262; ++i) {
        int32_t playing = 0;
        CHECK(nm_audio_is_playing(handles[i], &playing) == NM_OK);
        if (i < 6) {
            CHECK(playing == 0);
        } else {
            CHECK(playing == 1);
            ++active_count;
        }
    }
    CHECK(active_count == 256);

    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

int test_audio_lifecycle() {
    if (test_shim_reset_failure_propagation() != 0) return 1;
    if (test_event_track_cap_synthetic() != 0) return 1;
#if defined(_WIN32)
    if (test_play_ogg_3d_failure_semantics() != 0) return 1;
#endif
    return 0;
}

int test_abi_0110_live_effects_bones_and_shader_diag() {
    // 1. ABI 0.11.0 layout & struct sizes
    CHECK(NM_ABI_VERSION == 0x00000C00u);
    CHECK(sizeof(nm_abi_table_t) == 1936u);
    CHECK(sizeof(nm_actor_state_t) == 64u);
    CHECK(sizeof(nm_effect_placement_t) == 40u);
    CHECK(offsetof(nm_actor_state_t, animation_elapsed_time) == 0x30u);
    CHECK(offsetof(nm_actor_state_t, animation_duration) == 0x34u);
    CHECK(offsetof(nm_actor_state_t, animation_playback_speed) == 0x38u);
    CHECK(offsetof(nm_actor_state_t, animation_normalized_progress) == 0x3cu);
    CHECK(offsetof(nm_abi_table_t, world_play_effect_ex) == 8u + 233u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_effect_set_transform) == 8u + 234u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_effect_set_param) == 8u + 235u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_effect_stop) == 8u + 236u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_preload_effect) == 8u + 237u * 8u);
    CHECK(offsetof(nm_abi_table_t, set_shader_diag_callback) == 8u + 238u * 8u);
    CHECK(offsetof(nm_abi_table_t, world_get_bone_world_position) == 8u + 239u * 8u);

    const nm_abi_table_t* tbl = nullptr;
    CHECK(nm_get_abi_table(&tbl) == NM_OK && tbl != nullptr);
    CHECK(tbl->world_play_effect_ex == &nm_world_play_effect_ex);
    CHECK(tbl->world_effect_set_transform == &nm_world_effect_set_transform);
    CHECK(tbl->world_effect_set_param == &nm_world_effect_set_param);
    CHECK(tbl->world_effect_stop == &nm_world_effect_stop);
    CHECK(tbl->world_preload_effect == &nm_world_preload_effect);
    CHECK(tbl->set_shader_diag_callback == &nm_set_shader_diag_callback);
    CHECK(tbl->world_get_bone_world_position == &nm_world_get_bone_world_position);

    // 2. Effect handle generation tracking & stale-handle rejection
    nativemods::Phase5Services p5;
    p5.clear_effect_handles();
    CHECK(p5.active_effect_handle_count_for_tests() == 0u);
    const nm_effect_handle_t h1 = p5.register_effect_handle_for_tests(0x1000u, 42u);
    CHECK(h1 != 0u);
    uint64_t ptr = 0u;
    uint32_t eid = 0u;
    CHECK(p5.lookup_effect_handle_for_tests(h1, &ptr, &eid) && ptr == 0x1000u && eid == 42u);
    CHECK(p5.world_effect_stop(h1, 0u) == NM_OK);
    CHECK(!p5.lookup_effect_handle_for_tests(h1, nullptr, nullptr));
    CHECK(p5.world_effect_stop(h1, 0u) == NM_ERR_NOT_FOUND);
    const nm_effect_handle_t h2 = p5.register_effect_handle_for_tests(0x2000u, 99u);
    CHECK(h2 != h1); // generation bumped on reused slot
    CHECK(!p5.lookup_effect_handle_for_tests(h1, nullptr, nullptr));
    CHECK(p5.world_effect_set_param(h2, "Intensity", 1.0f, 0.5f, 0.0f, 1.0f) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(p5.world_effect_set_param(h2, "", 1.0f, 0.0f, 0.0f, 0.0f) == NM_ERR_INVALID_ARG);
    p5.clear_effect_handles();
    CHECK(p5.active_effect_handle_count_for_tests() == 0u);

    // Instance isolation: clearing on instance B must not clear or resolve instance A's handles,
    // and must not zero or underflow instance A's active counter.
    nativemods::Phase5Services p5_b;
    const nm_effect_handle_t ha = p5.register_effect_handle_for_tests(0x3000u, 101u);
    CHECK(p5.active_effect_handle_count_for_tests() == 1u);
    CHECK(p5.has_active_effect_handles());
    CHECK(p5_b.active_effect_handle_count_for_tests() == 0u);
    CHECK(!p5_b.has_active_effect_handles());
    CHECK(!p5_b.lookup_effect_handle_for_tests(ha, nullptr, nullptr));
    p5_b.clear_effect_handles();
    CHECK(p5.active_effect_handle_count_for_tests() == 1u);
    CHECK(p5.has_active_effect_handles());
    CHECK(p5.lookup_effect_handle_for_tests(ha, &ptr, &eid) && ptr == 0x3000u && eid == 101u);
    CHECK(p5.world_effect_stop(ha, 0u) == NM_OK);
    CHECK(p5.active_effect_handle_count_for_tests() == 0u);
    CHECK(!p5.has_active_effect_handles());

    // Reject zero entity_ptr or zero entity_id (never mint an un-stoppable handle).
    CHECK(p5.register_effect_handle_for_tests(0x4000u, 0u) == 0u);
    CHECK(p5.register_effect_handle_for_tests(0u, 55u) == 0u);
    CHECK(p5.active_effect_handle_count_for_tests() == 0u);

    // invalidate_effect_handles_for_entity: removes all matching handles, preserves others,
    // bumps generation, and keeps active count exact.
    const nm_effect_handle_t hm1 = p5.register_effect_handle_for_tests(0x4100u, 201u);
    const nm_effect_handle_t hm2 = p5.register_effect_handle_for_tests(0x4100u, 201u);
    const nm_effect_handle_t ho1 = p5.register_effect_handle_for_tests(0x4200u, 202u);
    CHECK(hm1 != 0u && hm2 != 0u && ho1 != 0u);
    CHECK(p5.active_effect_handle_count_for_tests() == 3u);
    p5.invalidate_effect_handles_for_entity(0x4100u);
    CHECK(p5.active_effect_handle_count_for_tests() == 1u);
    CHECK(!p5.lookup_effect_handle_for_tests(hm1, nullptr, nullptr));
    CHECK(!p5.lookup_effect_handle_for_tests(hm2, nullptr, nullptr));
    CHECK(p5.lookup_effect_handle_for_tests(ho1, &ptr, &eid) && ptr == 0x4200u && eid == 202u);
    const nm_effect_handle_t hm3 = p5.register_effect_handle_for_tests(0x4100u, 201u);
    CHECK(hm3 != hm1 && hm3 != hm2); // generation bumped

    // invalidate_all_effect_handles_no_destroy: bulk invalidates and zeroes active count.
    p5.invalidate_all_effect_handles_no_destroy();
    CHECK(p5.active_effect_handle_count_for_tests() == 0u);
    CHECK(!p5.has_active_effect_handles());
    CHECK(!p5.lookup_effect_handle_for_tests(ho1, nullptr, nullptr));
    CHECK(!p5.lookup_effect_handle_for_tests(hm3, nullptr, nullptr));

    // Preload deduplication/cap & safe refcount decrement (releases down to 0, never underflows to -1).
    CHECK(p5.track_preloaded_effect_handle_for_tests(0x9000u));
    CHECK(!p5.track_preloaded_effect_handle_for_tests(0x9000u)); // duplicate rejected
    CHECK(p5.preloaded_effect_handle_count_for_tests() == 1u);
    for (uint64_t i = 1u; i < 2100u; ++i) {
        (void)p5.track_preloaded_effect_handle_for_tests(0x9000u + i * 0x10u);
    }
    CHECK(p5.preloaded_effect_handle_count_for_tests() == 2048u); // capped at 2048
    CHECK(!p5.track_preloaded_effect_handle_for_tests(0xCAFEBABEu));
    p5.clear_effect_handles();
    CHECK(p5.preloaded_effect_handle_count_for_tests() == 0u);

    int32_t rc_val = 3;
    CHECK(nativemods::Phase5Services::safe_decrement_res_refcount_for_tests(&rc_val) && rc_val == 2);
    CHECK(nativemods::Phase5Services::safe_decrement_res_refcount_for_tests(&rc_val) && rc_val == 1);
    CHECK(nativemods::Phase5Services::safe_decrement_res_refcount_for_tests(&rc_val) && rc_val == 0);
    CHECK(!nativemods::Phase5Services::safe_decrement_res_refcount_for_tests(&rc_val) && rc_val == 0);
    rc_val = -5;
    CHECK(!nativemods::Phase5Services::safe_decrement_res_refcount_for_tests(&rc_val) && rc_val == -5);

    // Finite offset addition and int32-clamped grid conversion guards.
    float sum_out = 0.0f;
    CHECK(nativemods::Phase5Services::add_world_offset_finite(100.0f, 5.5f, &sum_out) && sum_out == 105.5f);
    CHECK(!nativemods::Phase5Services::add_world_offset_finite(3.0e38f, 3.0e38f, &sum_out));
    CHECK(!nativemods::Phase5Services::add_world_offset_finite(
        std::numeric_limits<float>::quiet_NaN(), 1.0f, &sum_out));
    CHECK(nativemods::Phase5Services::world_coord_to_grid_clamped(250.0f) == 23);
    CHECK(nativemods::Phase5Services::world_coord_to_grid_clamped(1.0e20f) ==
          std::numeric_limits<int32_t>::max());
    CHECK(nativemods::Phase5Services::world_coord_to_grid_clamped(-1.0e20f) ==
          std::numeric_limits<int32_t>::min());
    CHECK(nativemods::Phase5Services::world_coord_to_grid_clamped(
        std::numeric_limits<float>::quiet_NaN()) == 0);

    // Scaled Render+0x12C bounds overflow guard.
    const float base_b[3] = {10.0f, 20.0f, 30.0f};
    const float huge_b[3] = {1.0e38f, 1.0f, 1.0f};
    const float neg_huge_b[3] = {-1.0e38f, 1.0f, 1.0f};
    const float nan_b[3] = {std::numeric_limits<float>::quiet_NaN(), 1.0f, 1.0f};
    float scaled_b[3]{};
    CHECK(nativemods::Phase5Services::scale_bounds_finite(base_b, 2.5f, scaled_b) &&
          scaled_b[0] == 25.0f && scaled_b[1] == 50.0f && scaled_b[2] == 75.0f);
    CHECK(!nativemods::Phase5Services::scale_bounds_finite(huge_b, 10.0f, scaled_b));
    CHECK(!nativemods::Phase5Services::scale_bounds_finite(neg_huge_b, 10.0f, scaled_b));
    CHECK(!nativemods::Phase5Services::scale_bounds_finite(
        base_b, std::numeric_limits<float>::quiet_NaN(), scaled_b));
    CHECK(!nativemods::Phase5Services::scale_bounds_finite(nan_b, 1.0f, scaled_b));

    // 3. MurmurHash2-32 bone name hashing (matches PoE 0x05cf010)
    CHECK(nativemods::Phase5Services::hash_bone_name_murmur2("", 0u) == 0u);
    const uint32_t h_head = nativemods::Phase5Services::hash_bone_name_murmur2("head", 4u);
    CHECK(h_head != 0u && h_head == nativemods::Phase5Services::hash_bone_name_murmur2("head", 4u));
    // Non-ASCII byte (>0x7F) clamped to '?'
    const char non_ascii[2] = {'a', static_cast<char>(0xC3)};
    const char clamped[2]   = {'a', '?'};
    CHECK(nativemods::Phase5Services::hash_bone_name_murmur2(non_ascii, 2u) ==
          nativemods::Phase5Services::hash_bone_name_murmur2(clamped, 2u));

    // 4. Shader & effect-graph error prefix filtering, SSO bounds, drain, and callback routing
    using nativemods::LiveEngineHooks;
    CHECK(LiveEngineHooks::matches_shader_diag_message("Failed to create effect graph node \"Foo\" in graph \"Bar\""));
    CHECK(LiveEngineHooks::matches_shader_diag_message("[SHADER] Compilation error: undeclared identifier"));
    CHECK(LiveEngineHooks::matches_shader_diag_message("[DXC] Shader compiled with errors: syntax error"));
    CHECK(LiveEngineHooks::matches_shader_diag_message("[DXC] Failed to compile shader (error)"));
    CHECK(!LiveEngineHooks::matches_shader_diag_message("Normal info log line"));
    CHECK(!LiveEngineHooks::matches_shader_diag_message(""));

    // Verify POD UTF-16 extraction rejects corrupt SSO (cap < 8 && size > 7) and accepts heap string.
    struct FakeMsvcWString {
        union {
            uint16_t        buf[8];
            const uint16_t* ptr;
        };
        uint64_t size;
        uint64_t cap;
    };
    uint16_t extracted[128]{};
    size_t extracted_len = 0u;
    FakeMsvcWString bad_sso{};
    bad_sso.size = 16u;
    bad_sso.cap = 7u;
    CHECK(!LiveEngineHooks::extract_shader_diag_utf16_for_tests(
        &bad_sso, extracted, 128u, &extracted_len));

    static constexpr char16_t kGoodDiag[] = u"[SHADER] Compilation error: test";
    FakeMsvcWString good_heap{};
    good_heap.ptr = reinterpret_cast<const uint16_t*>(kGoodDiag);
    good_heap.size = (sizeof(kGoodDiag) / sizeof(char16_t)) - 1u;
    good_heap.cap = 64u;
    CHECK(LiveEngineHooks::extract_shader_diag_utf16_for_tests(
        &good_heap, extracted, 128u, &extracted_len));
    CHECK(extracted_len == good_heap.size);

    // Active-call drain blocks until in-flight detour exits.
    LiveEngineHooks::enter_shader_diag_call_for_tests();
    CHECK(!LiveEngineHooks::drain_shader_diag_calls(5u));
    LiveEngineHooks::leave_shader_diag_call_for_tests();
    CHECK(LiveEngineHooks::drain_shader_diag_calls(50u));

    struct DiagCap { int count = 0; uint32_t last_cat = 0; uint32_t last_lvl = 0; std::string last_msg; } cap;
    auto cb = +[](uint32_t cat, uint32_t lvl, const char* msg, void* ud) {
        auto* c = static_cast<DiagCap*>(ud);
        c->count++;
        c->last_cat = cat;
        c->last_lvl = lvl;
        c->last_msg = msg ? msg : "";
    };
    LiveEngineHooks hooks;
    CHECK(!LiveEngineHooks::has_shader_diag_callback_for_tests());
    CHECK(hooks.set_shader_diag_callback(cb, &cap) == NM_OK);
    CHECK(LiveEngineHooks::has_shader_diag_callback_for_tests());
    LiveEngineHooks::dispatch_shader_diag_message(0x13cb2f72u, 1u, "Normal log skipped");
    CHECK(cap.count == 0);
    LiveEngineHooks::dispatch_shader_diag_message(0x13cb2f72u, 1u, "Failed to create effect graph node \"MyMod_Node\"");
    CHECK(cap.count == 1 && cap.last_cat == 0x13cb2f72u && cap.last_lvl == 1u);
    hooks.reset(nullptr);
    CHECK(!LiveEngineHooks::has_shader_diag_callback_for_tests());
    LiveEngineHooks::dispatch_shader_diag_message(0x13cb2f72u, 1u, "Failed to create effect graph node \"AfterReset\"");
    CHECK(cap.count == 1);

    // set_shader_diag_callback(nullptr, nullptr) drains in-flight worker callbacks before returning.
    struct DrainSync {
        std::atomic<bool> entered{false};
        std::atomic<bool> release{false};
        std::atomic<bool> exited{false};
    } sync;
    auto slow_cb = +[](uint32_t, uint32_t, const char*, void* ud) {
        auto* s = static_cast<DrainSync*>(ud);
        s->entered.store(true, std::memory_order_release);
        while (!s->release.load(std::memory_order_acquire)) {
            std::this_thread::yield();
        }
        s->exited.store(true, std::memory_order_release);
    };
    CHECK(hooks.set_shader_diag_callback(slow_cb, &sync) == NM_OK);
    std::thread worker([]() {
        LiveEngineHooks::dispatch_shader_diag_message(
            0x13cb2f72u, 2u, "[DXC] Failed to compile shader (drain test)");
    });
    while (!sync.entered.load(std::memory_order_acquire)) {
        std::this_thread::yield();
    }
    std::thread releaser([&sync]() {
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
        sync.release.store(true, std::memory_order_release);
    });
    CHECK(hooks.set_shader_diag_callback(nullptr, nullptr) == NM_OK);
    CHECK(sync.exited.load(std::memory_order_acquire));
    worker.join();
    releaser.join();

    // Re-entrant unregister from inside callback clears hook but returns NM_ERR_QUEUE_FULL.
    struct ReentrantCtx {
        LiveEngineHooks* hooks = nullptr;
        nm_status_t      unreg_status = NM_OK;
        bool             has_cb_after_unreg = true;
    } rctx{&hooks, NM_OK, true};
    auto reentrant_cb = +[](uint32_t, uint32_t, const char*, void* ud) {
        auto* ctx = static_cast<ReentrantCtx*>(ud);
        ctx->unreg_status = ctx->hooks->set_shader_diag_callback(nullptr, nullptr);
        ctx->has_cb_after_unreg = LiveEngineHooks::has_shader_diag_callback_for_tests();
    };
    CHECK(hooks.set_shader_diag_callback(reentrant_cb, &rctx) == NM_OK);
    LiveEngineHooks::dispatch_shader_diag_message(
        0x13cb2f72u, 2u, "[SHADER] Compilation error: reentrant unregister test");
    CHECK(rctx.unreg_status == NM_ERR_QUEUE_FULL);
    CHECK(!rctx.has_cb_after_unreg);
    CHECK(!LiveEngineHooks::has_shader_diag_callback_for_tests());
    CHECK(hooks.set_shader_diag_callback(nullptr, nullptr) == NM_OK);

    // Throwing callback must not escape dispatch or leak inflight counter.
    auto throw_cb = +[](uint32_t, uint32_t, const char*, void*) {
        throw std::runtime_error("boom");
    };
    CHECK(hooks.set_shader_diag_callback(throw_cb, nullptr) == NM_OK);
    LiveEngineHooks::dispatch_shader_diag_message(
        0x13cb2f72u, 2u, "[SHADER] Compilation error: throw test");
    CHECK(hooks.set_shader_diag_callback(nullptr, nullptr) == NM_OK);

    // LiveEngineHooks::reset(nullptr) propagates shader-diag active-call drain timeout.
    LiveEngineHooks::enter_shader_diag_call_for_tests();
    CHECK(!hooks.reset(nullptr));
    LiveEngineHooks::leave_shader_diag_call_for_tests();
    CHECK(hooks.reset(nullptr));

    // ActiveWork (g_active_work / t_work_depth) balance across detour_log_write_message
    // and Win64 SEH unwind (RtlUnwindEx bypasses MinGW C++ destructors, so cleanup must
    // release ActiveWork explicitly or nm_shutdown() would fail).
    {
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
#if defined(_WIN32)
        struct DetourCap {
            int count = 0;
        } dcap;
        auto detour_cb = +[](uint32_t, uint32_t, const char*, void* ud) {
            ++static_cast<DetourCap*>(ud)->count;
        };
        CHECK(nm_set_shader_diag_callback(detour_cb, &dcap) == NM_OK);
        LiveEngineHooks::invoke_log_write_message_detour_for_tests(
            0x13cb2f72u, 0ull, 1u, 2u, 0u, 0ull, &good_heap);
        CHECK(dcap.count == 1);
        CHECK(LiveEngineHooks::drain_shader_diag_calls(50u));
        CHECK(nm_set_shader_diag_callback(nullptr, nullptr) == NM_OK);
#  if !defined(_MSC_VER) && defined(__x86_64__) && defined(__SEH__)
        struct SehUnwindCtx {
            std::jmp_buf jb{};
            int          cb_entered = 0;
        } uctx;
        auto unwind_cb = +[](uint32_t, uint32_t, const char*, void* ud) {
            auto* u = static_cast<SehUnwindCtx*>(ud);
            ++u->cb_entered;
            std::longjmp(u->jb, 1);
        };
        CHECK(nm_set_shader_diag_callback(unwind_cb, &uctx) == NM_OK);
        struct SetjmpRunner {
            __attribute__((noinline)) static bool run(
                SehUnwindCtx* u_in, const FakeMsvcWString* msg_in) {
                SehUnwindCtx* volatile u = u_in;
                const FakeMsvcWString* volatile msg = msg_in;
                if (setjmp(u->jb) == 0) {
                    LiveEngineHooks::invoke_log_write_message_detour_for_tests(
                        0x13cb2f72u, 0ull, 1u, 2u, 0u, 0ull, msg);
                    return false;
                }
                return true;
            }
        };
        CHECK(SetjmpRunner::run(&uctx, &good_heap));
        CHECK(uctx.cb_entered == 1);
        CHECK(LiveEngineHooks::drain_shader_diag_calls(50u));
        CHECK(nm_set_shader_diag_callback(nullptr, nullptr) == NM_OK);
        // Verify g_in_shader_diag_detour was cleared on unwind by dispatching again.
        CHECK(nm_set_shader_diag_callback(detour_cb, &dcap) == NM_OK);
        LiveEngineHooks::invoke_log_write_message_detour_for_tests(
            0x13cb2f72u, 0ull, 1u, 2u, 0u, 0ull, &good_heap);
        CHECK(dcap.count == 2);
        CHECK(nm_set_shader_diag_callback(nullptr, nullptr) == NM_OK);
#  endif
#endif
        // Verify g_active_work == 0 and t_work_depth == 0 (shutdown fails if either leaked).
        CHECK(nm_shutdown() == NM_OK);
    }

    // Non-finite base_bounds must not be persisted on FX handle slots.
    {
        nativemods::Phase5Services p5;
        static_assert(noexcept(p5.clear_effect_handles()));
        const float nan_bounds[3] = {
            std::numeric_limits<float>::quiet_NaN(), 1.0f, 1.0f
        };
        const nm_effect_handle_t nh = p5.register_effect_handle_for_tests(0x1000ull, 42u, nan_bounds);
        CHECK(nh != 0u);
        bool has_bounds = true;
        CHECK(p5.lookup_effect_handle_for_tests(nh, nullptr, nullptr, &has_bounds));
        CHECK(!has_bounds);
        p5.store_effect_base_bounds_for_tests(nh, nan_bounds);
        has_bounds = true;
        CHECK(p5.lookup_effect_handle_for_tests(nh, nullptr, nullptr, &has_bounds));
        CHECK(!has_bounds);

        // Multi-batch zero-allocation clear_effect_handles (> 64 handles + preloaded handles).
        std::vector<nm_effect_handle_t> batch_handles;
        for (uint32_t i = 0u; i < 150u; ++i) {
            const nm_effect_handle_t bh =
                p5.register_effect_handle_for_tests(0x2000ull + i * 0x10ull, 100u + i);
            CHECK(bh != 0u);
            batch_handles.push_back(bh);
        }
        CHECK(p5.track_preloaded_effect_handle_for_tests(0xCAFE0001ull));
        CHECK(p5.track_preloaded_effect_handle_for_tests(0xCAFE0002ull));
        CHECK(p5.active_effect_handle_count_for_tests() == 151u);
        CHECK(p5.preloaded_effect_handle_count_for_tests() == 2u);
        p5.clear_effect_handles();
        CHECK(p5.active_effect_handle_count_for_tests() == 0u);
        CHECK(!p5.has_active_effect_handles());
        CHECK(p5.preloaded_effect_handle_count_for_tests() == 0u);
        CHECK(!p5.lookup_effect_handle_for_tests(nh));
        for (nm_effect_handle_t bh : batch_handles) {
            CHECK(!p5.lookup_effect_handle_for_tests(bh));
        }
    }

    // 4b. Verify all newly registered 3.29.3d symbols resolve via address_table.
    CHECK(nm_initialize_for_build(NM_BUILD_3_29_3D_328228, 0x140000000ull, 0x10000u, nullptr) == NM_OK);
    const char* kNewSymbols[] = {
        "runtime.log_write_message",
        "world.positioned_set_rotation",
        "world.positioned_set_world_xy",
        "world.effect_res_mgr_get_or_load",
        "components.get_animated",
        "components.get_animation_controller",
        "components.get_client_animation_controller",
        "world.skeleton_find_bone_by_hash",
        "world.skeleton_get_bone_count",
        "world.get_bone_world_position",
    };
    for (const char* sym_name : kNewSymbols) {
        nm_symbol_info_t sinfo{};
        CHECK(nm_lookup_symbol(sym_name, &sinfo) == NM_OK);
        CHECK(sinfo.rva != 0u);
        CHECK(sinfo.status == NM_SYM_STATUS_STATIC_VERIFIED);
    }
    CHECK(nm_shutdown() == NM_OK);

    // 5. Argument validation & build-ID gating on ABI 0.11.0 C exports
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
    nm_effect_handle_t out_h = 123u;
    CHECK(nm_world_play_effect_ex(nullptr, nullptr, &out_h) == NM_ERR_INVALID_ARG);
    nm_effect_placement_t bad_p{};
    bad_p.struct_size = sizeof(bad_p);
    bad_p.kind = 99u;
    CHECK(nm_world_play_effect_ex("Metadata/Effects/Test.ao", &bad_p, &out_h) == NM_ERR_INVALID_ARG);
    bad_p.kind = NM_EFFECT_AT_WORLD_POINT;
    bad_p.scale = 1.0f;
    CHECK(nm_world_play_effect_ex("Metadata/Effects/Test.ao", &bad_p, &out_h) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_world_preload_effect("Metadata/Effects/Test.ao") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_world_preload_effect("Metadata/Effects/Test.txt") == NM_ERR_INVALID_ARG);
    out_h = 123u;
    CHECK(nm_world_play_effect_ex("Metadata/Effects/Test.epk", &bad_p, &out_h) == NM_ERR_INVALID_ARG);
    CHECK(out_h == 0u);
    CHECK(nm_world_preload_effect("Metadata/Effects/Test.epk") == NM_ERR_INVALID_ARG);
    float bx = 0.0f, by = 0.0f, bz = 0.0f;
    CHECK(nm_world_get_bone_world_position(0u, "", &bx, &by, &bz) == NM_ERR_INVALID_ARG);
    CHECK(nm_world_get_bone_world_position(0u, "head", &bx, &by, &bz) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_shutdown() == NM_OK);

    // Non-3.29.3d build must never jump into hardcoded 3.29.3d RVAs.
    CHECK(nm_initialize_for_build(NM_BUILD_3_29_3C_328126, 0x140000000ull, 0x10000u, nullptr) == NM_OK);
    CHECK(nm_world_play_effect_ex("Metadata/Effects/Test.ao", &bad_p, &out_h) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_world_preload_effect("Metadata/Effects/Test.ao") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_world_get_bone_world_position(0u, "head", &bx, &by, &bz) == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_shutdown() == NM_OK);

    ++g_tests_passed;
    return 0;
}

int test_extreme_trace() {
    using namespace nativemods::trace;
    namespace fs = std::filesystem;

    // 1. Disabled mode & channel parsing.
    CHECK(parse_channels("") == 0u);
    CHECK(parse_channels(nullptr) == 0u);
    CHECK(parse_channels("input,frame,hooks") == (kChInput | kChFrame | kChHooks));
    CHECK(parse_channels("all") == kChAll);
    CHECK(parse_channels("ui, net") == (kChUi | kChNet));
    CHECK(!enabled(kChInput));
    CHECK(dump_vk() == 0u);
    CHECK(output_path().empty());
    CHECK(total_dropped() == 0u);
    CHECK(current_present_frame() == 0u);

    // 2. SPSC ring wrap-around, overflow, and dropped counter.
    {
        SpscRing<uint64_t, 8> ring; // usable capacity = 7
        for (uint64_t i = 0; i < 7; ++i) {
            CHECK(ring.try_push(i));
        }
        CHECK(ring.dropped() == 0u);
        CHECK(!ring.try_push(99));
        CHECK(!ring.try_push(100));
        CHECK(ring.dropped() == 2u);

        uint64_t v = 0;
        for (uint64_t i = 0; i < 4; ++i) {
            CHECK(ring.try_pop(v));
            CHECK(v == i);
        }
        // Wrap around.
        for (uint64_t i = 10; i < 14; ++i) {
            CHECK(ring.try_push(i));
        }
        CHECK(ring.dropped() == 2u);
        std::vector<uint64_t> got;
        while (ring.try_pop(v)) got.push_back(v);
        const std::vector<uint64_t> expected = {4, 5, 6, 10, 11, 12, 13};
        CHECK(got == expected);
        CHECK(ring.empty());
    }

    // 3. Cursor delta filter + flush immediately before button event.
    {
        CursorDeltaFilter f;
        f.reset(8);
        CHECK(f.on_move(100, 100));   // first move always emits
        CHECK(!f.on_move(103, 102));  // manhattan = 5 < 8
        CHECK(!f.on_move(104, 103));  // manhattan = 7 < 8
        CHECK(f.on_move(104, 104));   // manhattan = 8 >= 8
        CHECK(!f.on_move(106, 105));  // manhattan = 3 < 8
        int32_t fx = 0, fy = 0;
        CHECK(f.flush_before_button(106, 105, fx, fy));
        CHECK(fx == 106 && fy == 105);
        CHECK(!f.flush_before_button(106, 105, fx, fy)); // already emitted
    }

    // 4. JSON escaping & NDJSON slot schema.
    {
        const std::string esc = json_escape("a\"b\\c\nd\te\x01");
        CHECK(esc == "a\\\"b\\\\c\\nd\\te\\u0001");

        TraceSlot hs{};
        hs.qpc = 1050;
        hs.sim_frame = 3;
        hs.present_frame = 2;
        hs.tid = 42;
        hs.kind = SlotKind::HookEvent;
        std::snprintf(hs.data.hook.cat, sizeof(hs.data.hook.cat), "overlay");
        std::snprintf(hs.data.hook.id, sizeof(hs.data.hook.id), "read_range");
        std::snprintf(hs.data.hook.result, sizeof(hs.data.hook.result), "ok");
        std::snprintf(hs.data.hook.detail, sizeof(hs.data.hook.detail), "mods/\"foo\".json");
        const std::string line = format_slot_ndjson(hs, 1000, 1000000);
        CHECK(line.find("\"type\":\"hook\"") != std::string::npos);
        CHECK(line.find("\"qpc\":1050") != std::string::npos);
        CHECK(line.find("\"detail\":\"mods/\\\"foo\\\".json\"") != std::string::npos);
        CHECK(!line.empty() && line.back() == '\n');
    }

    // 5. End-to-end file mode: 3-ring QPC merge-sort ordering + clean shutdown flush.
    {
        const fs::path tmp_path = fs::temp_directory_path() / "lece_extreme_trace_test.ndjson";
        std::error_code ec;
        fs::remove(tmp_path, ec);

        Config cfg{};
        cfg.mask = kChInput | kChFrame | kChHooks;
        cfg.out_path = tmp_path.string();
        cfg.move_threshold_px = 8;
        init_with_config(cfg);
        CHECK(enabled(kChInput));
        CHECK(enabled(kChFrame));
        CHECK(enabled(kChHooks));

        // Emit across all 3 producer rings.
        record_sim_frame(1, 16.7);
        record_present_frame(1); // dx12
        record_wndproc(0x0200u, 0, static_cast<intptr_t>((100 << 16) | 100), false, false, false);
        record_wndproc(0x0200u, 0, static_cast<intptr_t>((102 << 16) | 102), false, false, false);
        record_wndproc(0x0201u, 0, static_cast<intptr_t>((102 << 16) | 102), false, false, false);
        LECE_TRACE_EVENT("overlay", "test.hook", "ok", "hello \"world\"");

        shutdown();
        CHECK(!enabled(kChInput));

        std::ifstream ifs(tmp_path);
        CHECK(ifs.good());
        std::vector<std::string> lines;
        std::string ln;
        while (std::getline(ifs, ln)) {
            if (!ln.empty()) lines.push_back(ln);
        }
        fs::remove(tmp_path, ec);

        CHECK(lines.size() >= 6);
        CHECK(lines[0].find("\"type\":\"meta\"") != std::string::npos);

        uint64_t prev_qpc = 0;
        bool saw_sim = false, saw_present = false, saw_move = false, saw_down = false, saw_hook = false;
        for (size_t i = 1; i < lines.size(); ++i) {
            const auto pos = lines[i].find("\"qpc\":");
            CHECK(pos != std::string::npos);
            const uint64_t qpc = std::strtoull(lines[i].c_str() + pos + 6, nullptr, 10);
            CHECK(qpc >= prev_qpc);
            prev_qpc = qpc;
            if (lines[i].find("\"src\":\"sim\"") != std::string::npos) saw_sim = true;
            if (lines[i].find("\"src\":\"present\"") != std::string::npos) saw_present = true;
            if (lines[i].find("\"ev\":\"mouse_move\"") != std::string::npos) saw_move = true;
            if (lines[i].find("\"ev\":\"mouse_down\"") != std::string::npos) saw_down = true;
            if (lines[i].find("\"type\":\"hook\"") != std::string::npos &&
                lines[i].find("hello \\\"world\\\"") != std::string::npos) saw_hook = true;
        }
        CHECK(saw_sim && saw_present && saw_move && saw_down && saw_hook);
    }

    // 6. Input/password privacy: WM_CHAR and printable keystrokes must never be recorded,
    //    while non-sensitive hotkeys (F9, Insert, Escape) are preserved.
    {
        CHECK(!is_non_sensitive_key_vk('A'));
        CHECK(!is_non_sensitive_key_vk('Z'));
        CHECK(!is_non_sensitive_key_vk('0'));
        CHECK(!is_non_sensitive_key_vk('9'));
        CHECK(!is_non_sensitive_key_vk(0x20u)); // VK_SPACE
        CHECK(!is_non_sensitive_key_vk(0x08u)); // VK_BACK
        CHECK(!is_non_sensitive_key_vk(0x65u)); // VK_NUMPAD5
        CHECK(!is_non_sensitive_key_vk(0xBAu)); // VK_OEM_1
        CHECK(!is_non_sensitive_key_vk(0xE7u)); // VK_PACKET
        CHECK(is_non_sensitive_key_vk(0x78u));  // VK_F9
        CHECK(is_non_sensitive_key_vk(0x2Du));  // VK_INSERT
        CHECK(is_non_sensitive_key_vk(0x1Bu));  // VK_ESCAPE

        const fs::path priv_path = fs::temp_directory_path() / "lece_extreme_trace_privacy.ndjson";
        std::error_code ec;
        fs::remove(priv_path, ec);

        Config cfg{};
        cfg.mask = kChInput;
        cfg.out_path = priv_path.string();
        init_with_config(cfg);

        // Simulate typing a password: WM_KEYDOWN + WM_CHAR + WM_KEYUP for printable chars.
        constexpr uint32_t kWmKeyDown = 0x0100u;
        constexpr uint32_t kWmKeyUp   = 0x0101u;
        constexpr uint32_t kWmChar    = 0x0102u;
        for (char c : std::string("P@ssw0rd!")) {
            record_wndproc(kWmChar, static_cast<uintptr_t>(static_cast<unsigned char>(c)),
                           0, false, false, false);
        }
        for (uint32_t vk : {uint32_t{'P'}, uint32_t{'A'}, uint32_t{'5'}, 0x20u, 0x08u, 0x65u, 0xBAu}) {
            record_wndproc(kWmKeyDown, vk, static_cast<intptr_t>(0x001E0001), false, false, false);
            record_wndproc(kWmKeyUp, vk, static_cast<intptr_t>(0x001E0001), false, false, false);
        }
        // Emit non-sensitive hotkeys that should be recorded.
        record_wndproc(kWmKeyDown, 0x78u, static_cast<intptr_t>(0x00430001), false, false, false); // F9
        record_wndproc(kWmKeyDown, 0x1Bu, static_cast<intptr_t>(0x00010001), false, false, false); // Esc

        shutdown();

        std::ifstream ifs(priv_path);
        CHECK(ifs.good());
        std::string all((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        fs::remove(priv_path, ec);

        CHECK(all.find("\"ev\":\"char\"") == std::string::npos);
        CHECK(all.find("\"vk\":80,") == std::string::npos);  // 'P'
        CHECK(all.find("\"vk\":65,") == std::string::npos);  // 'A'
        CHECK(all.find("\"vk\":53,") == std::string::npos);  // '5'
        CHECK(all.find("\"vk\":32,") == std::string::npos);  // Space
        CHECK(all.find("\"vk\":8,") == std::string::npos);   // Backspace
        CHECK(all.find("\"vk\":101,") == std::string::npos); // Numpad5
        CHECK(all.find("\"vk\":186,") == std::string::npos); // OEM_1
        CHECK(all.find("\"vk\":120,") != std::string::npos); // F9
        CHECK(all.find("\"vk\":27,") != std::string::npos);  // Esc
    }

    // 7. ShadowPlay ring mode dump test + local chat confirmation queue.
    {
        const fs::path dump_path = fs::temp_directory_path() / "lece_extreme_trace_ring_dump.ndjson";
        std::error_code ec;
        fs::remove(dump_path, ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = dump_path.string();
        cfg.ring_sec = 60;
        cfg.dump_vk = kDefaultDumpVk;
        init_with_config(cfg);
        CHECK(dump_vk() == 0x78u); // VK_F9
        LECE_TRACE_EVENT("shadow", "ring.event", "ok", "buffered");
        request_dump();
        shutdown();

        std::string chat_msg;
        CHECK(has_pending_chat());
        CHECK(take_pending_chat(chat_msg));
        CHECK(chat_msg == "Trace dumped: lece_extreme_trace_ring_dump.ndjson (1 events)");
        CHECK(!has_pending_chat());
        CHECK(!take_pending_chat(chat_msg));

        std::ifstream ifs(dump_path);
        CHECK(ifs.good());
        std::string all((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        fs::remove(dump_path, ec);
        CHECK(all.find("\"mode\":\"ring\"") != std::string::npos);
        CHECK(all.find("\"id\":\"ring.event\"") != std::string::npos);
    }

    // 8. Fatal exception code filter & synchronous crash auto-dump (idempotent).
    {
        CHECK(!is_fatal_exception_code(0xE06D7363u)); // MSVC C++
        CHECK(!is_fatal_exception_code(0xE0434352u)); // CoreCLR
        CHECK(!is_fatal_exception_code(0xE0434F4Du)); // Legacy CLR
        CHECK(!is_fatal_exception_code(0x20474343u)); // MinGW GCC C++
        CHECK(!is_fatal_exception_code(0x406D1388u)); // SetThreadName
        CHECK(!is_fatal_exception_code(0x80000001u)); // GuardPage
        CHECK(!is_fatal_exception_code(0x80000003u)); // Breakpoint
        CHECK(!is_fatal_exception_code(0x80000004u)); // SingleStep
        CHECK(!is_fatal_exception_code(0x40010006u)); // DBG_PRINTEXCEPTION_C
        CHECK(!is_fatal_exception_code(0x4001000Au)); // DBG_PRINTEXCEPTION_WIDE_C
        CHECK(is_fatal_exception_code(0xC0000005u));  // ACCESS_VIOLATION
        CHECK(is_fatal_exception_code(0xC000001Du));  // ILLEGAL_INSTRUCTION
        CHECK(is_fatal_exception_code(0xC00000FDu));  // STACK_OVERFLOW

        const fs::path base_path = fs::temp_directory_path() / "lece_extreme_trace_crash_test.ndjson";
        const fs::path crash_path = base_path.string() + ".crash.ndjson";
        std::error_code ec;
        fs::remove(base_path, ec);
        fs::remove(crash_path, ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = base_path.string();
        cfg.ring_sec = 60;
        init_with_config(cfg);

        LECE_TRACE_EVENT("crash", "pre.crash", "ok", "ring_buffered");
        // Give the background writer a moment to drain into ram_ring.
        std::this_thread::sleep_for(std::chrono::milliseconds(15));
        LECE_TRACE_EVENT("crash", "mpsc.pending", "ok", "slot_buffered");

        emergency_dump_on_crash(0xC0000005u, static_cast<uintptr_t>(0x12345678ULL));
        // Second call must be a complete no-op (at most once per process).
        emergency_dump_on_crash(0xDEADBEEFu, static_cast<uintptr_t>(0xCAFEBABEULL));

        shutdown();

        std::ifstream ifs(crash_path);
        CHECK(ifs.good());
        std::string all((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        fs::remove(base_path, ec);
        fs::remove(crash_path, ec);

        CHECK(all.find("\"type\":\"meta\"") != std::string::npos);
        CHECK(all.find("\"id\":\"pre.crash\"") != std::string::npos);
        CHECK(all.find("\"id\":\"mpsc.pending\"") != std::string::npos);
        CHECK(all.find("{\"type\":\"crash\",\"code\":\"0xC0000005\",\"addr\":\"0x12345678\"}") !=
              std::string::npos);
        CHECK(all.find("0xDEADBEEF") == std::string::npos);
    }

    // 9. MPSC concurrent record_event() + record_sim_frame(): zero torn lines, accounting exact.
    {
        const fs::path mpsc_path = fs::temp_directory_path() / "lece_extreme_trace_mpsc.ndjson";
        std::error_code ec;
        fs::remove(mpsc_path, ec);

        Config cfg{};
        cfg.mask = kChHooks | kChFrame;
        cfg.out_path = mpsc_path.string();
        init_with_config(cfg);

        constexpr int kThreads = 4;
        constexpr int kPerThread = 500;
        std::vector<std::thread> workers;
        for (int t = 0; t < kThreads; ++t) {
            workers.emplace_back([t]() {
                char id_buf[32] = {};
                std::snprintf(id_buf, sizeof(id_buf), "worker_%d", t);
                for (int i = 0; i < kPerThread; ++i) {
                    char det_buf[48] = {};
                    std::snprintf(det_buf, sizeof(det_buf), "seq=%d_tid=%d", i, t);
                    record_event(kChHooks, "mpsc", id_buf, "ok", det_buf);
                }
            });
        }
        for (uint64_t f = 1; f <= 120; ++f) {
            record_sim_frame(f, 16.6);
        }
        for (auto& th : workers) th.join();

        shutdown();
        const uint64_t dropped = total_dropped();

        std::ifstream ifs(mpsc_path);
        CHECK(ifs.good());
        size_t hook_lines = 0;
        std::string ln;
        while (std::getline(ifs, ln)) {
            if (ln.empty()) continue;
            CHECK(ln.front() == '{' && ln.back() == '}');
            if (ln.find("\"type\":\"hook\"") != std::string::npos) {
                CHECK(ln.find("\"cat\":\"mpsc\"") != std::string::npos);
                CHECK(ln.find("\"result\":\"ok\"") != std::string::npos);
                ++hook_lines;
            }
        }
        fs::remove(mpsc_path, ec);
        CHECK(hook_lines + dropped == static_cast<size_t>(kThreads * kPerThread));
        CHECK(hook_lines > 0);
    }

    // 10. Non-finite dt_ms (NaN / +Inf / -Inf) must emit valid JSON (0.000).
    {
        const double bad_vals[] = {
            std::numeric_limits<double>::quiet_NaN(),
            std::numeric_limits<double>::infinity(),
            -std::numeric_limits<double>::infinity(),
        };
        for (double v : bad_vals) {
            TraceSlot s{};
            s.qpc = 2000;
            s.sim_frame = 1;
            s.kind = SlotKind::SimFrame;
            s.data.frame.dt_ms = v;
            const std::string line = format_slot_ndjson(s, 1000, 1000000);
            CHECK(line.find("\"dt_ms\":0.000") != std::string::npos);
            CHECK(line.find("nan") == std::string::npos);
            CHECK(line.find("NaN") == std::string::npos);
            CHECK(line.find("inf") == std::string::npos);
            CHECK(line.find("Inf") == std::string::npos);
        }
    }

    // 11. record_sim_frame() heartbeat throttling after a drop: must report delta once, not 60x.
    {
        const fs::path hb_path = fs::temp_directory_path() / "lece_extreme_trace_hb.ndjson";
        std::error_code ec;
        fs::remove(hb_path, ec);

        Config cfg{};
        cfg.mask = kChFrame | kChHooks;
        cfg.out_path = hb_path.string();
        init_with_config(cfg);

        // Burst >16384 events to force at least one drop in the MPSC ring.
        for (int i = 0; i < 200000 && total_dropped() == 0; ++i) {
            record_event(kChHooks, "flood", "drop", "ok", "x");
        }
        CHECK(total_dropped() > 0u);
        // Let writer drain burst before checking sim frame throttling.
        std::this_thread::sleep_for(std::chrono::milliseconds(30));

        // Emit frames 2..59 (none are heartbeat % 60 == 0 or frame 1, none are hitches).
        for (uint64_t f = 2; f <= 59; ++f) {
            record_sim_frame(f, 16.0);
        }
        shutdown();

        std::ifstream ifs(hb_path);
        CHECK(ifs.good());
        size_t sim_lines = 0;
        std::string ln;
        while (std::getline(ifs, ln)) {
            if (ln.find("\"src\":\"sim\"") != std::string::npos) {
                ++sim_lines;
            }
        }
        fs::remove(hb_path, ec);
        // At most 1 sim frame emitted for the drop delta (not 58).
        CHECK(sim_lines <= 1u);
    }

    // 12. Strict env parsing: malformed/out-of-range values keep defaults.
    {
        const Config bad = parse_env_config("all", "", "abc", "12xyz", "0x178", "/tmp");
        CHECK(bad.mask == kChAll);
        CHECK(bad.move_threshold_px == 8);
        CHECK(bad.ring_sec == 0u);
        CHECK(bad.dump_vk == kDefaultDumpVk);
        CHECK(bad.default_dir == "/tmp");

        const Config neg = parse_env_config("frame", "", "-5", "-1", "-1", "");
        CHECK(neg.move_threshold_px == 8);
        CHECK(neg.ring_sec == 0u);
        CHECK(neg.dump_vk == kDefaultDumpVk);

        const Config good = parse_env_config("input,hooks", "/tmp/a.ndjson", "16", "120", "0x79", "");
        CHECK(good.mask == (kChInput | kChHooks));
        CHECK(good.out_path == "/tmp/a.ndjson");
        CHECK(good.move_threshold_px == 16);
        CHECK(good.ring_sec == 120u);
        CHECK(good.dump_vk == 0x79u);

        const Config zero_vk = parse_env_config("all", "", "0", "0", "0", "", "64");
        CHECK(zero_vk.move_threshold_px == 0);
        CHECK(zero_vk.ring_sec == 0u);
        CHECK(zero_vk.dump_vk == 0u);
        CHECK(zero_vk.stream_max_bytes == 64ULL * 1024ULL * 1024ULL);

        // Leading-zero decimal VK must parse as decimal (no octal footgun), invalid max_mb keeps 256 MiB.
        const Config dec_vk = parse_env_config("all", "", "", "", "078", "", "0");
        CHECK(dec_vk.dump_vk == 78u);
        CHECK(dec_vk.stream_max_bytes == 256ULL * 1024ULL * 1024ULL);
    }

    // 13. Oversized crash_path (>511 chars) must be rejected without creating a truncated file.
    {
        fs::path test_root = fs::temp_directory_path() / "lece_trace_long_test";
#if defined(_WIN32)
        // Use extended-length \\?\ prefix + Win32 directory APIs so paths >MAX_PATH work reliably
        // on Windows/MinGW without hitting MAX_PATH or libstdc++ fs::remove_all \\?\ quirks.
        std::wstring root_w = fs::absolute(test_root).make_preferred().wstring();
        if (root_w.rfind(L"\\\\?\\", 0) != 0) {
            root_w = L"\\\\?\\" + root_w;
        }
        std::vector<std::wstring> created_dirs;
        struct ScopeCleanup {
            std::vector<std::wstring>* dirs;
            std::wstring maybe_file;
            std::wstring base_file;
            ~ScopeCleanup() {
                if (!maybe_file.empty()) {
                    DeleteFileW(maybe_file.c_str());
                }
                if (!base_file.empty()) {
                    DeleteFileW(base_file.c_str());
                }
                for (auto it = dirs->rbegin(); it != dirs->rend(); ++it) {
                    RemoveDirectoryW(it->c_str());
                }
            }
        } cleanup{&created_dirs, {}, {}};

        auto ensure_dir_w = [&](const std::wstring& dir_w) -> bool {
            if (CreateDirectoryW(dir_w.c_str(), nullptr)) {
                created_dirs.push_back(dir_w);
                return true;
            }
            if (GetLastError() == ERROR_ALREADY_EXISTS) {
                created_dirs.push_back(dir_w);
                return true;
            }
            return false;
        };

        // Build a real parent directory (~475-504 chars) so the 511-char truncated prefix lands on
        // a valid filename inside an existing directory (would open if the 511-byte guard were gone).
        CHECK(ensure_dir_w(root_w));
        std::wstring parent_w = root_w;
        while (parent_w.size() < 475u) {
            parent_w += L"\\lece_trace_dir_seg_0123456789";
            CHECK(ensure_dir_w(parent_w));
        }

        const fs::path long_base =
            fs::path(parent_w) / "trace_0123456789abcdef0123456789abcdef.ndjson";
        const std::string crash_target = long_base.string() + ".crash.ndjson";
        CHECK(crash_target.size() > 511u);
        const std::string truncated_prefix = crash_target.substr(0, 511);
        const std::wstring truncated_prefix_w = fs::path(truncated_prefix).wstring();
        cleanup.maybe_file = truncated_prefix_w;
        cleanup.base_file = long_base.wstring();
        DeleteFileW(truncated_prefix_w.c_str());
        DeleteFileW(cleanup.base_file.c_str());

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = long_base.string();
        cfg.ring_sec = 30;
        init_with_config(cfg);
        CHECK(enabled(kChHooks));
        // Overlong crash_path clears has_crash_path, so emergency_dump_on_crash returns early
        // before clearing g_trace_mask or opening the truncated path.
        emergency_dump_on_crash(0xC0000005u, static_cast<uintptr_t>(0x1000ULL));
        CHECK(enabled(kChHooks));
        shutdown();

        // ERROR_FILE_NOT_FOUND (not ERROR_PATH_NOT_FOUND) confirms parent_w exists and file does not.
        CHECK(GetFileAttributesW(truncated_prefix_w.c_str()) == INVALID_FILE_ATTRIBUTES);
        CHECK(GetLastError() == ERROR_FILE_NOT_FOUND);
#else
        struct ScopeCleanup {
            fs::path root;
            ~ScopeCleanup() {
                std::error_code cleanup_ec;
                fs::remove_all(root, cleanup_ec);
            }
        } cleanup{test_root};

        std::error_code ec;
        fs::remove_all(test_root, ec);
        ec.clear();

        // Build a real parent directory (~475-504 chars) so the 511-char truncated prefix lands on
        // a valid filename inside an existing directory (would open if the 511-byte guard were gone).
        fs::path parent_dir = test_root;
        while (parent_dir.string().size() < 475u) {
            parent_dir /= "lece_trace_dir_seg_0123456789";
        }
        fs::create_directories(parent_dir, ec);
        CHECK(!ec);

        const fs::path long_base = parent_dir / "trace_0123456789abcdef0123456789abcdef.ndjson";
        const std::string crash_target = long_base.string() + ".crash.ndjson";
        CHECK(crash_target.size() > 511u);
        const std::string truncated_prefix = crash_target.substr(0, 511);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = long_base.string();
        cfg.ring_sec = 30;
        init_with_config(cfg);
        CHECK(enabled(kChHooks));
        // Overlong crash_path clears has_crash_path, so emergency_dump_on_crash returns early
        // before clearing g_trace_mask or opening the truncated path.
        emergency_dump_on_crash(0xC0000005u, static_cast<uintptr_t>(0x1000ULL));
        CHECK(enabled(kChHooks));
        shutdown();

        std::error_code exists_ec;
        CHECK(!fs::exists(truncated_prefix, exists_ec) && !exists_ec);
        exists_ec.clear();
        CHECK(!fs::exists(crash_target, exists_ec) && !exists_ec);
#endif
    }

    // 14. Write-error detection: failing target must queue "Trace dump failed", not "Trace dumped".
    {
        Config cfg{};
        cfg.mask = kChHooks;
#if !defined(_WIN32)
        // /dev/full is a character device, rejected by open_file_no_follow (!S_ISREG).
        cfg.out_path = "/dev/full";
#else
        // Passing an existing directory path fails open_output_file.
        cfg.out_path = fs::temp_directory_path().string();
#endif
        cfg.ring_sec = 30;
        init_with_config(cfg);
        LECE_TRACE_EVENT("err", "write.fail", "ok", "payload");
        request_dump();
        shutdown();

        std::string chat_msg;
        CHECK(has_pending_chat());
        CHECK(take_pending_chat(chat_msg));
        CHECK(chat_msg.find("Trace dump failed") != std::string::npos);
    }

    // 15. EXCEPTION_STACK_OVERFLOW (0xC00000FD) uses minimal stack-safe crash record path.
    {
        const fs::path base_path = fs::temp_directory_path() / "lece_extreme_trace_so.ndjson";
        const fs::path crash_path = base_path.string() + ".crash.ndjson";
        std::error_code ec;
        fs::remove(base_path, ec);
        fs::remove(crash_path, ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = base_path.string();
        cfg.ring_sec = 30;
        init_with_config(cfg);
        emergency_dump_on_crash(0xC00000FDu, static_cast<uintptr_t>(0x1234ABCDULL));
        shutdown();

        std::ifstream ifs(crash_path);
        CHECK(ifs.good());
        std::string all((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        fs::remove(base_path, ec);
        fs::remove(crash_path, ec);
        CHECK(all.find("\"type\":\"meta\"") != std::string::npos);
        CHECK(all.find("{\"type\":\"crash\",\"code\":\"0xC00000FD\",\"addr\":\"0x1234ABCD\"}") !=
              std::string::npos);
    }

#if !defined(_WIN32)
    // 16. Symlink rejection on POSIX (O_NOFOLLOW): sentinel target must not be overwritten.
    {
        const fs::path sentinel = fs::temp_directory_path() / "lece_trace_sentinel.txt";
        const fs::path link_path = fs::temp_directory_path() / "lece_trace_symlink.ndjson";
        std::error_code ec;
        fs::remove(link_path, ec);
        fs::remove(sentinel, ec);
        {
            std::ofstream ofs(sentinel);
            ofs << "DO_NOT_OVERWRITE";
        }
        fs::create_symlink(sentinel, link_path, ec);
        CHECK(!ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = link_path.string();
        init_with_config(cfg);
        CHECK(!enabled(kChHooks));
        shutdown();

        std::ifstream ifs(sentinel);
        std::string content;
        std::getline(ifs, content);
        CHECK(content == "DO_NOT_OVERWRITE");
        fs::remove(link_path, ec);
        fs::remove(sentinel, ec);
    }
#else
    // 16. Win32 unhandled exception filter uninstall restores previous filter,
    // preserves chained third-party filters (and their chain back to prev),
    // and preserves explicit nullptr clears.
    {
        static bool s_sentinel_a_called = false;
        static LPTOP_LEVEL_EXCEPTION_FILTER s_b_prev = nullptr;
        s_sentinel_a_called = false;
        s_b_prev = nullptr;
        auto sentinel_a = +[](PEXCEPTION_POINTERS) -> LONG {
            s_sentinel_a_called = true;
            return EXCEPTION_CONTINUE_SEARCH;
        };
        auto sentinel_b = +[](PEXCEPTION_POINTERS ep) -> LONG {
            return s_b_prev ? s_b_prev(ep) : EXCEPTION_CONTINUE_SEARCH;
        };

        // Start from a clean uninstalled state and save the original process filter.
        nativemods::uninstall_unhandled_filter();
        const LPTOP_LEVEL_EXCEPTION_FILTER orig = SetUnhandledExceptionFilter(sentinel_a);

        // Case A: normal install + uninstall restores previous sentinel filter.
        nativemods::ensure_exception_wall_installed();
        nativemods::uninstall_unhandled_filter();
        CHECK(SetUnhandledExceptionFilter(nullptr) == sentinel_a);
        // Calling uninstall twice must be idempotent and leave nullptr intact.
        nativemods::uninstall_unhandled_filter();
        CHECK(SetUnhandledExceptionFilter(sentinel_a) == nullptr);

        // Case B: chained third-party filter installed after us is preserved on uninstall,
        // re-calling ensure_exception_wall_installed() does not re-install or cycle,
        // AND sentinel_b -> TraceUnhandledExceptionFilter -> sentinel_a chains cleanly.
        nativemods::ensure_exception_wall_installed();
        const LPTOP_LEVEL_EXCEPTION_FILTER b_prev = SetUnhandledExceptionFilter(sentinel_b);
        CHECK(b_prev != nullptr && b_prev != sentinel_a);
        s_b_prev = b_prev;
        nativemods::uninstall_unhandled_filter();
        nativemods::ensure_exception_wall_installed();
        CHECK(SetUnhandledExceptionFilter(sentinel_a) == sentinel_b);
        EXCEPTION_RECORD rec{};
        rec.ExceptionCode = 0x40010006u; // non-fatal DBG_PRINTEXCEPTION_C
        EXCEPTION_POINTERS ep{&rec, nullptr};
        s_sentinel_a_called = false;
        (void)sentinel_b(&ep);
        CHECK(s_sentinel_a_called);
        s_b_prev = nullptr;

        // Reset filter state so Case C is independent of Case B's chained-filter state.
        nativemods::uninstall_unhandled_filter(true);
        nativemods::reset_unhandled_filter_detach_for_tests();
        SetUnhandledExceptionFilter(sentinel_a);

        // Case C: explicit nullptr clear after us is preserved (must not resurrect sentinel_a).
        nativemods::ensure_exception_wall_installed();
        SetUnhandledExceptionFilter(nullptr);
        nativemods::uninstall_unhandled_filter();
        CHECK(SetUnhandledExceptionFilter(sentinel_a) == nullptr);

        // Case D: detach tombstone blocks late ensure_exception_wall_installed() calls.
        nativemods::uninstall_unhandled_filter(true);
        nativemods::ensure_exception_wall_installed();
        CHECK(SetUnhandledExceptionFilter(orig) == sentinel_a);
        nativemods::reset_unhandled_filter_detach_for_tests();
    }
#endif

    struct TraceTestCleanup {
        std::vector<fs::path> files;
        ~TraceTestCleanup() {
            shutdown();
            std::error_code ec;
            for (const auto& p : files) {
                fs::remove(p, ec);
            }
        }
    };

    // 17. Hard-link rejection: target with nlink > 1 must not be truncated or overwritten.
    {
        const fs::path sentinel = fs::temp_directory_path() / "lece_trace_hardlink_sentinel.txt";
        const fs::path link_path = fs::temp_directory_path() / "lece_trace_hardlink.ndjson";
        TraceTestCleanup cleanup{{link_path, sentinel}};
        std::error_code ec;
        fs::remove(link_path, ec);
        fs::remove(sentinel, ec);
        {
            std::ofstream ofs(sentinel);
            ofs << "HARDLINK_DO_NOT_TRUNCATE";
        }
        fs::create_hard_link(sentinel, link_path, ec);
        CHECK(!ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = link_path.string();
        init_with_config(cfg);
        CHECK(!enabled(kChHooks));
        shutdown();

        std::ifstream ifs(sentinel);
        std::string content;
        std::getline(ifs, content);
        CHECK(content == "HARDLINK_DO_NOT_TRUNCATE");
    }

    // 18. Streaming max-size cap: file mode stops cleanly at stream_max_bytes and clears mask.
    {
        const fs::path cap_path = fs::temp_directory_path() / "lece_trace_stream_cap.ndjson";
        TraceTestCleanup cleanup{{cap_path}};
        std::error_code ec;
        fs::remove(cap_path, ec);

        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = cap_path.string();
        cfg.stream_max_bytes = 512ULL;
        init_with_config(cfg);
        for (int i = 0; i < 64; ++i) {
            LECE_TRACE_EVENT("cap", "stream.limit", "ok", "0123456789abcdef0123456789abcdef");
        }
        for (int i = 0; i < 100 && enabled(kChHooks); ++i) {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
        }
        CHECK(!enabled(kChHooks));
        shutdown();

        const auto sz = fs::file_size(cap_path, ec);
        CHECK(!ec);
        CHECK(sz > 0u && sz <= 512u);
    }

    // 19. UTF-8 boundary-safe truncation and invalid-byte \ufffd escaping.
    {
        // Valid multi-byte UTF-8 preserved; invalid sequences replaced with \ufffd.
        CHECK(json_escape("caf\xC3\xA9 \xE2\x9C\x93 \xF0\x9F\x98\x80") ==
              "caf\xC3\xA9 \xE2\x9C\x93 \xF0\x9F\x98\x80");
        CHECK(json_escape("\x80") == "\\ufffd");
        CHECK(json_escape("\xC3") == "\\ufffd");
        CHECK(json_escape("\xE2\x9C") == "\\ufffd\\ufffd");
        CHECK(json_escape("\xF0\x9F\x98") == "\\ufffd\\ufffd\\ufffd");
        CHECK(json_escape("\xC0\xAF") == "\\ufffd\\ufffd");
        CHECK(json_escape("\xED\xA0\x80") == "\\ufffd\\ufffd\\ufffd");

        // Truncating a valid 98-byte UTF-8 detail string (94 ASCII + 4-byte emoji) at detail[95]
        // must drop the incomplete trailing emoji instead of emitting split bytes or \ufffd.
        const fs::path utf8_path = fs::temp_directory_path() / "lece_trace_utf8.ndjson";
        TraceTestCleanup cleanup{{utf8_path}};
        std::error_code ec;
        fs::remove(utf8_path, ec);
        Config cfg{};
        cfg.mask = kChHooks;
        cfg.out_path = utf8_path.string();
        init_with_config(cfg);
        const std::string detail_split = std::string(94, 'a') + "\xF0\x9F\x98\x80";
        record_event(kChHooks, "utf8", "trunc", "ok", detail_split.c_str());
        shutdown();

        std::ifstream ifs(utf8_path);
        CHECK(ifs.good());
        std::string all((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        CHECK(all.find("\\ufffd") == std::string::npos);
        CHECK(all.find("\"detail\":\"" + std::string(94, 'a') + "\"") != std::string::npos);
    }

    // 20. Calling init_with_config() with mask == 0 while active stops writer cleanly.
    {
        const fs::path p1 = fs::temp_directory_path() / "lece_trace_reinit_1.ndjson";
        const fs::path p2 = fs::temp_directory_path() / "lece_trace_reinit_2.ndjson";
        TraceTestCleanup cleanup{{p1, p2}};
        std::error_code ec;
        fs::remove(p1, ec);
        fs::remove(p2, ec);

        Config cfg1{};
        cfg1.mask = kChHooks;
        cfg1.out_path = p1.string();
        init_with_config(cfg1);
        CHECK(enabled(kChHooks));
        LECE_TRACE_EVENT("reinit", "first", "ok", "one");

        Config off{};
        off.mask = 0;
        init_with_config(off);
        CHECK(!enabled(kChHooks));

        // Re-enabling after mask == 0 must succeed (proving writer was stopped and initialized cleared).
        Config cfg2{};
        cfg2.mask = kChHooks;
        cfg2.out_path = p2.string();
        init_with_config(cfg2);
        CHECK(enabled(kChHooks));
        LECE_TRACE_EVENT("reinit", "second", "ok", "two");
        shutdown();

        std::ifstream ifs1(p1);
        std::string s1((std::istreambuf_iterator<char>(ifs1)), std::istreambuf_iterator<char>());
        std::ifstream ifs2(p2);
        std::string s2((std::istreambuf_iterator<char>(ifs2)), std::istreambuf_iterator<char>());
        CHECK(s1.find("\"id\":\"first\"") != std::string::npos);
        CHECK(s2.find("\"id\":\"second\"") != std::string::npos);
    }

    ++g_tests_passed;
    return 0;
}

#if defined(_WIN32)
namespace {
struct RepeatedOverflowRun {
    nm_status_t         st1 = NM_OK;
    nm_status_t         st2 = NM_OK;
    nm_exception_info_t ex1{};
    nm_exception_info_t ex2{};
};

static int64_t burn_stack_for_pr_a2(int depth) {
    volatile uint8_t pad[4096];
    pad[0] = static_cast<uint8_t>(depth);
    if (depth < 0) return pad[0];
    return burn_stack_for_pr_a2(depth + 1) + pad[0];
}

static DWORD WINAPI wait_event_thread_for_pr_a2(void* param) {
    HANDLE ev = static_cast<HANDLE>(param);
    (void)WaitForSingleObject(ev, INFINITE);
    return 0;
}

static DWORD WINAPI repeated_overflow_thread(void* param) {
    std::unique_ptr<std::shared_ptr<RepeatedOverflowRun>> holder(
        static_cast<std::shared_ptr<RepeatedOverflowRun>*>(param));
    auto& run = **holder;
    auto fn = [](void*) -> int64_t { return burn_stack_for_pr_a2(1); };
    run.st1 = nativemods::invoke_guarded(fn, nullptr, nullptr, &run.ex1);
    run.st2 = nativemods::invoke_guarded(fn, nullptr, nullptr, &run.ex2);
    return 0;
}
}  // namespace
#endif

int test_pr_a2_native_hardening() {
    namespace fs = std::filesystem;
    using nativemods::HookEngine;

    const auto unique_suffix = []() -> std::string {
        const auto tick = static_cast<unsigned long long>(
            std::chrono::steady_clock::now().time_since_epoch().count());
#if defined(_WIN32)
        const auto pid = static_cast<unsigned long long>(GetCurrentProcessId());
#else
        const auto pid = static_cast<unsigned long long>(::getpid());
#endif
        return std::to_string(pid) + "_" + std::to_string(tick);
    };

    // 1. AUD-N005: HookEngine retains retired raw detour continuation stubs until ~HookEngine().
    {
        struct ExecPageGuard {
            void*  page = nullptr;
            size_t size = 0;
            ~ExecPageGuard() {
                if (page != nullptr) {
                    HookEngine::free_exec_page(page, size);
                }
            }
        } exec_guard{HookEngine::alloc_exec_page(4096), 4096};
        CHECK(exec_guard.page != nullptr);

        HookEngine engine;
        void* code_page = exec_guard.page;
        auto* code = static_cast<uint8_t*>(code_page);
        std::memset(code, 0x90, 16);
#if defined(_WIN32)
        // lea eax, [rcx + 7] ; ret
        code[16] = 0x8D; code[17] = 0x41; code[18] = 0x07; code[19] = 0xC3;
        FlushInstructionCache(GetCurrentProcess(), code_page, 4096);
#else
        // lea eax, [rdi + 7] ; ret
        code[16] = 0x8D; code[17] = 0x47; code[18] = 0x07; code[19] = 0xC3;
        __builtin___clear_cache(static_cast<char*>(code_page), static_cast<char*>(code_page) + 4096);
#endif
        using AddFn = int(*)(int);
        auto raw_detour = [](int x) -> int { return x + 100; };
        void* cont = nullptr;
        nm_hook_handle_t h = NM_HOOK_INVALID;
        CHECK(engine.install_inline(
                  reinterpret_cast<uint64_t>(code_page),
                  "9090909090909090",
                  reinterpret_cast<void*>(static_cast<AddFn>(raw_detour)),
                  &cont,
                  &h) == NM_OK);
        CHECK(cont != nullptr && h != NM_HOOK_INVALID);
        CHECK(engine.retired_stub_count() == 0);
        CHECK(engine.remove(h) == NM_OK);
        // Raw detour continuation stub must be retained until ~HookEngine(), never VirtualFree'd on a 50ms timer.
        CHECK(engine.retired_stub_count() >= 1);
        // Invoking a non-forced sweep after >60ms must still retain raw detour continuation stubs.
        std::this_thread::sleep_for(std::chrono::milliseconds(65));
        engine.sweep_retired_now(false);
        CHECK(engine.retired_stub_count() >= 1);
        CHECK(reinterpret_cast<AddFn>(cont)(5) == 12);
    }

    // 2. AUD-N013: open_indexed_file rejects intermediate-directory symlinks/junctions swapped in after scan.
    {
        std::error_code ec;
        const fs::path root = fs::temp_directory_path() / ("lece_pr_a2_symlink_" + unique_suffix());
        const fs::path overlay_root = root / "overlay";
        const fs::path sub_dir = overlay_root / "Art" / "Sub";
        const fs::path outside_dir = root / "outside";
        nativemods::OverlayAndChannels ov;

        struct SymlinkTestCleanup {
            nativemods::OverlayAndChannels& ov;
            fs::path sub_dir;
            fs::path root;
            ~SymlinkTestCleanup() {
                ov.clear();
#if defined(_WIN32)
                RemoveDirectoryW(sub_dir.c_str());
#endif
                std::error_code rm_ec;
                fs::remove_all(root, rm_ec);
            }
        } cleanup{ov, sub_dir, root};

        fs::create_directories(sub_dir, ec);
        fs::create_directories(outside_dir, ec);
        CHECK(!ec);

        // Use three separate entries so each post-swap API path exercises open_indexed_file_* directly
        // rather than hitting a cached kServedSizeUnavailable from a prior call.
        {
            std::ofstream f(sub_dir / "hero.dds", std::ios::binary);
            f << "SAFE_DATA";
        }
        {
            std::ofstream f(sub_dir / "range.dds", std::ios::binary);
            f << "SAFE_RANGE";
        }
        {
            std::ofstream f(sub_dir / "notes.ot", std::ios::binary);
            f << "SAFE_TEXT";
        }
        {
            std::ofstream f(outside_dir / "hero.dds", std::ios::binary);
            f << "ESCAPED_SECRET";
        }
        {
            std::ofstream f(outside_dir / "range.dds", std::ios::binary);
            f << "ESCAPED_RANGE";
        }
        {
            std::ofstream f(outside_dir / "notes.ot", std::ios::binary);
            f << "ESCAPED_TEXT";
        }

        uint64_t dh = 0;
        CHECK(ov.register_file_overlay_dir(overlay_root.string().c_str(), &dh) == NM_OK);

        std::vector<uint8_t> out;
        CHECK(ov.resolve_file_overlay_owned("Art/Sub/hero.dds", out));
        CHECK(std::string(out.begin(), out.end()) == "SAFE_DATA");

        // Swap the intermediate directory "Art/Sub" with a symlink/junction pointing outside the overlay root.
        fs::remove_all(sub_dir, ec);
        bool swapped = false;
#if defined(_WIN32)
        const std::string cmd = "cmd /c mklink /J \"" + sub_dir.string() + "\" \"" + outside_dir.string() + "\" >nul 2>&1";
        swapped = (std::system(cmd.c_str()) == 0);
#else
        fs::create_directory_symlink(outside_dir, sub_dir, ec);
        swapped = !ec;
#endif
        if (swapped) {
            out.clear();
            uint8_t buf[32]{};
            uint64_t copied = 0;
            size_t queried_size = 999;
            CHECK(!ov.resolve_file_overlay_owned("Art/Sub/hero.dds", out));
            CHECK(!ov.read_disk_overlay_range("Art/Sub/range.dds", 0, sizeof(buf), buf, &copied));
            CHECK(copied == 0);
            // Non-null out_size on an uncached PoE text file (.ot) forces served_size_of() -> open_indexed_file_*.
            CHECK(ov.has_file_overlay("Art/Sub/notes.ot", &queried_size) == NM_ERR_SYMBOL_NOT_FOUND);
            CHECK(queried_size == 0);
        } else {
            std::printf("  [SKIP] intermediate symlink/junction test (no privilege)\n");
        }
    }

    // 3. AUD-N002 + AUD-N003 + AUD-N004: VEH uninstall/reinstall, lock-free raw log, and _resetstkoflw() recovery.
    {
        std::error_code ec;
        const fs::path log_dir = fs::temp_directory_path() / ("lece_pr_a2_log_" + unique_suffix());
        fs::create_directories(log_dir, ec);
        CHECK(!ec);

        struct LogCleanup {
            fs::path dir;
            ~LogCleanup() {
                nativemods::logger_close();
                std::error_code rm_ec;
                fs::remove_all(dir, rm_ec);
            }
        } log_cleanup{log_dir};

        fs::path log_file = log_dir / "nativemods-shim.log";
#if defined(_WIN32)
        // Same lookup as logger_init: a value that does not fit the buffer counts as unset.
        wchar_t env_path[1024] = {};
        DWORD env_len = GetEnvironmentVariableW(L"LECE_LOG_PATH", env_path, 1024);
        if (env_len == 0 || env_len >= 1024) {
            env_len = GetEnvironmentVariableW(L"NATIVEMODS_LOG_PATH", env_path, 1024);
        }
        if (env_len > 0 && env_len < 1024) log_file = env_path;
#else
        const char* env_path = std::getenv("LECE_LOG_PATH");
        if (!env_path || env_path[0] == '\0') env_path = std::getenv("NATIVEMODS_LOG_PATH");
        if (env_path && env_path[0] != '\0') log_file = env_path;
#endif

        nativemods::logger_init(log_dir.string(), true);
        const std::string marker = "[TEST] pr_a2 raw noalloc log check " + unique_suffix() + "\n";
        nativemods::logger_try_write_raw_noalloc(marker.data(), marker.size());
        nativemods::logger_close();

        std::ifstream ifs(log_file, std::ios::binary);
        CHECK(ifs.good());
        const std::string logged((std::istreambuf_iterator<char>(ifs)), std::istreambuf_iterator<char>());
        CHECK(logged.find(marker) != std::string::npos);

        // Post-close raw write must be a safe no-op.
        const char post_close[] = "[TEST] post-close ignored\n";
        nativemods::logger_try_write_raw_noalloc(post_close, sizeof(post_close) - 1);
    }
#if defined(_WIN32)
    {
        // Two consecutive stack overflows on the same thread must both be caught cleanly because
        // _resetstkoflw() restores the stack guard page after the first overflow.
        auto run = std::make_shared<RepeatedOverflowRun>();
        auto* thread_arg = new std::shared_ptr<RepeatedOverflowRun>(run);
        struct HandleGuard {
            HANDLE h = nullptr;
            ~HandleGuard() {
                if (h != nullptr) CloseHandle(h);
            }
        } th_guard{CreateThread(nullptr, 256 * 1024, &repeated_overflow_thread, thread_arg,
                                STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr)};
        if (th_guard.h == nullptr) {
            delete thread_arg;
        }
        CHECK(th_guard.h != nullptr);
        CHECK(WaitForSingleObject(th_guard.h, 30000) == WAIT_OBJECT_0);
        CHECK(run->st1 == NM_ERR_GAME_EXCEPTION);
        CHECK(run->ex1.exception_code == EXCEPTION_STACK_OVERFLOW);
        CHECK(run->st2 == NM_ERR_GAME_EXCEPTION);
        CHECK(run->ex2.exception_code == EXCEPTION_STACK_OVERFLOW);

#if !defined(_MSC_VER) && defined(__x86_64__)
        // Explicit shutdown removes the VEH handler cleanly when no guarded frames are active,
        // and subsequent guarded calls re-install it automatically.
        CHECK(nativemods::uninstall_veh_if_safe(false));
        CHECK(!nativemods::is_veh_installed_for_tests());

        nm_exception_info_t ex{};
        auto read_null = [](void*) -> int64_t {
            return *static_cast<const volatile int*>(nullptr);
        };
        CHECK(nativemods::invoke_guarded(read_null, nullptr, nullptr, &ex) == NM_ERR_GAME_EXCEPTION);
        CHECK(ex.exception_code == EXCEPTION_ACCESS_VIOLATION);
        CHECK(nativemods::is_veh_installed_for_tests());
#endif
    }
#endif

    // 4. OverlayRuntime::shutdown() returns false on loader-lock / discovery-thread timeout,
    //    preventing teardown_locked() from racing s.hooks.remove_all() or wedging start_live_hooks().
    {
        auto& rt = nativemods::overlay::OverlayRuntime::instance();
        CHECK(!rt.shutdown(true));
        CHECK(rt.shutdown(false));
        CHECK(rt.is_enabled());
#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x100000u, nullptr) == NM_OK);
        HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        CHECK(ev != nullptr);
        HANDLE th = CreateThread(nullptr, 0, &wait_event_thread_for_pr_a2, ev, 0, nullptr);
        CHECK(th != nullptr);
        HANDLE dup = nullptr;
        CHECK(DuplicateHandle(GetCurrentProcess(), th, GetCurrentProcess(), &dup, 0, FALSE, DUPLICATE_SAME_ACCESS));

        struct OverlayShutdownGuard {
            nativemods::overlay::OverlayRuntime& rt;
            HANDLE ev;
            HANDLE dup;
            ~OverlayShutdownGuard() {
                if (ev != nullptr) {
                    SetEvent(ev);
                }
                if (dup != nullptr) {
                    (void)WaitForSingleObject(dup, 5000);
                    CloseHandle(dup);
                }
                (void)rt.shutdown(false);
                rt.set_hook_thread_for_tests(nullptr, 5000);
                if (ev != nullptr) CloseHandle(ev);
            }
        } guard{rt, ev, dup};

        rt.set_hook_thread_for_tests(th, 25);
        // Discovery thread is still blocked -> nm_shutdown() must fail cleanly without racing hooks.
        CHECK(nm_shutdown() == NM_ERR_ALLOC_FAILED);
        CHECK(rt.has_hook_thread_for_tests());
        CHECK(!rt.is_enabled());
        // Live thread is still running -> start_live_hooks() must not reap or spawn a duplicate.
        rt.start_live_hooks(nullptr);
        CHECK(rt.has_hook_thread_for_tests());

        // Let the thread exit and verify retry of nm_shutdown() reaps it and completes cleanly.
        SetEvent(ev);
        CHECK(WaitForSingleObject(dup, 5000) == WAIT_OBJECT_0);
        CHECK(nm_shutdown() == NM_OK);
        CHECK(!rt.has_hook_thread_for_tests());
        CHECK(rt.is_enabled());

        // Verify start_live_hooks() reaps a previously signaled handle instead of staying wedged.
        HANDLE th2 = CreateThread(nullptr, 0, &wait_event_thread_for_pr_a2, ev, 0, nullptr);
        CHECK(th2 != nullptr);
        HANDLE dup2 = nullptr;
        CHECK(DuplicateHandle(GetCurrentProcess(), th2, GetCurrentProcess(), &dup2, 0, FALSE, DUPLICATE_SAME_ACCESS));
        CHECK(WaitForSingleObject(dup2, 5000) == WAIT_OBJECT_0);
        CloseHandle(dup2);

        wchar_t prev_env[32] = {};
        const DWORD prev_len = GetEnvironmentVariableW(L"LECE_DISABLE_OVERLAY", prev_env, 32);
        SetEnvironmentVariableW(L"LECE_DISABLE_OVERLAY", L"1");
        rt.set_hook_thread_for_tests(th2, 25);
        rt.start_live_hooks(nullptr);
        SetEnvironmentVariableW(L"LECE_DISABLE_OVERLAY", prev_len > 0 ? prev_env : nullptr);
        CHECK(!rt.has_hook_thread_for_tests());
        CHECK(rt.shutdown(false));
        CHECK(rt.is_enabled());
#endif
    }

    ++g_tests_passed;
    return 0;
}

static int test_abi_0120_files_hot_reload_all() {
    nm_shutdown();

    // 1. ABI 0.12.0 layout & slot 240 parity
    CHECK(NM_ABI_VERSION == 0x00000C00u);
    CHECK(sizeof(nm_abi_table_t) == 1936u);
    CHECK(offsetof(nm_abi_table_t, files_hot_reload_all) == 8u + 240u * 8u);

    const nm_abi_table_t* table = nullptr;
    CHECK(nm_get_abi_table(&table) == NM_OK && table != nullptr);
    CHECK(table->abi_version == 0x00000C00u);
    CHECK(table->struct_size == sizeof(nm_abi_table_t));
    CHECK(table->files_hot_reload_all == &nm_files_hot_reload_all);

    // 2. Uninitialized gate
    CHECK(nm_files_hot_reload_all() == NM_ERR_NOT_INITIALIZED);

    // 3. Synthetic build gate returns NM_ERR_NOT_SUPPORTED_ON_PLATFORM
    CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x140000000ull, 0x100000u, nullptr) == NM_OK);
    CHECK(nm_files_hot_reload_all() == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);

    // 4. Symbol table has files.hot_reload_all (0x1011270) and files.hot_reload_singleton (0x10062A0) on 3.29.3d
    nm_shutdown();
    CHECK(nm_initialize_for_build(NM_BUILD_3_29_3D_328228, 0x140000000ull, 0x10000u, nullptr) == NM_OK);
    nm_symbol_info_t sym_all{};
    CHECK(nm_lookup_symbol("files.hot_reload_all", &sym_all) == NM_OK);
    CHECK(sym_all.rva == 0x1011270ull);
    nm_symbol_info_t sym_mgr{};
    CHECK(nm_lookup_symbol("files.hot_reload_singleton", &sym_mgr) == NM_OK);
    CHECK(sym_mgr.rva == 0x10062A0ull);
    // Unmapped synthetic image_base on real build is rejected cleanly via SEH / platform guard
    const nm_status_t hr_st = nm_files_hot_reload_all();
#if defined(_WIN32)
    CHECK(hr_st == NM_ERR_GAME_EXCEPTION || hr_st == NM_ERR_BYTE_MISMATCH || hr_st == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
#else
    CHECK(hr_st == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
#endif

    // 5. Re-entrant pass_a frame-job guard prevents JobSystem self-deadlock on 0x1011270 and .ffx/.inc/Shaders/Include/*.hlsl
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/foo.ffx"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/common.inc"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/include/lighting.hlsl"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders//include/lighting.hlsl"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("./shaders/./include//sub/lighting.hlsl "));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/foo.ffx "));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("Shaders\\Common.INC\t\r\n"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/other/../include/lighting.hlsl"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/include/../custom.hlsl"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("Shaders\\Include\\\\..\\custom.hlsl "));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/include/sub/../../custom.hlsl"));
    CHECK(nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/other/../include/sub/../lighting.hlsl"));
    CHECK(!nativemods::LiveEngineHooks::path_triggers_hot_reload_all("shaders/custom.hlsl"));
    CHECK(!nativemods::LiveEngineHooks::path_triggers_hot_reload_all("art/materials/a.mat"));
    CHECK(!nativemods::LiveEngineHooks::in_pass_a_frame_tick());
    nativemods::LiveEngineHooks::set_in_pass_a_frame_tick(true);
    CHECK(nativemods::LiveEngineHooks::in_pass_a_frame_tick());
    CHECK(nm_files_hot_reload_all() == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("Shaders/Foo.ffx") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("Shaders/Foo.ffx ") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("Shaders/Common.inc\t") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("Shaders/Include/Lighting.hlsl") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("shaders//include/lighting.hlsl") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("shaders/./include/lighting.hlsl ") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("shaders/include/../custom.hlsl") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    CHECK(nm_files_invalidate("shaders/other/../include/lighting.hlsl") == NM_ERR_NOT_SUPPORTED_ON_PLATFORM);
    nativemods::LiveEngineHooks::set_in_pass_a_frame_tick(false);
    CHECK(!nativemods::LiveEngineHooks::in_pass_a_frame_tick());

    nm_shutdown();
    return 0;
}

static int test_fast_label_layout() {
    using nativemods::FastLabelEntry;
    using nativemods::FastLabelLayoutRegistry;
    using nativemods::FastLabelLayoutSolver;
    using nativemods::HookEngine;

    // 1. Address table & HookEngine prologue relocation safety for all 4 LabelLayoutManager hooks.
    constexpr uint64_t kRebased = 0x7ff650000000ull;
    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3D_328228,
              kRebased,
              0x4d9a000u,
              "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d") == NM_OK);

    auto hex_to_bytes = [](const char* hex) -> std::vector<uint8_t> {
        std::vector<uint8_t> out;
        const size_t n = std::strlen(hex) / 2u;
        out.reserve(n);
        for (size_t i = 0; i < n; ++i) {
            auto nib = [](char c) -> uint8_t {
                if (c >= '0' && c <= '9') return static_cast<uint8_t>(c - '0');
                if (c >= 'a' && c <= 'f') return static_cast<uint8_t>(c - 'a' + 10);
                if (c >= 'A' && c <= 'F') return static_cast<uint8_t>(c - 'A' + 10);
                return 0u; // wildcard '?' -> 0x00 for synthetic decode/relocation test
            };
            out.push_back(static_cast<uint8_t>((nib(hex[i * 2]) << 4) | nib(hex[i * 2 + 1])));
        }
        return out;
    };

    struct HookSpec {
        const char*               name;
        uint64_t                  rva;
        size_t                    expected_stolen;
        HookEngine::PrologueCalls expected_calls;
    };
    const HookSpec specs[] = {
        {"ui.label_layout_add_or_update", 0xc56cf0ull, 14u, HookEngine::PrologueCalls::None},
        {"ui.label_layout_update",        0xc57560ull, 14u, HookEngine::PrologueCalls::None},
        {"ui.label_layout_remove",        0xc578d0ull, 15u, HookEngine::PrologueCalls::None},
        {"ui.label_layout_dtor",          0xca11f0ull, 18u, HookEngine::PrologueCalls::FinalRelCall},
    };
    for (const HookSpec& sp : specs) {
        nm_symbol_info_t s{};
        CHECK(nm_lookup_symbol(sp.name, &s) == NM_OK);
        CHECK(s.rva == sp.rva);
        CHECK(s.kind == NM_SYM_CODE);
        CHECK(s.status == NM_SYM_STATUS_STATIC_VERIFIED);
        CHECK(s.expected_bytes_hex != nullptr);

        std::vector<uint8_t> code = hex_to_bytes(s.expected_bytes_hex);
        code.resize(32u, 0x90u);
        if (std::strcmp(sp.name, "ui.label_layout_dtor") == 0) {
            // Complete the 4-byte rel32 operand of the final E8 call at +13 (bytes 14..17).
            code[16] = 0x00u;
            code[17] = 0x00u;
        }
        const size_t stolen = HookEngine::compute_stolen_length(code.data(), HookEngine::kAbsJumpSize);
        CHECK(stolen == sp.expected_stolen);
        CHECK(HookEngine::classify_prologue_calls(code.data(), stolen) == sp.expected_calls);

        std::vector<uint8_t> tramp;
        const bool final_ret = (sp.expected_calls == HookEngine::PrologueCalls::FinalRelCall);
        CHECK(HookEngine::relocate_instructions(
            kRebased + sp.rva,
            code.data(),
            stolen,
            kRebased + sp.rva + 0x20000ull,
            tramp,
            nullptr,
            final_ret));
        CHECK(!tramp.empty());
    }
    CHECK(nm_shutdown() == NM_OK);

    // Helper: count pairwise overlaps among positive-area labels.
    auto count_overlaps = [](const std::vector<FastLabelEntry>& labels) -> size_t {
        size_t overlaps = 0;
        const size_t n = labels.size();
        for (size_t i = 0; i < n; ++i) {
            if (labels[i].width <= 0.0f || labels[i].height <= 0.0f) continue;
            for (size_t j = i + 1; j < n; ++j) {
                if (labels[j].width <= 0.0f || labels[j].height <= 0.0f) continue;
                if (FastLabelLayoutSolver::aabb_overlaps(
                        labels[i].placed_x, labels[i].placed_y, labels[i].width, labels[i].height,
                        labels[j].placed_x, labels[j].placed_y, labels[j].width, labels[j].height)) {
                    ++overlaps;
                }
            }
        }
        return overlaps;
    };

    // 2. Single label stays exactly at its anchor.
    {
        FastLabelLayoutSolver solver;
        solver.add_or_update(1u, reinterpret_cast<void*>(0x1001), 400.0f, 300.0f, 180.0f, 24.0f);
        solver.solve();
        CHECK(solver.count() == 1u);
        CHECK(solver.labels()[0].placed_x == 400.0f);
        CHECK(solver.labels()[0].placed_y == 300.0f);
        CHECK(solver.labels()[0].placed);
    }

    // 3. Random + mixed-size multi-label non-overlap invariant (200 labels).
    {
        FastLabelLayoutSolver solver;
        uint32_t rng = 0x12345678u;
        auto next_u32 = [&rng]() -> uint32_t {
            rng = rng * 1664525u + 1013904223u;
            return rng;
        };
        for (uint32_t i = 1u; i <= 200u; ++i) {
            const float ax = 200.0f + static_cast<float>(next_u32() % 600u);
            const float ay = 200.0f + static_cast<float>(next_u32() % 300u);
            const float w = 80.0f + static_cast<float>(next_u32() % 260u);
            const float h = 20.0f + static_cast<float>(next_u32() % 16u);
            solver.add_or_update(i, reinterpret_cast<void*>(static_cast<uintptr_t>(0x2000u + i)), ax, ay, w, h);
        }
        solver.solve();
        CHECK(solver.count() == 200u);
        CHECK(count_overlaps(solver.labels()) == 0u);
    }

    // 4. Camera-pan stability: shifting all anchors by (dx, dy) shifts placed labels by (dx, dy) with 0 jitter.
    {
        FastLabelLayoutSolver solver;
        constexpr uint32_t kN = 50u;
        for (uint32_t i = 1u; i <= kN; ++i) {
            solver.add_or_update(i, reinterpret_cast<void*>(static_cast<uintptr_t>(0x3000u + i)),
                                 960.0f, 540.0f, 160.0f, 24.0f);
        }
        solver.solve();
        CHECK(count_overlaps(solver.labels()) == 0u);

        std::unordered_map<uint32_t, std::pair<float, float>> before;
        for (const FastLabelEntry& e : solver.labels()) {
            before.emplace(e.entity_id, std::make_pair(e.placed_x, e.placed_y));
        }

        constexpr float kDx = 37.5f;
        constexpr float kDy = -22.25f;
        for (uint32_t i = 1u; i <= kN; ++i) {
            solver.add_or_update(i, reinterpret_cast<void*>(static_cast<uintptr_t>(0x3000u + i)),
                                 960.0f + kDx, 540.0f + kDy, 160.0f, 24.0f);
        }
        solver.solve();
        CHECK(solver.count() == kN);
        CHECK(count_overlaps(solver.labels()) == 0u);
        for (const FastLabelEntry& e : solver.labels()) {
            const auto [bx, by] = before.at(e.entity_id);
            CHECK(std::fabs(e.placed_x - (bx + kDx)) < 1.0e-3f);
            CHECK(std::fabs(e.placed_y - (by + kDy)) < 1.0e-3f);
        }
    }

    // 5. Update, remove, stale pruning, dtor lifecycle, and multi-manager isolation (+0x3e8 vs +0x438).
    {
        FastLabelLayoutRegistry reg;
        void* mgr_a = reinterpret_cast<void*>(0x100003e8u);
        void* mgr_b = reinterpret_cast<void*>(0x10000438u);

        auto& sa = reg.get_or_create(mgr_a);
        auto& sb = reg.get_or_create(mgr_b);
        CHECK(reg.manager_count() == 2u);
        CHECK(reg.has_seen(mgr_a) && reg.has_seen(mgr_b));

        sa.add_or_update(10u, reinterpret_cast<void*>(0x4001), 100.0f, 100.0f, 120.0f, 22.0f);
        sa.add_or_update(20u, reinterpret_cast<void*>(0x4002), 100.0f, 100.0f, 120.0f, 22.0f);
        sa.add_or_update(30u, reinterpret_cast<void*>(0x4003), 100.0f, 100.0f, 120.0f, 22.0f);
        sb.add_or_update(10u, reinterpret_cast<void*>(0x5001), 500.0f, 500.0f, 140.0f, 22.0f);
        sa.solve();
        sb.solve();
        CHECK(sa.count() == 3u && sb.count() == 1u);

        // Explicit remove on mgr_a must not touch mgr_b.
        sa.remove(20u);
        CHECK(sa.count() == 2u && sb.count() == 1u);

        // Next frame: only touch entity 10 on mgr_a -> entity 30 is pruned as stale.
        sa.add_or_update(10u, reinterpret_cast<void*>(0x4001), 100.0f, 100.0f, 120.0f, 22.0f);
        sa.solve();
        CHECK(sa.count() == 1u);
        CHECK(sa.labels()[0].entity_id == 10u);

        // Dtor of mgr_a erases only mgr_a; mgr_b survives.
        reg.erase(mgr_a);
        CHECK(reg.manager_count() == 1u);
        CHECK(reg.find(mgr_a) == nullptr);
        CHECK(reg.find(mgr_b) != nullptr && reg.find(mgr_b)->count() == 1u);

        reg.clear_all();
        CHECK(reg.manager_count() == 0u);
    }

    // 6. Degenerate inputs (0/negative/NaN/Inf dimensions, NaN/Inf/huge/FLT_MAX coords & dims).
    {
        FastLabelLayoutSolver solver;
        const float qnan = std::numeric_limits<float>::quiet_NaN();
        const float pinf = std::numeric_limits<float>::infinity();
        const float fmax = std::numeric_limits<float>::max();
        solver.add_or_update(1u, reinterpret_cast<void*>(0x6001), qnan, 100.0f, 100.0f, 20.0f);
        solver.add_or_update(2u, reinterpret_cast<void*>(0x6002), 100.0f, pinf, 100.0f, 20.0f);
        solver.add_or_update(3u, reinterpret_cast<void*>(0x6003), 100.0f, 100.0f, 0.0f, 20.0f);
        solver.add_or_update(4u, reinterpret_cast<void*>(0x6004), 100.0f, 100.0f, -50.0f, -10.0f);
        solver.add_or_update(5u, reinterpret_cast<void*>(0x6005), 100.0f, 100.0f, qnan, pinf);
        solver.add_or_update(6u, reinterpret_cast<void*>(0x6006), 1.0e9f, -1.0e9f, 200.0f, 24.0f);
        solver.add_or_update(7u, reinterpret_cast<void*>(0x6007), 1.0e9f, -1.0e9f, 200.0f, 24.0f);
        // Extreme-finite anchors (> kMaxCoord) are rejected; extreme-finite dims are clamped cleanly.
        solver.add_or_update(8u, reinterpret_cast<void*>(0x6008), 0.0f, 2.0e38f, 200.0f, 2.0e38f);
        solver.add_or_update(9u, reinterpret_cast<void*>(0x6009), 0.0f, 2.0e38f, 200.0f, 24.0f);
        solver.add_or_update(10u, reinterpret_cast<void*>(0x600a), 0.0f, fmax, 200.0f, 24.0f);
        solver.add_or_update(11u, reinterpret_cast<void*>(0x600b), 0.0f, fmax, 200.0f, 24.0f);
        solver.add_or_update(12u, reinterpret_cast<void*>(0x600c), 0.0f, 100.0f, 2.0e38f, 2.0e38f);
        solver.add_or_update(13u, reinterpret_cast<void*>(0x600d), 0.0f, 100.0f, fmax, 24.0f);
        solver.solve();
        // Entities 1, 2, 8..11 (non-finite or out-of-range anchors) are rejected; 3..7, 12..13 placed cleanly.
        CHECK(solver.count() == 7u);
        const FastLabelEntry* e6 = nullptr;
        const FastLabelEntry* e7 = nullptr;
        const FastLabelEntry* e12 = nullptr;
        const FastLabelEntry* e13 = nullptr;
        for (const FastLabelEntry& e : solver.labels()) {
            CHECK(std::isfinite(e.placed_x));
            CHECK(std::isfinite(e.placed_y));
            if (e.entity_id == 6u) e6 = &e;
            if (e.entity_id == 7u) e7 = &e;
            if (e.entity_id == 12u) e12 = &e;
            if (e.entity_id == 13u) e13 = &e;
        }
        CHECK(e6 != nullptr && e7 != nullptr && e12 != nullptr && e13 != nullptr);
        CHECK(e6->placed_x != e7->placed_x || e6->placed_y != e7->placed_y);
        CHECK(!FastLabelLayoutSolver::aabb_overlaps(
            e6->placed_x, e6->placed_y, e6->width, e6->height,
            e7->placed_x, e7->placed_y, e7->width, e7->height));
        CHECK(e12->width <= FastLabelLayoutSolver::kMaxDim && e12->height <= FastLabelLayoutSolver::kMaxDim);
        CHECK(e13->width <= FastLabelLayoutSolver::kMaxDim && e13->height <= FastLabelLayoutSolver::kMaxDim);
        CHECK(count_overlaps(solver.labels()) == 0u);
    }

    // 7. AnchorHint regression: a wide label pushed to outer rings must not make a smaller
    //    subsequent label in the same anchor cell skip free inner rings.
    {
        FastLabelLayoutSolver solver;
        // Two side blockers framing (500, 500) so a 420px-wide label cannot fit in inner rings,
        // while an 80px-wide label fits easily in ring 1.
        solver.add_or_update(1u, reinterpret_cast<void*>(0x6101), 300.0f, 300.0f, 120.0f, 400.0f);
        solver.add_or_update(2u, reinterpret_cast<void*>(0x6102), 620.0f, 300.0f, 120.0f, 400.0f);
        // First small label takes anchor (500, 500); second takes ring 1 slot 0 and seeds hint.
        solver.add_or_update(3u, reinterpret_cast<void*>(0x6103), 500.0f, 500.0f, 80.0f, 20.0f);
        solver.add_or_update(4u, reinterpret_cast<void*>(0x6104), 500.0f, 500.0f, 80.0f, 20.0f);
        // Wide label at same anchor cannot fit between x=420 and x=620 for many rings.
        solver.add_or_update(5u, reinterpret_cast<void*>(0x6105), 500.0f, 500.0f, 420.0f, 24.0f);
        // Subsequent small label at same anchor must still land in ring 1 (not outer rings/fallback).
        solver.add_or_update(6u, reinterpret_cast<void*>(0x6106), 500.0f, 500.0f, 80.0f, 20.0f);
        solver.solve();
        CHECK(count_overlaps(solver.labels()) == 0u);
        const FastLabelEntry* small_after = nullptr;
        for (const FastLabelEntry& e : solver.labels()) {
            if (e.entity_id == 6u) small_after = &e;
        }
        CHECK(small_after != nullptr);
        CHECK(std::fabs(small_after->placed_x - 500.0f) < 1.0f);
        CHECK(std::fabs(small_after->placed_y - 500.0f) < 30.0f);
    }

    // 8. LECE_DISABLE_FAST_LABEL_LAYOUT env parsing (including whitespace trimming) & idle reset(nullptr).
    {
        CHECK(nativemods::fast_label_layout::reset(nullptr));
        constexpr const char* kEnv = "LECE_DISABLE_FAST_LABEL_LAYOUT";
        std::string saved;
        bool had_saved = false;
#if defined(_WIN32)
        char prev_buf[256] = {};
        const DWORD prev_n = GetEnvironmentVariableA(kEnv, prev_buf, sizeof(prev_buf));
        if (prev_n > 0u && prev_n < sizeof(prev_buf)) {
            saved.assign(prev_buf, prev_n);
            had_saved = true;
        }
        auto set_env = [&](const char* v) {
            SetEnvironmentVariableA(kEnv, v);
        };
#else
        if (const char* prev = std::getenv(kEnv)) {
            saved = prev;
            had_saved = true;
        }
        auto set_env = [&](const char* v) {
            if (v) setenv(kEnv, v, 1);
            else unsetenv(kEnv);
        };
#endif
        set_env(nullptr);
        CHECK(!nativemods::fast_label_layout::disabled_by_env());
        set_env("");
        CHECK(!nativemods::fast_label_layout::disabled_by_env());
        set_env("   ");
        CHECK(!nativemods::fast_label_layout::disabled_by_env());
        set_env("0");
        CHECK(!nativemods::fast_label_layout::disabled_by_env());
        set_env("false");
        CHECK(!nativemods::fast_label_layout::disabled_by_env());
        set_env("1");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env(" 1 ");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env("1 ");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env("true");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env(" TRUE ");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env("on");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env("yes");
        CHECK(nativemods::fast_label_layout::disabled_by_env());
        set_env(had_saved ? saved.c_str() : nullptr);
    }

    // 9. Performance benchmark: 1,000 dense overlapping labels at the exact same anchor < 5 ms & 0 overlaps.
    {
        FastLabelLayoutSolver solver;
        constexpr uint32_t kBurst = 1000u;
        for (uint32_t i = 1u; i <= kBurst; ++i) {
            solver.add_or_update(
                i,
                reinterpret_cast<void*>(static_cast<uintptr_t>(0x7000u + i)),
                960.0f,
                540.0f,
                160.0f,
                22.0f);
        }
        const auto t0 = std::chrono::steady_clock::now();
        solver.solve();
        const auto t1 = std::chrono::steady_clock::now();
        const double elapsed_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        std::printf("  [bench] fast_label_layout 1000 dense same-anchor labels: %.3f ms\n", elapsed_ms);
        CHECK(solver.count() == kBurst);
        CHECK(count_overlaps(solver.labels()) == 0u);
        CHECK(elapsed_ms < 5.0);

        // Steady-state pan frame for 1,000 labels (should be even faster).
        for (uint32_t i = 1u; i <= kBurst; ++i) {
            solver.add_or_update(
                i,
                reinterpret_cast<void*>(static_cast<uintptr_t>(0x7000u + i)),
                972.0f,
                532.0f,
                160.0f,
                22.0f);
        }
        const auto t2 = std::chrono::steady_clock::now();
        solver.solve();
        const auto t3 = std::chrono::steady_clock::now();
        const double pan_ms = std::chrono::duration<double, std::milli>(t3 - t2).count();
        std::printf("  [bench] fast_label_layout 1000 steady-state pan labels: %.3f ms\n", pan_ms);
        CHECK(count_overlaps(solver.labels()) == 0u);
        CHECK(pan_ms < 5.0);
    }

    // 10. Per-manager vanilla_drained tracking is independent of has_seen and resets on erase.
    {
        FastLabelLayoutRegistry reg;
        void* mgr = reinterpret_cast<void*>(0x10000900u);
        CHECK(!reg.has_seen(mgr));
        CHECK(!reg.is_vanilla_drained(mgr));
        (void)reg.get_or_create(mgr);
        CHECK(reg.has_seen(mgr));
        CHECK(!reg.is_vanilla_drained(mgr));
        reg.mark_vanilla_drained(mgr);
        CHECK(reg.is_vanilla_drained(mgr));
        reg.erase(mgr);
        CHECK(!reg.has_seen(mgr));
        CHECK(!reg.is_vanilla_drained(mgr));
    }

    // 11. Feedback-drift regression: repeated add_or_update with previously written placed_x/y produces 0 drift.
    {
        FastLabelLayoutSolver solver;
        void* c1 = reinterpret_cast<void*>(0x8101);
        void* c2 = reinterpret_cast<void*>(0x8102);
        solver.add_or_update(1u, c1, 500.0f, 500.0f, 160.0f, 24.0f);
        solver.add_or_update(2u, c2, 500.0f, 500.0f, 160.0f, 24.0f);
        solver.solve();
        CHECK(count_overlaps(solver.labels()) == 0u);

        float init_x1 = 0.0f, init_y1 = 0.0f, init_x2 = 0.0f, init_y2 = 0.0f;
        for (const FastLabelEntry& e : solver.labels()) {
            solver.mark_written_back(e.entity_id, e.placed_x, e.placed_y);
            if (e.entity_id == 1u) { init_x1 = e.placed_x; init_y1 = e.placed_y; }
            if (e.entity_id == 2u) { init_x2 = e.placed_x; init_y2 = e.placed_y; }
        }
        CHECK(init_x2 != 500.0f || init_y2 != 500.0f);

        // Simulate 50 frames where caller passes back the written placed_x/y without resetting +0x150/+0x154.
        for (int frame = 0; frame < 50; ++frame) {
            solver.add_or_update(1u, c1, init_x1, init_y1, 160.0f, 24.0f);
            solver.add_or_update(2u, c2, init_x2, init_y2, 160.0f, 24.0f);
            solver.solve();
            for (const FastLabelEntry& e : solver.labels()) {
                solver.mark_written_back(e.entity_id, e.placed_x, e.placed_y);
                if (e.entity_id == 1u) {
                    CHECK(e.placed_x == init_x1 && e.placed_y == init_y1);
                    CHECK(e.anchor_x == 500.0f && e.anchor_y == 500.0f);
                }
                if (e.entity_id == 2u) {
                    CHECK(e.placed_x == init_x2 && e.placed_y == init_y2);
                    CHECK(e.anchor_x == 500.0f && e.anchor_y == 500.0f);
                }
            }
        }

        // Subsequent genuine anchor shift moves both labels cleanly by (+20, +15).
        solver.add_or_update(1u, c1, 520.0f, 515.0f, 160.0f, 24.0f);
        solver.add_or_update(2u, c2, 520.0f, 515.0f, 160.0f, 24.0f);
        solver.solve();
        for (const FastLabelEntry& e : solver.labels()) {
            if (e.entity_id == 1u) {
                CHECK(std::fabs(e.placed_x - (init_x1 + 20.0f)) < 1.0e-3f);
                CHECK(std::fabs(e.placed_y - (init_y1 + 15.0f)) < 1.0e-3f);
            }
            if (e.entity_id == 2u) {
                CHECK(std::fabs(e.placed_x - (init_x2 + 20.0f)) < 1.0e-3f);
                CHECK(std::fabs(e.placed_y - (init_y2 + 15.0f)) < 1.0e-3f);
            }
        }
    }

    // 12. Off-grid labels (x > 4480, y > 2528) & ring-32 fallback spills do not poison anchor_hints or degrade.
    {
        FastLabelLayoutSolver solver;
        // Large blocker forces labels at (6000, 4000) to exhaust all 32 rings and hit fallback spill.
        solver.add_or_update(1u, reinterpret_cast<void*>(0x8201), -20000.0f, -20000.0f, 50000.0f, 50000.0f);
        for (uint32_t i = 2u; i <= 251u; ++i) {
            solver.add_or_update(
                i,
                reinterpret_cast<void*>(static_cast<uintptr_t>(0x8200u + i)),
                6000.0f,
                4000.0f,
                160.0f,
                22.0f);
        }
        // Unrelated off-grid labels at distinct cells must not share clamped edge buckets or anchor_hints.
        solver.add_or_update(500u, reinterpret_cast<void*>(0x8500), 32000.0f, 3500.0f, 160.0f, 22.0f);
        solver.add_or_update(501u, reinterpret_cast<void*>(0x8501), 32000.0f, 3500.0f, 160.0f, 22.0f);
        solver.add_or_update(502u, reinterpret_cast<void*>(0x8502), 34000.0f, 4500.0f, 160.0f, 22.0f);

        const auto t0 = std::chrono::steady_clock::now();
        solver.solve();
        const auto t1 = std::chrono::steady_clock::now();
        const double elapsed_ms = std::chrono::duration<double, std::milli>(t1 - t0).count();
        CHECK(count_overlaps(solver.labels()) == 0u);
        CHECK(elapsed_ms < 25.0);

        const FastLabelEntry* e500 = nullptr;
        const FastLabelEntry* e501 = nullptr;
        const FastLabelEntry* e502 = nullptr;
        for (const FastLabelEntry& e : solver.labels()) {
            if (e.entity_id == 500u) e500 = &e;
            if (e.entity_id == 501u) e501 = &e;
            if (e.entity_id == 502u) e502 = &e;
        }
        CHECK(e500 != nullptr && e501 != nullptr && e502 != nullptr);
        CHECK(e500->placed_x == 32000.0f && e500->placed_y == 3500.0f);
        // e501 collides only with e500 -> lands in ring 1, NOT poisoned into ring-32 fallback.
        CHECK(std::fabs(e501->placed_x - 32000.0f) < 1.0f);
        CHECK(std::fabs(e501->placed_y - 3500.0f) < 30.0f);
        CHECK(e502->placed_x == 34000.0f && e502->placed_y == 4500.0f);
    }

    // 13. write_back_control_pos updates both unlocked floats before firing OnPositionChanged once.
    {
        struct FakeCtrl {
            void*   vtable;
            uint8_t pad[0x150 - sizeof(void*)];
            float   pos_x;       // +0x150
            float   pos_y;       // +0x154
            uint8_t x_locked;    // +0x158
            uint8_t pad2[7];
            uint8_t y_locked;    // +0x160
            uint8_t pad3[7];
            int     cb_count;
            float   cb_seen_x;
            float   cb_seen_y;
        };
        static_assert(offsetof(FakeCtrl, pos_x) == 0x150u);
        static_assert(offsetof(FakeCtrl, pos_y) == 0x154u);
        static_assert(offsetof(FakeCtrl, x_locked) == 0x158u);
        static_assert(offsetof(FakeCtrl, y_locked) == 0x160u);

        struct CbHelper {
            static void NM_CALL on_pos_changed(void* raw) {
                auto* fc = static_cast<FakeCtrl*>(raw);
                ++fc->cb_count;
                fc->cb_seen_x = fc->pos_x;
                fc->cb_seen_y = fc->pos_y;
            }
        };
        void* vtable[86] = {};
        vtable[85] = reinterpret_cast<void*>(&CbHelper::on_pos_changed);

        FakeCtrl ctrl{};
        ctrl.vtable = vtable;
        ctrl.pos_x = 10.0f;
        ctrl.pos_y = 20.0f;
        float fx = 0.0f, fy = 0.0f;
        CHECK(nativemods::fast_label_layout::write_back_control_pos(&ctrl, 123.5f, 456.25f, &fx, &fy));
        CHECK(ctrl.cb_count == 1);
        CHECK(ctrl.cb_seen_x == 123.5f && ctrl.cb_seen_y == 456.25f);
        CHECK(fx == 123.5f && fy == 456.25f);

        // No-op write-back must not fire OnPositionChanged again.
        CHECK(nativemods::fast_label_layout::write_back_control_pos(&ctrl, 123.5f, 456.25f, &fx, &fy));
        CHECK(ctrl.cb_count == 1);

        // Locked X preserves pos_x and updates only pos_y with a single callback.
        ctrl.x_locked = 1u;
        CHECK(nativemods::fast_label_layout::write_back_control_pos(&ctrl, 999.0f, 700.0f, &fx, &fy));
        CHECK(ctrl.cb_count == 2);
        CHECK(ctrl.pos_x == 123.5f && ctrl.pos_y == 700.0f);
        CHECK(ctrl.cb_seen_x == 123.5f && ctrl.cb_seen_y == 700.0f);
        CHECK(fx == 123.5f && fy == 700.0f);
    }

    // 14. Failed same-frame add_or_update (null control or invalid anchor) removes prior entry.
    {
        FastLabelLayoutSolver solver;
        void* stale_ctrl = reinterpret_cast<void*>(0x8601);
        void* live_ctrl = reinterpret_cast<void*>(0x8602);
        solver.add_or_update(1u, stale_ctrl, 400.0f, 300.0f, 180.0f, 24.0f);
        solver.add_or_update(2u, live_ctrl, 400.0f, 300.0f, 180.0f, 24.0f);
        // Same-frame update for entity 1 fails with nullptr control -> removes entity 1.
        solver.add_or_update(1u, nullptr, 400.0f, 300.0f, 180.0f, 24.0f);
        solver.solve();
        CHECK(solver.count() == 1u);
        CHECK(solver.labels()[0].entity_id == 2u);
        CHECK(solver.labels()[0].control == live_ctrl);
        CHECK(solver.labels()[0].placed_x == 400.0f && solver.labels()[0].placed_y == 300.0f);

        // Same-frame update with non-finite anchor also removes prior entry.
        solver.add_or_update(2u, live_ctrl, std::numeric_limits<float>::quiet_NaN(), 300.0f, 180.0f, 24.0f);
        solver.solve();
        CHECK(solver.count() == 0u);
    }

    // 15. INT32_MAX-boundary grid cell coordinates in overlaps_grid/insert_grid (no signed overflow / hang).
    {
        FastLabelLayoutSolver solver;
        double highest_y = 0.0;
        for (uint32_t frame = 0; frame < 40u; ++frame) {
            solver.add_or_update(1u, reinterpret_cast<void*>(0x8701), -5.0e5f, -1.0e9f, 1.0e6f, 1.0e6f);
            solver.add_or_update(2u, reinterpret_cast<void*>(0x8702), 0.0f, 1.0e9f, 100.0f, 20.0f);
            if (frame > 0u) {
                const uint32_t prev_id = 10u + frame - 1u;
                solver.add_or_update(
                    prev_id,
                    reinterpret_cast<void*>(static_cast<uintptr_t>(0x8800u + prev_id)),
                    0.0f,
                    1.0e9f,
                    100.0f,
                    20.0f);
            }
            const uint32_t cur_id = 10u + frame;
            solver.add_or_update(
                cur_id,
                reinterpret_cast<void*>(static_cast<uintptr_t>(0x8800u + cur_id)),
                0.0f,
                -1.0e9f + 5.0e5f,
                100.0f,
                20.0f);
            solver.solve();
            CHECK(count_overlaps(solver.labels()) == 0u);
            for (const FastLabelEntry& e : solver.labels()) {
                if (static_cast<double>(e.placed_y) > highest_y) {
                    highest_y = static_cast<double>(e.placed_y);
                }
            }
        }
        // Exceeds INT32_MAX * kCellH + kGridMinY (~6.872e10), exercising cy0 == cy1 == INT32_MAX.
        CHECK(highest_y > 7.0e10);
    }

    ++g_tests_passed;
    return 0;
}

static int test_custom_loading_screen_hook() {
    using namespace nativemods;

    CHECK(nm_initialize_for_build(
              NM_BUILD_3_29_3D_328228,
              0x140000000ull,
              0x4d9a000u,
              "e9ba3d31c4d922e1826ef01d02fd22178a001b29e17264b68fc2446efd41f53d") == NM_OK);

    // 1. Address table verification for 3.29.3d loading-screen symbols.
    nm_symbol_info_t pick_sym{}, from_sym{}, sync_sym{}, rel_sym{};
    CHECK(nm_lookup_symbol("frame.area_loading_pick_image", &pick_sym) == NM_OK);
    CHECK(nm_lookup_symbol("ui.image_handle_from_cstr", &from_sym) == NM_OK);
    CHECK(nm_lookup_symbol("ui.image_sync_load", &sync_sym) == NM_OK);
    CHECK(nm_lookup_symbol("ui.image_handle_release", &rel_sym) == NM_OK);
    CHECK(pick_sym.rva == 0x152abb0ull
          && pick_sym.expected_bytes_hex != nullptr && pick_sym.expected_bytes_hex[0] != '\0');
    CHECK(from_sym.rva == 0x0f2e30ull
          && from_sym.expected_bytes_hex != nullptr && from_sym.expected_bytes_hex[0] != '\0');
    CHECK(sync_sym.rva == 0x186b600ull
          && sync_sym.expected_bytes_hex != nullptr && sync_sym.expected_bytes_hex[0] != '\0');
    CHECK(rel_sym.rva == 0x186b400ull
          && rel_sym.expected_bytes_hex != nullptr && rel_sym.expected_bytes_hex[0] != '\0');
    CHECK(sizeof(nm_loading_screen_context_t) == 48u);

    // 2. Dispatch harness with fake image resource + gpu texture vtable.
    struct FakeHandle { void* vtable; void* resource; };
    struct FakeGpuTex { void* const* vtable; };
    struct FakeRes {
        uint8_t bytes[0x90];
    };
    struct Harness {
        int orig_calls = 0;
        int from_cstr_calls = 0;
        int sync_load_calls = 0;
        int release_calls = 0;
        int tex_touch_calls = 0;
        bool fail_load = false;
        bool release_throws = false;
        std::u16string last_wide_path;
        FakeRes res{};
        FakeGpuTex gpu_tex{};
        void* tex_vtable[4]{nullptr, nullptr, nullptr, nullptr};
    };
    static Harness* s_h = nullptr;
    Harness h{};
    s_h = &h;

    auto fake_tex_touch = +[](void* /*tex*/) NM_CALL {
        s_h->tex_touch_calls++;
    };
    h.tex_vtable[3] = reinterpret_cast<void*>(fake_tex_touch);
    h.gpu_tex.vtable = h.tex_vtable;

    auto fake_orig = +[](void* /*raw_ctx*/, void* out_handle) NM_CALL -> void* {
        s_h->orig_calls++;
        auto* fh = static_cast<FakeHandle*>(out_handle);
        fh->vtable = reinterpret_cast<void*>(0x1111);
        fh->resource = reinterpret_cast<void*>(0x2222);
        return out_handle;
    };
    auto fake_from_cstr = +[](void* out_handle, const uint16_t* wide_path) NM_CALL -> void* {
        s_h->from_cstr_calls++;
        s_h->last_wide_path.clear();
        for (const uint16_t* p = wide_path; p && *p != 0u; ++p) {
            s_h->last_wide_path.push_back(static_cast<char16_t>(*p));
        }
        std::memset(&s_h->res, 0, sizeof(s_h->res));
        auto* fh = static_cast<FakeHandle*>(out_handle);
        fh->vtable = reinterpret_cast<void*>(0x3333);
        fh->resource = &s_h->res;
        return out_handle;
    };
    auto fake_sync_load = +[](void* image_res) NM_CALL {
        s_h->sync_load_calls++;
        auto* r = static_cast<FakeRes*>(image_res);
        r->bytes[0x89] = 1u;
        if (!s_h->fail_load) {
            void* tex_ptr = &s_h->gpu_tex;
            std::memcpy(r->bytes + 0x28, &tex_ptr, sizeof(tex_ptr));
        }
    };
    auto fake_release = +[](void* /*image_res*/) NM_CALL {
        s_h->release_calls++;
        if (s_h->release_throws) {
            throw std::runtime_error("release boom");
        }
    };

    LiveEngineHooks::LoadingScreenDispatchOps ops{};
    ops.orig_pick_image = fake_orig;
    ops.from_cstr       = fake_from_cstr;
    ops.sync_load       = fake_sync_load;
    ops.release_res     = fake_release;

    nm_loading_screen_context_t ctx{};
    ctx.struct_size      = static_cast<uint32_t>(sizeof(ctx));
    ctx.area_id_utf8     = "1_1_town";
    ctx.area_name_utf8   = "Lioneye's Watch";
    ctx.act              = 1;
    ctx.hash16           = 0x1234u;
    ctx.override_flags   = 0u;
    ctx.stock_image_utf8 = "Art/Textures/Interface/LoadingImages/LioneyesWatch.dds";

    // Case A: no resolver -> falls through to original.
    CHECK(nm_loading_screen_set_resolver(nullptr, nullptr) == NM_OK);
    CHECK(!LiveEngineHooks::has_loading_screen_resolver_for_tests());
    FakeHandle fh{};
    void* ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(h.orig_calls == 1);
    CHECK(h.from_cstr_calls == 0);

    // Case B: resolver returns custom path with backslashes -> normalized, loaded, touched, no stock fallback.
    struct ResolverState {
        std::string return_path;
        int32_t     return_code = 1;
        bool        throw_exc   = false;
        std::string seen_area_id;
        int32_t     seen_act    = -1;
    } rstate{};
    rstate.return_path = "Art\\Textures\\Interface\\LoadingImages\\Mhfz\\wp_00.dds";

    auto test_resolver = +[](const nm_loading_screen_context_t* c, char* out, size_t cap, void* ud) NM_CALL -> int32_t {
        auto* rs = static_cast<ResolverState*>(ud);
        if (rs->throw_exc) {
            throw std::runtime_error("resolver boom");
        }
        rs->seen_area_id = c->area_id_utf8 ? c->area_id_utf8 : "";
        rs->seen_act     = c->act;
        if (rs->return_code != 0 && !rs->return_path.empty() && rs->return_path.size() < cap) {
            std::memcpy(out, rs->return_path.c_str(), rs->return_path.size() + 1u);
        }
        return rs->return_code;
    };

    CHECK(nm_loading_screen_set_resolver(test_resolver, &rstate) == NM_OK);
    CHECK(LiveEngineHooks::has_loading_screen_resolver_for_tests());
    fh = {};
    ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(rstate.seen_area_id == "1_1_town");
    CHECK(rstate.seen_act == 1);
    CHECK(h.orig_calls == 1);
    CHECK(h.from_cstr_calls == 1);
    CHECK(h.sync_load_calls == 1);
    CHECK(h.tex_touch_calls == 1);
    CHECK(h.release_calls == 0);
    CHECK(h.last_wide_path == u"Art/Textures/Interface/LoadingImages/Mhfz/wp_00.dds");
    CHECK(fh.resource == &h.res);

    // Case C: sync load fails (tex == nullptr) -> releases resource and falls back to stock.
    h.fail_load = true;
    fh = {};
    ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(h.from_cstr_calls == 2);
    CHECK(h.sync_load_calls == 2);
    CHECK(h.release_calls == 1);
    CHECK(h.orig_calls == 2);
    CHECK(fh.resource == reinterpret_cast<void*>(0x2222));

    // Case D: resolver returns 0 -> falls back to stock without touching image loader.
    h.fail_load = false;
    rstate.return_code = 0;
    fh = {};
    ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(h.from_cstr_calls == 2);
    CHECK(h.orig_calls == 3);

    // Case E: resolver throws -> caught cleanly, falls back to stock.
    rstate.return_code = 1;
    rstate.throw_exc = true;
    fh = {};
    ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(h.orig_calls == 4);

    // Case F: truncated 2/3/4-byte UTF-8 sequences -> rejected without reading past NUL, falls back to stock.
    rstate.throw_exc = false;
    const char* truncated_utf8[] = {
        "\xC2",
        "\xE2",
        "\xE2\x82",
        "\xF0",
        "\xF0\x9F",
        "\xF0\x9F\x98",
        "Art/\xE2",
        "Art/\xF0\x9F",
    };
    int expected_orig = h.orig_calls;
    const int from_before_utf8 = h.from_cstr_calls;
    for (const char* bad : truncated_utf8) {
        rstate.return_path = bad;
        fh = {};
        ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
        CHECK(ret == &fh);
        expected_orig++;
        CHECK(h.orig_calls == expected_orig);
        CHECK(h.from_cstr_calls == from_before_utf8);
        CHECK(fh.resource == reinterpret_cast<void*>(0x2222));
    }

    // Case G: sync_load fails AND release_res faults -> released at most once (no double-release), stock fallback.
    rstate.return_path = "Art/Loading/fault_release.dds";
    h.fail_load = true;
    h.release_throws = true;
    const int release_before = h.release_calls;
    fh = {};
    ret = LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(&ctx, nullptr, &fh, ops);
    CHECK(ret == &fh);
    CHECK(h.release_calls == release_before + 1);
    CHECK(h.orig_calls == expected_orig + 1);
    CHECK(fh.resource == reinterpret_cast<void*>(0x2222));
    h.fail_load = false;
    h.release_throws = false;

    // Cleanup
    CHECK(nm_loading_screen_set_resolver(nullptr, nullptr) == NM_OK);
    CHECK(!LiveEngineHooks::has_loading_screen_resolver_for_tests());
    s_h = nullptr;
    nm_shutdown();
    return 0;
}

int main(int argc, char** argv) {
    if (argc >= 2 && std::strcmp(argv[1], "--audio-lifecycle") == 0) return test_audio_lifecycle();
#if defined(_WIN32)
    if (argc >= 2 && std::strcmp(argv[1], "--dx12-restart") == 0) return test_dx12_swapchain_restart();
    if (argc >= 2 && std::strcmp(argv[1], "--shadow-stack-probe") == 0) return shadow_stack_probe();
    if (argc >= 2 && std::strcmp(argv[1], "--exit-with-audio-lock") == 0) return exit_with_audio_lock_held();
#endif
    if (argc >= 2 && std::strcmp(argv[1], "--overlay") == 0) {
        if (test_disk_overlay_precedence_lazy_size_and_range() != 0) return 1;
        if (test_disk_overlays_audio_and_wire_encoders() != 0) return 1;
        if (test_abi_080_overlay_runtime() != 0) return 1;
        if (test_ctl_input_modifiers() != 0) return 1;
        std::printf("OVERLAY C++20 SHIM TEST PASSED!\n");
        return 0;
    }
    if (argc >= 2 && std::strcmp(argv[1], "--build-id") == 0) {
        if (test_abi_table_and_build_recognition() != 0) return 1;
        if (test_address_table_3293d_and_3293c() != 0) return 1;
        std::printf("BUILD-ID C++20 SHIM TESTS PASSED!\n");
        return 0;
    }
    if (test_abi_table_and_build_recognition() != 0) return 1;
    if (test_address_table_3293d_and_3293c() != 0) return 1;
    if (test_byte_verification_wildcards() != 0) return 1;
    if (test_inline_and_vtable_hooks() != 0) return 1;
    if (test_exception_wall() != 0) return 1;
    if (test_game_allocator_header_abi() != 0) return 1;
    if (test_frame_queue_concurrency_and_isolation() != 0) return 1;
    if (test_file_overlay_and_channels() != 0) return 1;
    if (test_prologue_length_and_sha256() != 0) return 1;
    if (test_disk_overlay_precedence_lazy_size_and_range() != 0) return 1;
    if (test_disk_overlays_audio_and_wire_encoders() != 0) return 1;
    if (test_overlay_hash_prefilter_and_connection_token() != 0) return 1;
    if (test_x64_decoder_and_rip_relocation() != 0) return 1;
    if (test_multimod_pre_post_hook_chains() != 0) return 1;
    if (test_guarded_8arg_int_float_calls() != 0) return 1;
    if (test_exception_wall_seh_faults() != 0) return 1;
    if (test_utf16_extensions_nobom_and_overlay_reclaim() != 0) return 1;
    if (test_relocate_internal_jump_over_2gb() != 0) return 1;
    if (test_raw_detour_self_removal() != 0) return 1;
    if (test_concurrent_vtable_chain_install_remove_stress() != 0) return 1;
    if (test_short_function_and_midinsn_relocate_rejection() != 0) return 1;
    if (test_chained_hook_exception_unwind_and_active_calls() != 0) return 1;
    if (test_poe_bom_stripping_and_net_bounds() != 0) return 1;
    if (test_live_ui_vtable_mismatch_guards() != 0) return 1;
    if (test_phase1_prologues_hookengine_safety() != 0) return 1;
    if (test_phase1_input_screens_hover_and_pregame_callbacks() != 0) return 1;
    if (test_phase2_prologues_hookengine_safety() != 0) return 1;
    if (test_phase2_world_rbtree_stats_area_filter_camera() != 0) return 1;
    if (test_multichain_expected_bytes_longer_than_stolen() != 0) return 1;
    if (test_hook_publish_before_live() != 0) return 1;
    if (test_inline_hook_trampoline_published_before_live() != 0) return 1;
    if (test_inline_hook_prologue_rewrite_under_load() != 0) return 1;
    if (test_inline_hook_call_in_prologue_keeps_return_addresses() != 0) return 1;
    if (test_inline_hook_call_in_prologue_fallback_relocates_threads() != 0) return 1;
#if defined(_WIN32)
    if (test_user_shadow_stack_lookup() != 0) return 1;
#endif
    if (test_prologue_rewrite_failures_leave_target_untouched() != 0) return 1;
    if (test_prologue_rewrite_late_and_unsuspendable_threads() != 0) return 1;
    if (test_prologue_rewrite_freeze_time_with_many_threads() != 0) return 1;
#if defined(_WIN32)
    if (test_wine_skips_thread_freeze_by_default() != 0) return 1;
#endif
    if (test_hook_install_alloc_failure_rolls_back() != 0) return 1;
    if (test_vulkan_export_original_stored_before_redirect() != 0) return 1;
    if (test_virtual_focus_redirects_and_restores_module_imports() != 0) return 1;
    if (test_xinput_throttle_caches_not_connected_slots() != 0) return 1;
    if (test_audio_follows_game_volume() != 0) return 1;
#if defined(_WIN32)
    if (test_exit_with_audio_lock_held() != 0) return 1;
#endif
    if (test_ten_arg_raw_inline_detour() != 0) return 1;
    if (test_phase4_prologues_hookengine_safety() != 0) return 1;
    if (test_phase4_rich_ui_tooltips_and_stash_affinity() != 0) return 1;
    if (test_phase4_geal_rulesets_and_custom_ui_registries() != 0) return 1;
    if (test_phase4_geal_builtin_register_alignment() != 0) return 1;
    if (test_phase5_prologues_and_address_table() != 0) return 1;
    if (test_phase5_u32_stack_wire_format_and_override() != 0) return 1;
    if (test_phase5_compact_sockets_and_world_vfx() != 0) return 1;
    if (test_object_type_path_and_slot_guards() != 0) return 1;
    if (test_abi_070_area_transition_alloc_life_and_quest_flags() != 0) return 1;
    if (test_abi_080_overlay_runtime() != 0) return 1;
    if (test_ctl_input_modifiers() != 0) return 1;
    if (test_abi_090_stage1_services() != 0) return 1;
    if (test_abi_090_stage2_gamestate() != 0) return 1;
    if (test_read_original_code_under_hooks() != 0) return 1;
    if (test_patch_code() != 0) return 1;
    if (test_files_oodle_decompress() != 0) return 1;
    if (test_action_services() != 0) return 1;
    if (test_action_detours() != 0) return 1;
    if (test_action_events() != 0) return 1;
    if (test_tooltip_rebuild_identity_and_invalidation() != 0) return 1;
    if (test_ui_mount_guard() != 0) return 1;
    if (test_overlay_dir_batch_registration_and_lifo() != 0) return 1;
    if (test_startup_overlay_readiness_barrier() != 0) return 1;
    if (test_pre_area_pending_connection_selection_and_token_continuity() != 0) return 1;
    if (test_passive_tree_find_connected_nodes_patch() != 0) return 1;
    if (test_passive_tree_class_reconcile() != 0) return 1;
    if (test_atlas_cluster_jewels() != 0) return 1;
    if (test_atlas_cluster_registration_api() != 0) return 1;
    if (test_atlas_cluster_hardening_guards() != 0) return 1;
    if (test_atlas_central_widgets_registry_and_abi() != 0) return 1;
    if (test_audio_lifecycle() != 0) return 1;
    if (test_abi_0110_live_effects_bones_and_shader_diag() != 0) return 1;
    if (test_abi_0120_files_hot_reload_all() != 0) return 1;
    if (test_extreme_trace() != 0) return 1;
    if (test_pr_a2_native_hardening() != 0) return 1;
    {
        // Batch 3: pools, buffers & ceilings
        // 1. Oversized log line (>2048 chars, ends with '\n') + logger_read_since too_small
        uint64_t seq_before = 0;
        (void)nativemods::logger_read_since(0, nullptr, 0, &seq_before);
        std::string huge_msg(3000u, 'Z');
        huge_msg += "TAIL_MARKER";
        nativemods::logger_logf("INFO", "%s", huge_msg.c_str());
        char tiny[64]{};
        uint64_t seq_after = 0;
        bool too_small = false;
        const size_t needed = nativemods::logger_read_since(seq_before, tiny, sizeof(tiny), &seq_after, &too_small);
        CHECK(too_small);
        CHECK(needed > 3000u);
        CHECK(seq_after == seq_before);
        std::string full_log(needed, '\0');
        const size_t got = nativemods::logger_read_since(
            seq_before, full_log.data(), full_log.size(), &seq_after, &too_small);
        CHECK(!too_small);
        CHECK(got == needed);
        CHECK(!full_log.empty() && full_log.back() == '\n');
        CHECK(full_log.find("TAIL_MARKER\n") != std::string::npos);

        // 2. nm_overlay_read_logs propagates NM_ERR_BUFFER_TOO_SMALL on tiny buffer
        CHECK(nm_initialize_for_build(NM_BUILD_SYNTHETIC, 0x10000000ull, 0x10000u, nullptr) == NM_OK);
        uint32_t out_len = 0;
        uint64_t next_seq = 0;
        CHECK(nm_overlay_read_logs(seq_before, tiny, sizeof(tiny), &out_len, &next_seq) == NM_ERR_BUFFER_TOO_SMALL);
        CHECK(out_len >= needed);
        const uint32_t full_cap = static_cast<uint32_t>(full_log.size());
        CHECK(nm_overlay_read_logs(seq_before, full_log.data(), full_cap, &out_len, &next_seq) == NM_OK);
        CHECK(out_len == needed);

        // 2b. >256 KiB log message is capped with "... [truncated]" so OverlayReadLogs never deadlocks
        uint64_t cap_seq_before = 0;
        (void)nativemods::logger_read_since(0, nullptr, 0, &cap_seq_before);
        std::string gigantic_msg(300u * 1024u, 'Q');
        nativemods::logger_logf("INFO", "%s", gigantic_msg.c_str());
        size_t cap_needed = nativemods::logger_read_since(cap_seq_before, tiny, sizeof(tiny), &seq_after, &too_small);
        CHECK(too_small);
        CHECK(cap_needed > 200u * 1024u && cap_needed < 260u * 1024u);
        std::string cap_buf(cap_needed, '\0');
        uint32_t cap_out = 0;
        CHECK(nm_overlay_read_logs(cap_seq_before, cap_buf.data(), static_cast<uint32_t>(cap_buf.size()),
                                   &cap_out, &next_seq) == NM_OK);
        CHECK(cap_buf.find("... [truncated]\n") != std::string::npos);

        // 3. >64 CustomUiKindSlot registrations succeed (deque-backed)
        nm_custom_ui_control_callbacks_t ui_cbs{};
        ui_cbs.struct_size = sizeof(ui_cbs);
        std::vector<uint64_t> ui_handles;
        for (int i = 0; i < 80; ++i) {
            std::string kname = "Batch3Kind_" + std::to_string(i);
            uint64_t uh = 0;
            CHECK(nm_ui_register_custom_control_kind(kname.c_str(), &ui_cbs, nullptr, &uh) == NM_OK);
            CHECK(uh != 0);
            ui_handles.push_back(uh);
        }
        for (uint64_t uh : ui_handles) {
            CHECK(nm_ui_unregister_custom_control_kind(uh) == NM_OK);
        }

        // 4. 128 Atlas widget registrations succeed and 129th returns NM_ERR_QUEUE_FULL
        nm_atlas_widget_desc_t wd{};
        wd.struct_size = sizeof(wd);
        wd.kind = NM_ATLAS_WIDGET_COUNTER;
        std::vector<uint32_t> wids;
        for (int i = 0; i < 128; ++i) {
            uint32_t wid = 0;
            CHECK(nm_atlas_widget_register(&wd, &wid) == NM_OK);
            CHECK(wid != 0);
            wids.push_back(wid);
        }
        uint32_t overflow_wid = 0;
        CHECK(nm_atlas_widget_register(&wd, &overflow_wid) == NM_ERR_QUEUE_FULL);
        for (uint32_t wid : wids) {
            CHECK(nm_atlas_widget_unregister(wid) == NM_OK);
        }
        CHECK(nm_shutdown() == NM_OK);

        // 5. Atlas cluster jewel multi-marker stat stack retains all active IDs
        nativemods::atlas_cluster_reset_registrations();
        CHECK(nativemods::atlas_cluster_set_marker_stat_id(101u));
        CHECK(nativemods::atlas_cluster_set_marker_stat_id(202u));
        std::vector<uint32_t> markers;
        CHECK(nativemods::atlas_cluster_copy_marker_stat_ids(markers) == 2u);
        CHECK(std::find(markers.begin(), markers.end(), 101u) != markers.end());
        CHECK(std::find(markers.begin(), markers.end(), 202u) != markers.end());
        nativemods::atlas_cluster_reset_registrations();

        // 6. parse_map_key_tier raised ceiling (99 -> 999)
        CHECK(nativemods::Phase1Services::parse_map_key_tier("Metadata/Items/Maps/MapKeyTier150") == 150);
        CHECK(nativemods::Phase1Services::parse_map_key_tier("Metadata/Items/Maps/MapKeyTier1000") == -1);
        ++g_tests_passed;
    }
    if (test_fast_label_layout() != 0) return 1;
    if (test_custom_loading_screen_hook() != 0) return 1;

    std::printf("ALL %d NATIVEMODS C++20 SHIM TESTS PASSED!\n", g_tests_passed);
    return 0;
}
