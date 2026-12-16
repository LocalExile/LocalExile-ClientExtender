#pragma once

#include "nativemods_abi.h"
#include "readable_cache.hpp"

#include <array>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace nativemods {

class HookEngine;

struct AtlasProgress {
    int32_t count;
    float fill;
};
AtlasProgress atlas_progress(int32_t current, int32_t maximum) noexcept;

#if defined(_WIN32)
bool atlas_beacon_writable(void* tracker) noexcept;
bool atlas_supply_game_state(uint8_t* tracker, void* state) noexcept;
#endif

// 3.29.3d SetFont consumes an MSVC UTF-16 string and one intrusive asset reference.
struct AtlasCounterFont {
    union {
        char16_t        buf[8];
        const char16_t* ptr;
    };
    size_t len;
    size_t cap;
    std::array<uint8_t, 0x20> style;
    uint8_t* asset;
    uint8_t padding[8];
};
static_assert(sizeof(AtlasCounterFont) == 0x50 && offsetof(AtlasCounterFont, asset) == 0x40);

template <typename Assign, typename Retain>
bool copy_atlas_counter_font(AtlasCounterFont& dst, const AtlasCounterFont& src, Assign assign, Retain retain,
                             const uint8_t* current_asset) {
    // SetFont returns without consuming either resource when the asset matches.
    if (current_asset == src.asset) return false;
    dst = {};
    dst.cap = 7;
    assign(&dst, src.cap > 7 ? src.ptr : src.buf, src.len);
    dst.style = src.style;
    dst.asset = src.asset;
    if (dst.asset) retain(dst.asset);
    return true;
}

template <typename Slot, size_t N>
Slot* atlas_widget_slot(std::array<Slot, N>& slots, uint32_t id, uint32_t kind) noexcept {
    Slot* available = nullptr;
    for (auto& slot : slots) {
        if (slot.widget_id == id && slot.kind == kind) return &slot;
        if (!slot.widget_id && (!slot.elem || slot.kind == kind) && (!available || slot.elem)) available = &slot;
    }
    return available;
}

template <typename Runtime, typename Construct>
void* atlas_construct_screen(Runtime& runtime, Construct construct) {
    // Stock construction can refresh a tracker at a retired beacon's address.
    runtime.instances = {};
    runtime.has_widgets = false;
    runtime.synced_generation = 0;
    runtime.atlas_screen = nullptr;
    return runtime.atlas_screen = construct();
}

template <typename Create, typename Attach>
bool atlas_ensure_child(void*& child, bool& attached, Create create, Attach attach) {
    if (!child) child = create();
    if (child && !attached) attached = attach(child);
    return attached;
}

template <typename Slot, typename Spawn, typename Hide>
bool atlas_spawn_widget(Slot& slot, Spawn spawn, Hide hide) {
    bool attached = false;
    slot.initialized = guarded_access([&] { attached = spawn(); }) && attached;
    if (slot.initialized) return true;
    hide(slot);
    slot.widget_id = 0;
    slot.pos_initialized = false;
    return false;
}

template <typename Write, typename Show>
bool atlas_set_beacon_line(void* line, const std::wstring& text, Write write, Show show) {
    if (!line) return text.empty();
    const bool ok = text.empty() || write(line, text);
    show(line, ok && !text.empty());
    return ok;
}

constexpr uint32_t atlas_counter_style_flags(uint32_t flags) noexcept {
    // Registration belongs to the individual element, not its visual style.
    return flags & ~(1u << 19);
}

constexpr size_t atlas_beacon_sprite_offset(bool active) noexcept {
    return active ? 0x350u : 0x330u;
}

// Code offsets inside PoE's .text section for the 3.29.3d Central Atlas Widget hooks
// (beacons + counter plaques materialized via native PrimordialBossTracker & UITextElement).
struct AtlasWidgetsPatchLocations {
    // Hooked entry points
    size_t atlas_screen_ctor_offset             = 0;
    size_t atlas_screen_update_offset           = 0;
    size_t tracker_ctor_offset                  = 0;
    size_t tracker_refresh_offset               = 0;
    size_t tracker_update_progress_offset       = 0;
    size_t tracker_update_tooltip_offset        = 0;
    size_t get_primordial_tooltip_offset        = 0;
    size_t tracker_onclick_offset               = 0;
    size_t tracker_on_config_changed_offset     = 0;
    size_t tracker_update_opacity_scale_offset  = 0;

    // Decoded helper targets (relative to .text start)
    size_t ui_allocator_get_offset              = 0;
    size_t ui_allocator_alloc_slot_offset       = 0;
    size_t ui_text_element_ctor_offset          = 0;
    size_t ui_element_ctor_offset               = 0;
    size_t ui_element_add_child_offset          = 0;
    size_t ui_element_set_position_offset       = 0;
    size_t ui_element_set_visible_offset        = 0;
    size_t ui_element_set_interactive_offset    = 0;
    size_t ui_image_path_from_wstr_offset       = 0;
    size_t ui_image_path_dtor_offset            = 0;
    size_t game_wstring_assign_offset           = 0;
};

// Pure, platform-independent snapshot of a registered Central Atlas widget.
struct AtlasWidgetRecord {
    uint32_t    widget_id     = 0;
    uint32_t    kind          = NM_ATLAS_WIDGET_BEACON;
    int32_t     progress      = 0;
    int32_t     max_progress  = 0;
    bool        is_active     = false;
    float       offset_x      = 0.0f;
    float       offset_y      = 0.0f;
    std::string title;
    std::string tooltip;
    std::string active_tooltip;
    std::string text;
};

// Locate all Central Atlas Widget patch sites inside a .text buffer (fail-closed).
bool find_atlas_widgets_patch_locations(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasWidgetsPatchLocations& out) noexcept;

// Pure UTF-8 -> UTF-16LE conversion helper (bounded, handles BMP + surrogate pairs).
std::u16string utf8_to_u16_bounded(const std::string& utf8, size_t max_code_units = 512);

// Thread-safe dynamic Central Atlas Widget registry (zero hardcoded widgets by default).
nm_status_t atlas_widget_register(const nm_atlas_widget_desc_t* desc, uint32_t* out_widget_id) noexcept;
nm_status_t atlas_widget_update(uint32_t widget_id, const nm_atlas_widget_desc_t* desc) noexcept;
nm_status_t atlas_widget_unregister(uint32_t widget_id) noexcept;
void        atlas_widget_clear_all() noexcept;
void        atlas_widget_set_click_callback(nm_atlas_widget_click_fn callback, void* user_data) noexcept;

// Registry inspection & deterministic click dispatch (used by runtime hooks and unit tests).
size_t                         atlas_widget_registry_count() noexcept;
uint64_t                       atlas_widget_registry_generation() noexcept;
std::vector<AtlasWidgetRecord> atlas_widget_registry_snapshot();

template <typename Reconcile>
void atlas_reconcile_if_changed(uint64_t& synced, Reconcile reconcile) {
    const auto current = atlas_widget_registry_generation();
    if (current != synced && reconcile(atlas_widget_registry_snapshot())) synced = current;
}
bool                           atlas_widget_dispatch_click(uint32_t widget_id) noexcept;

// Live Win64 hook lifecycle (fail-closed, gated on NM_BUILD_3_29_3D_328228).
bool atlas_widgets_is_ready() noexcept;
bool install_atlas_widgets_patch(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept;
bool uninstall_atlas_widgets_patch(HookEngine* hooks) noexcept;

} // namespace nativemods
