#pragma once

#include "nativemods_abi.h"

#include <cstdint>

namespace nativemods {

class LiveEngineHooks;

void custom_stash_tab_configure(nm_build_id_t build_id, uint64_t image_base) noexcept;
void custom_stash_tab_set_game_thread_id(uint32_t thread_id) noexcept;
void custom_stash_tab_reset(LiveEngineHooks* hooks = nullptr, bool in_loader_lock = false) noexcept;

nm_status_t custom_stash_get_active_page(
    uint32_t                     stash_mode,
    nm_custom_stash_page_info_t* out_info);

nm_status_t custom_stash_apply_layout(
    void*                         page_handle,
    const char*                   backdrop_dds_utf8,
    const nm_custom_stash_slot_t* slots,
    uint32_t                      slot_count,
    LiveEngineHooks*              hooks);

nm_status_t custom_stash_clear_layout(
    void*            page_handle,
    LiveEngineHooks* hooks);

} // namespace nativemods
