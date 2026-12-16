#include "atlas_widgets_patch.hpp"

#include "exception_wall.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace nativemods {

namespace {

// ---------------------------------------------------------------------------
// Pattern scanning helpers (portable, unit-tested on Linux + Windows)
// ---------------------------------------------------------------------------

struct Pattern {
    const int16_t* bytes;
    size_t         len;
};

bool matches_at(const uint8_t* buf, size_t offset, const Pattern& pat) noexcept {
    for (size_t i = 0; i < pat.len; ++i) {
        const int16_t expected = pat.bytes[i];
        if (expected >= 0 && buf[offset + i] != static_cast<uint8_t>(expected)) {
            return false;
        }
    }
    return true;
}

size_t find_unique_in_range(
    const uint8_t* buf,
    size_t         start,
    size_t         end,
    const Pattern& pat,
    size_t&        out_first) noexcept {
    if (!buf || pat.len == 0 || end <= start || (end - start) < pat.len) {
        return 0;
    }
    const size_t limit = end - pat.len;
    size_t count = 0;
    const int16_t first_byte = pat.bytes[0];
    for (size_t i = start; i <= limit; ++i) {
        if (first_byte >= 0 && buf[i] != static_cast<uint8_t>(first_byte)) {
            continue;
        }
        if (matches_at(buf, i, pat)) {
            if (count == 0) {
                out_first = i;
            }
            ++count;
            if (count > 1) {
                return count;
            }
        }
    }
    return count;
}

bool decode_call_rel32(
    const uint8_t* code,
    size_t         code_size,
    size_t         call_offset,
    size_t&        out_target_offset) noexcept {
    if (!code || call_offset + 5u > code_size || code[call_offset] != 0xE8u) {
        return false;
    }
    int32_t rel = 0;
    std::memcpy(&rel, code + call_offset + 1u, sizeof(rel));
    const int64_t target = static_cast<int64_t>(call_offset) + 5 + static_cast<int64_t>(rel);
    if (target < 0 || static_cast<size_t>(target) >= code_size) {
        return false;
    }
    out_target_offset = static_cast<size_t>(target);
    return true;
}

// ---------------------------------------------------------------------------
// Live-verified 3.29.3d .text byte patterns (every pattern count == 1)
// ---------------------------------------------------------------------------

// AtlasScreen::ctor (RVA 0x00783f60) — 64-byte prologue.
constexpr int16_t kAtlasScreenCtorBytes[] = {
    0x48, 0x8B, 0xC4, 0x48, 0x89, 0x48, 0x08, 0x55, 0x53, 0x56, 0x57,
    0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0xA8, 0x78, 0xFE, 0xFF, 0xFF,
    0x48, 0x81, 0xEC, 0x48, 0x02, 0x00, 0x00,
    0x0F, 0x29, 0x70, 0xA8, 0x0F, 0x29, 0x78, 0x98,
    0x44, 0x0F, 0x29, 0x40, 0x88,
    0x44, 0x0F, 0x29, 0x88, 0x78, 0xFF, 0xFF, 0xFF,
    0x44, 0x0F, 0x29, 0x90, 0x68, 0xFF, 0xFF, 0xFF,
    0x44, 0x0F,
};
constexpr Pattern kAtlasScreenCtorPat{
    kAtlasScreenCtorBytes, sizeof(kAtlasScreenCtorBytes) / sizeof(kAtlasScreenCtorBytes[0])};

// AtlasScreen::Update (vtable[32], RVA 0x0078fcc0).
constexpr int16_t kAtlasScreenUpdateBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18,
    0x56, 0x57, 0x41, 0x56,
    0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00,
    0x0F, 0x29, 0xB4, 0x24, 0xB0, 0x00, 0x00, 0x00,
    0x0F, 0x28, 0xF2, 0x48, 0x8B, 0xD9,
    0x80, 0xB9, 0x1A, 0x07, 0x00,
};
constexpr Pattern kAtlasScreenUpdatePat{
    kAtlasScreenUpdateBytes, sizeof(kAtlasScreenUpdateBytes) / sizeof(kAtlasScreenUpdateBytes[0])};

// PrimordialBossTracker::ctor (RVA 0x007b5c20).
constexpr int16_t kTrackerCtorBytes[] = {
    0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x20, 0x48, 0x89, 0x48, 0x08,
    0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0xA8, 0x08, 0xFE, 0xFF, 0xFF,
    0x48, 0x81, 0xEC, 0xC0, 0x02, 0x00, 0x00,
    0x0F, 0x29, 0x70, 0xB8, 0x0F, 0x29, 0x78, 0xA8,
};
constexpr Pattern kTrackerCtorPat{
    kTrackerCtorBytes, sizeof(kTrackerCtorBytes) / sizeof(kTrackerCtorBytes[0])};

// PrimordialBossTracker::Refresh (RVA 0x007b8690).
constexpr int16_t kTrackerRefreshBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x10, 0x57,
    0x48, 0x81, 0xEC, 0xF0, 0x00, 0x00, 0x00,
    0x48, 0x8B, 0xF9, 0x48, 0x8B, 0x81, 0x08, 0x03, 0x00, 0x00,
    0x48, 0x85, 0xC0, 0x0F, 0x84, -1, -1, -1, -1,
    0x44, 0x0F, 0xB6, 0x81, 0x2B, 0x03, 0x00, 0x00,
    0x48, 0x8B, 0x88, 0x10, 0xC8, 0x00, 0x00,
};
constexpr Pattern kTrackerRefreshPat{
    kTrackerRefreshBytes, sizeof(kTrackerRefreshBytes) / sizeof(kTrackerRefreshBytes[0])};

// PrimordialBossTracker::UpdateProgress (RVA 0x007b80b0).
constexpr int16_t kTrackerUpdateProgressBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x20, 0x55, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x83, 0xEC, 0x60, 0x0F, 0x29, 0x74, 0x24, 0x50,
    0x48, 0x8B, 0xF9, 0x33, 0xF6,
    0x48, 0x8B, 0x89, 0x08, 0x03, 0x00, 0x00,
    0x48, 0x85, 0xC9, 0x0F, 0x84, -1, -1, -1, -1,
    0x4C, 0x8B, 0xB7, 0xD8, 0x02, 0x00,
};
constexpr Pattern kTrackerUpdateProgressPat{
    kTrackerUpdateProgressBytes, sizeof(kTrackerUpdateProgressBytes) / sizeof(kTrackerUpdateProgressBytes[0])};

// PrimordialBossTracker::UpdateTooltip (RVA 0x007b8300).
constexpr int16_t kTrackerUpdateTooltipBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x74, 0x24, 0x20,
    0x55, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0x6C, 0x24, 0xE0,
    0x48, 0x81, 0xEC, 0x20, 0x01, 0x00, 0x00,
    0x48, 0x8B, 0xF1, 0xC7, 0x45, 0x50, 0x00, 0x00, 0x00, 0x00,
};
constexpr Pattern kTrackerUpdateTooltipPat{
    kTrackerUpdateTooltipBytes, sizeof(kTrackerUpdateTooltipBytes) / sizeof(kTrackerUpdateTooltipBytes[0])};

// GetPrimordialTooltip (RVA 0x007ba1a0).
constexpr int16_t kGetPrimordialTooltipBytes[] = {
    0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x10, 0x48, 0x89, 0x48, 0x08,
    0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0xA8, 0xF8, 0xFE, 0xFF, 0xFF,
    0x48, 0x81, 0xEC, 0xD0, 0x01, 0x00, 0x00,
    0x0F, 0x29, 0x70, 0xB8, 0x8B, 0xDA, 0x48, 0x8B, 0xF9, 0x45, 0x33, 0xED,
};
constexpr Pattern kGetPrimordialTooltipPat{
    kGetPrimordialTooltipBytes, sizeof(kGetPrimordialTooltipBytes) / sizeof(kGetPrimordialTooltipBytes[0])};

// PrimordialBossTracker::OnClick (RVA 0x007b7f00).
constexpr int16_t kTrackerOnClickBytes[] = {
    0x40, 0x53, 0x48, 0x83, 0xEC, 0x30,
    0x80, 0xB9, 0x2B, 0x03, 0x00, 0x00, 0x00,
    0x48, 0x8B, 0xD9, 0x0F, 0x84, -1, -1, -1, -1,
    0x66, 0x83, 0xB9, 0x80, 0x03, 0x00, 0x00, 0x00,
    0x0F, 0x85, -1, -1, -1, -1,
    0xE8, -1, -1, -1, -1, 0x48, 0x8B, 0xC8,
};
constexpr Pattern kTrackerOnClickPat{
    kTrackerOnClickBytes, sizeof(kTrackerOnClickBytes) / sizeof(kTrackerOnClickBytes[0])};

// PrimordialBossTracker::UpdateOpacityAndScale (RVA 0x007b7e40).
constexpr int16_t kTrackerUpdateOpacityScaleBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18,
    0x57, 0x48, 0x83, 0xEC, 0x20,
    0x66, 0x83, 0xB9, 0x80, 0x03, 0x00, 0x00, 0x00,
    0x48, 0x8B, 0xD9, 0x48, 0x89, 0x6C, 0x24, 0x30,
    0x75, 0x29, 0x8B, 0x81, 0xE8,
};
constexpr Pattern kTrackerUpdateOpacityScalePat{
    kTrackerUpdateOpacityScaleBytes, sizeof(kTrackerUpdateOpacityScaleBytes) / sizeof(kTrackerUpdateOpacityScaleBytes[0])};

// Internal anchor inside AtlasScreen::ctor for CompletedMapCounterSlot alloc + UITextElement_ctor + AddChild.
// Call offsets: +0 (UIAllocator_Get), +13 (UIAllocator_AllocSlot), +34 (UITextElement_ctor), +68 (UIElement_AddChild).
constexpr int16_t kCounterAllocAnchorBytes[] = {
    0xE8, -1, -1, -1, -1,
    0xBA, 0xB8, 0x06, 0x00, 0x00,
    0x48, 0x8B, 0x08,
    0xE8, -1, -1, -1, -1,
    0x48, 0x8B, 0x08,
    0x4C, 0x8B, 0x41, 0x08,
    0x48, 0x8B, 0xC8,
    0x41, 0xFF, 0xD0,
    0x48, 0x8B, 0xC8,
    0xE8, -1, -1, -1, -1,
    0x48, 0x8B, 0xD8,
    0x48, 0xC7, 0x40, 0x08, 0xB8, 0x06, 0x00, 0x00,
    0x48, 0x8B, 0x56, 0x10,
    0x48, 0x2B, 0x56, 0x08,
    0x48, 0xC1, 0xFA, 0x03,
    0x4C, 0x8B, 0xC0,
    0x48, 0x8B, 0xCE,
    0xE8, -1, -1, -1, -1,
};
constexpr Pattern kCounterAllocAnchorPat{
    kCounterAllocAnchorBytes, sizeof(kCounterAllocAnchorBytes) / sizeof(kCounterAllocAnchorBytes[0])};

// Internal anchor inside AtlasScreen::ctor for CompletedMapCounterSlot image load + dtor.
// Call offsets: +30 (UIImagePath_FromWstr), +74 (UIImagePath_Dtor).
constexpr int16_t kCounterImageAnchorBytes[] = {
    0x49, 0x8B, 0xBE, 0xF8, 0x06, 0x00, 0x00,
    0x48, 0x8B, 0x87, 0x28, 0x02, 0x00, 0x00,
    0x48, 0x8B, 0x58, 0x50,
    0x48, 0x8D, 0x15, -1, -1, -1, -1,
    0x48, 0x8D, 0x4C, 0x24, 0x40,
    0xE8, -1, -1, -1, -1,
    0x90,
    0x41, 0xB0, 0x01,
    0x48, 0x8B, 0xD0,
    0x48, 0x8D, 0x8F, 0x28, 0x02, 0x00, 0x00,
    0xFF, 0xD3,
    0x90,
    0x48, 0x8D, 0x05, -1, -1, -1, -1,
    0x48, 0x89, 0x44, 0x24, 0x40,
    0x48, 0x8B, 0x4C, 0x24, 0x48,
    0x48, 0x85, 0xC9,
    0x74, 0x06,
    0xE8, -1, -1, -1, -1,
};
constexpr Pattern kCounterImageAnchorPat{
    kCounterImageAnchorBytes, sizeof(kCounterImageAnchorBytes) / sizeof(kCounterImageAnchorBytes[0])};

// Internal anchor inside AtlasScreen::ctor for SetPosition + tooltip UIElement_ctor.
// Call offsets: +14 (UIElement_SetPosition), +56 (UIElement_ctor).
constexpr int16_t kCounterPosTooltipAnchorBytes[] = {
    0x0F, 0x28, 0xD4,
    0x41, 0x0F, 0x28, 0xCC,
    0x49, 0x8B, 0x8E, 0xF8, 0x06, 0x00, 0x00,
    0xE8, -1, -1, -1, -1,
    0xE8, -1, -1, -1, -1,
    0xBA, 0xB8, 0x02, 0x00, 0x00,
    0x48, 0x8B, 0x08,
    0xE8, -1, -1, -1, -1,
    0x48, 0x8B, 0x08,
    0x4C, 0x8B, 0x41, 0x08,
    0x48, 0x8B, 0xC8,
    0x41, 0xFF, 0xD0,
    0x48, 0x8B, 0xD8,
    0x48, 0x8B, 0xC8,
    0xE8, -1, -1, -1, -1,
};
constexpr Pattern kCounterPosTooltipAnchorPat{
    kCounterPosTooltipAnchorBytes, sizeof(kCounterPosTooltipAnchorBytes) / sizeof(kCounterPosTooltipAnchorBytes[0])};

// Internal anchor inside PrimordialBossTracker::UpdateProgress for UIElement_SetVisible (+5).
constexpr int16_t kSetVisibleAnchorBytes[] = {
    0xB2, 0x01,
    0x49, 0x8B, 0xCE,
    0xE8, -1, -1, -1, -1,
};
constexpr Pattern kSetVisibleAnchorPat{
    kSetVisibleAnchorBytes, sizeof(kSetVisibleAnchorBytes) / sizeof(kSetVisibleAnchorBytes[0])};

// Internal anchor inside PrimordialBossTracker::Refresh for UIElement_SetInteractive (+3).
constexpr int16_t kSetInteractiveAnchorBytes[] = {
    0x48, 0x8B, 0xCF,
    0xE8, -1, -1, -1, -1,
    0x48, 0x8D, 0x8F, 0x28, 0x02, 0x00, 0x00,
};
constexpr Pattern kSetInteractiveAnchorPat{
    kSetInteractiveAnchorBytes, sizeof(kSetInteractiveAnchorBytes) / sizeof(kSetInteractiveAnchorBytes[0])};

// Internal anchor inside GetPrimordialTooltip for game_wstring_assign (+13).
constexpr int16_t kWstringAssignAnchorBytes[] = {
    0x45, 0x33, 0xC0,
    0x48, 0x8D, 0x15, -1, -1, -1, -1,
    0x48, 0x8B, 0xCF,
    0xE8, -1, -1, -1, -1,
};
constexpr Pattern kWstringAssignAnchorPat{
    kWstringAssignAnchorBytes, sizeof(kWstringAssignAnchorBytes) / sizeof(kWstringAssignAnchorBytes[0])};

// ---------------------------------------------------------------------------
// Thread-safe dynamic Central Atlas Widget registry (zero hardcoded widgets)
// ---------------------------------------------------------------------------

static_assert(sizeof(nm_atlas_widget_desc_t) == 672, "nm_atlas_widget_desc_t ABI size mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, title) == 0x020, "title offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, tooltip) == 0x060, "tooltip offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, active_tooltip) == 0x160, "active_tooltip offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, text) == 0x260, "text offset mismatch");

constexpr size_t kMaxRegisteredAtlasWidgets = 32;

std::mutex                     g_registry_mutex;
std::vector<AtlasWidgetRecord> g_registry;
uint32_t                       g_next_widget_id = 1;
uint64_t                       g_registry_gen   = 1;

std::mutex                 g_click_cb_mutex;
nm_atlas_widget_click_fn   g_click_callback  = nullptr;
void*                      g_click_user_data = nullptr;

std::string copy_fixed_cstr(const char* buf, size_t cap) {
    if (!buf || cap == 0) {
        return {};
    }
    size_t len = 0;
    while (len < cap && buf[len] != '\0') {
        ++len;
    }
    return std::string(buf, len);
}

bool validate_desc(const nm_atlas_widget_desc_t* desc) noexcept {
    if (!desc || desc->struct_size != sizeof(nm_atlas_widget_desc_t)) {
        return false;
    }
    if (desc->kind != NM_ATLAS_WIDGET_BEACON && desc->kind != NM_ATLAS_WIDGET_COUNTER) {
        return false;
    }
    if (desc->progress < 0 || desc->max_progress < 0) {
        return false;
    }
    if (!std::isfinite(desc->offset_x) || !std::isfinite(desc->offset_y) ||
        std::fabs(desc->offset_x) > 10000.0f || std::fabs(desc->offset_y) > 10000.0f) {
        return false;
    }
    return true;
}

void apply_desc(AtlasWidgetRecord& rec, const nm_atlas_widget_desc_t& desc) {
    rec.kind           = desc.kind;
    rec.progress       = desc.progress;
    rec.max_progress   = desc.max_progress;
    rec.is_active      = (desc.is_active != 0);
    rec.offset_x       = desc.offset_x;
    rec.offset_y       = desc.offset_y;
    rec.title          = copy_fixed_cstr(desc.title, sizeof(desc.title));
    rec.tooltip        = copy_fixed_cstr(desc.tooltip, sizeof(desc.tooltip));
    rec.active_tooltip = copy_fixed_cstr(desc.active_tooltip, sizeof(desc.active_tooltip));
    rec.text           = copy_fixed_cstr(desc.text, sizeof(desc.text));
}

#if defined(_WIN32)
// noexcept: called directly from game-thread detours; mutex/std::string copy failures must never unwind
// into game frames, so any exception degrades to "record not found".
bool find_widget_record_copy(uint32_t widget_id, AtlasWidgetRecord& out) noexcept {
    try {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        for (const auto& rec : g_registry) {
            if (rec.widget_id == widget_id) {
                out = rec;
                return true;
            }
        }
    } catch (...) {
    }
    return false;
}
#endif

// ---------------------------------------------------------------------------
// Live Win64 hooks (3.29.3d verified offsets & signatures)
// ---------------------------------------------------------------------------

std::atomic<bool> g_installed{false};

#if defined(_WIN32)

std::atomic<bool> g_installing{false};

// Verified 3.29.3d struct offsets & allocator sizes.
constexpr size_t   kPrimordialBossOptionRowSize    = 0x90u;
constexpr size_t   kAtlasScreenChildrenOffset      = 0xb8u;
constexpr size_t   kAtlasScreenTrackersBeginOffset = 0x6c8u;
constexpr size_t   kAtlasScreenTrackersEndOffset   = 0x6d0u;
constexpr size_t   kAtlasScreenCounterSlotOffset   = 0x6f8u;

constexpr size_t   kUiElementSizeFieldOffset       = 0x08u;
constexpr size_t   kUiElementManagerOffset         = 0x148u;
constexpr size_t   kUiManagerHoveredOffset         = 0x230u;
constexpr size_t   kUiElementFontHandleOffset      = 0x170u;
constexpr size_t   kUiElementFlagsOffset           = 0x1e8u;
constexpr size_t   kUiElementFrameSubobjOffset     = 0x220u;
constexpr size_t   kUiElementImageSubobjOffset     = 0x228u;
constexpr size_t   kUiTextElementTextIfaceOffset   = 0x298u;

constexpr size_t   kTrackerTooltipTextOffset       = 0x2c0u;
constexpr size_t   kTrackerNotchesOffset           = 0x2d8u;
constexpr size_t   kTrackerRowPtrOffset            = 0x2f0u;
constexpr size_t   kTrackerGameStateOffset         = 0x308u;
constexpr size_t   kTrackerDirtyOffset             = 0x328u;
constexpr size_t   kTrackerSelectedOffset          = 0x329u;
constexpr size_t   kTrackerUnlockedOffset          = 0x32bu;
constexpr size_t   kTrackerDisabledWordOffset      = 0x380u;
constexpr size_t   kTrackerAppearProgressOffset    = 0x384u;

constexpr size_t   kNotchesFillRatioOffset         = 0x298u;
constexpr size_t   kNotchesCountOffset             = 0x2a4u;

constexpr uint32_t kUiTextElementAllocSize         = 0x6b8u;
constexpr uint32_t kPrimordialTrackerAllocSize     = 0x390u;

// Maven sits at (0.0f, -230.0f) in AtlasScreen local coordinates around (0, 0).
constexpr float    kMavenAnchorX                   = 0.0f;
constexpr float    kMavenAnchorY                   = -230.0f;
constexpr float    kCounterSlotScaleX              = 1.65f;
constexpr float    kCounterSlotScaleY              = 1.3f;

// Synthetic PrimordialBossOptions boss_id base (stock IDs are 1=Maven, 2=Eater, 3=Exarch).
constexpr int32_t  kSyntheticBossIdBase            = 100000;

using AtlasScreenCtorFn         = void* (*)(void* self);
using AtlasScreenUpdateFn       = void (*)(void* self, void* arg2, float dt, void* arg4);
using TrackerCtorFn             = void* (*)(void* self, const void* row_handle);
using TrackerRefreshFn          = void (*)(void* self);
using TrackerUpdateProgressFn   = void (*)(void* self);
using GetPrimordialTooltipFn    = void* (*)(void* out_pair, int32_t boss_id);
using TrackerOnClickFn          = void (*)(void* self);

using UiAllocatorGetFn          = void** (*)();
using UiAllocatorAllocSlotFn    = void* (*)(void* mgr, uint32_t size);
using UiTextElementCtorFn       = void* (*)(void* self);
using UiElementAddChildFn       = void (*)(void* children_subobj, intptr_t index, void* child);
using UiElementSetPositionFn    = void (*)(void* elem, float x, float y);
using UiElementSetVisibleFn     = void (*)(void* elem, uint8_t visible);
using UiElementSetInteractiveFn = void (*)(void* elem, uint8_t interactive);
using UiImagePathFromWstrFn     = void* (*)(void* out_path, const wchar_t* wstr);
using UiImagePathDtorFn         = void (*)(void* inner_ptr);
using GameWstringAssignFn       = void* (*)(void* dst_wstr, const wchar_t* src, size_t len);

struct DatRowHandle {
    const void* row_ptr;
    const void* dat_file;
};

struct GameWString {
    union {
        wchar_t        buf[8];
        const wchar_t* ptr;
    };
    size_t len;
    size_t cap;
};
static_assert(sizeof(GameWString) == 32u, "MSVC x64 std::wstring layout is 32 bytes");

struct alignas(16) BeaconRowStorage {
    std::array<uint8_t, kPrimordialBossOptionRowSize> bytes{};
};

struct LiveWidgetInstance {
    uint32_t                          widget_id       = 0;
    uint32_t                          kind            = NM_ATLAS_WIDGET_BEACON;
    int32_t                           boss_id         = 0;
    void*                             elem            = nullptr;
    void*                             counter_tooltip = nullptr;
    std::unique_ptr<BeaconRowStorage> row_storage;
    std::string                       last_text;
    std::string                       last_tooltip;
    int32_t                           last_progress   = -1;
    int32_t                           last_max        = -1;
    bool                              last_active     = false;
    float                             last_offset_x   = 0.0f;
    float                             last_offset_y   = 0.0f;
    bool                              pos_initialized = false;
};

struct RuntimeState {
    std::mutex            install_mu;
    std::atomic<uint32_t> active_calls{0};
    std::atomic<bool>     reset_pending{false};
    bool                  removing = false;

    // Original trampolines (published atomically before hook jump goes live)
    HookOriginal<AtlasScreenCtorFn>         orig_atlas_ctor;
    HookOriginal<AtlasScreenUpdateFn>       orig_atlas_update;
    HookOriginal<TrackerRefreshFn>          orig_tracker_refresh;
    HookOriginal<TrackerUpdateProgressFn>   orig_tracker_progress;
    HookOriginal<GetPrimordialTooltipFn>    orig_get_tooltip;
    HookOriginal<TrackerOnClickFn>          orig_tracker_on_click;

    // Hook handles
    nm_hook_handle_t handle_atlas_ctor       = NM_HOOK_INVALID;
    nm_hook_handle_t handle_atlas_update     = NM_HOOK_INVALID;
    nm_hook_handle_t handle_tracker_refresh  = NM_HOOK_INVALID;
    nm_hook_handle_t handle_tracker_progress = NM_HOOK_INVALID;
    nm_hook_handle_t handle_get_tooltip      = NM_HOOK_INVALID;
    nm_hook_handle_t handle_tracker_on_click = NM_HOOK_INVALID;

    // Decoded direct helpers
    TrackerRefreshFn          fn_opacity_scale   = nullptr;
    TrackerCtorFn             fn_tracker_ctor    = nullptr;
    UiAllocatorGetFn          fn_alloc_get       = nullptr;
    UiAllocatorAllocSlotFn    fn_alloc_slot      = nullptr;
    UiTextElementCtorFn       fn_text_ctor       = nullptr;
    UiElementAddChildFn       fn_add_child       = nullptr;
    UiElementSetPositionFn    fn_set_pos         = nullptr;
    UiElementSetVisibleFn     fn_set_visible     = nullptr;
    UiElementSetInteractiveFn fn_set_interactive = nullptr;
    UiImagePathFromWstrFn     fn_image_from_wstr = nullptr;
    UiImagePathDtorFn         fn_image_dtor      = nullptr;
    GameWstringAssignFn       fn_wstring_assign  = nullptr;

    // Game-thread only. Teardown drains detours before touching live UI state.
    void*                                              atlas_screen      = nullptr;
    uint64_t                                           synced_generation = 0;
    std::unordered_map<uint32_t, LiveWidgetInstance>   instances;
    // Retired BeaconRowStorage buffers kept alive until a new AtlasScreen replaces the
    // previous one (since spawned PrimordialBossTracker children remain owned by AtlasScreen
    // and hold a raw pointer to row_storage at +0x2f0).
    std::vector<std::unique_ptr<BeaconRowStorage>>     retired_rows;
};

RuntimeState g_rt;

void finish_widget_reset() noexcept;

struct ActiveCallGuard {
    ActiveCallGuard() noexcept {
        g_rt.active_calls.fetch_add(1u, std::memory_order_acq_rel);
    }
    ~ActiveCallGuard() noexcept {
        if (g_rt.active_calls.fetch_sub(1u, std::memory_order_acq_rel) == 1u &&
            g_rt.reset_pending.load(std::memory_order_acquire)) {
            finish_widget_reset();
        }
    }
};

bool is_readable(const void* p, size_t len) noexcept {
    return ptr_readable_cached(p, len);
}

bool is_readable_addr(uintptr_t addr, size_t len) noexcept {
    return ptr_readable_cached(reinterpret_cast<const void*>(addr), len);
}

std::wstring u16_to_wstring(const std::u16string& s) {
    std::wstring out;
    out.reserve(s.size());
    for (char16_t ch : s) {
        out.push_back(static_cast<wchar_t>(ch));
    }
    return out;
}

std::wstring utf8_to_wstring_bounded(const std::string& utf8, size_t max_units = 512) {
    return u16_to_wstring(utf8_to_u16_bounded(utf8, max_units));
}

float compute_progress_ratio(int32_t current, int32_t max_count) noexcept {
    if (max_count <= 0) {
        return 0.0f;
    }
    const float ratio = static_cast<float>(current) / static_cast<float>(max_count);
    return std::clamp(ratio, 0.0f, 1.0f);
}

void* alloc_ui_object(uint32_t size) noexcept {
    if (!g_rt.fn_alloc_get || !g_rt.fn_alloc_slot) {
        return nullptr;
    }
    void** mgr_ptr = g_rt.fn_alloc_get();
    if (!mgr_ptr || !is_readable(mgr_ptr, sizeof(void*)) || !*mgr_ptr) {
        return nullptr;
    }
    void* slot = g_rt.fn_alloc_slot(*mgr_ptr, size);
    if (!slot || !is_readable(slot, sizeof(uintptr_t))) {
        return nullptr;
    }
    const auto vtbl = *reinterpret_cast<const uintptr_t*>(slot);
    if (!vtbl || !is_readable_addr(vtbl + 8u, sizeof(uintptr_t))) {
        return nullptr;
    }
    using AllocFn = void* (*)(void*, uint32_t);
    auto alloc_fn = *reinterpret_cast<const AllocFn*>(vtbl + 8u);
    return alloc_fn ? alloc_fn(slot, size) : nullptr;
}

void add_child_to_parent(void* parent_elem, void* child_elem) noexcept {
    if (!parent_elem || !child_elem || !g_rt.fn_add_child) {
        return;
    }
    auto* children = reinterpret_cast<uint8_t*>(parent_elem) + kAtlasScreenChildrenOffset;
    if (!is_readable(children, 0x18u)) {
        return;
    }
    const auto begin = *reinterpret_cast<const uintptr_t*>(children + 0x08u);
    const auto end   = *reinterpret_cast<const uintptr_t*>(children + 0x10u);
    if (end < begin) {
        return;
    }
    const intptr_t index = static_cast<intptr_t>(end - begin) >> 3;
    g_rt.fn_add_child(children, index, child_elem);
}

void set_text_element_text(void* text_elem, const std::wstring& text) noexcept {
    if (!text_elem || !is_readable(text_elem, kUiTextElementTextIfaceOffset + sizeof(uintptr_t))) {
        return;
    }
    auto* text_iface = reinterpret_cast<uint8_t*>(text_elem) + kUiTextElementTextIfaceOffset;
    const auto vtbl = *reinterpret_cast<const uintptr_t*>(text_iface);
    if (!vtbl || !is_readable_addr(vtbl + 0x10u, sizeof(uintptr_t))) {
        return;
    }
    using SetTextFn = void (*)(void*, GameWString*);
    auto set_text = *reinterpret_cast<const SetTextFn*>(vtbl + 0x10u);
    if (!set_text) {
        return;
    }
    // UITextElement::SetText consumes a game-heap GameWString by value and frees it with PoE's allocator.
    GameWString gw{};
    gw.cap = 7u;
    if (g_rt.fn_wstring_assign) {
        g_rt.fn_wstring_assign(&gw, text.c_str(), text.size());
    } else if (text.size() < 8u) {
        std::wmemcpy(gw.buf, text.c_str(), text.size() + 1u);
        gw.len = text.size();
    } else {
        return;
    }
    set_text(text_iface, &gw);
}

void set_element_bg_image(void* elem, const wchar_t* art_path, float scale_x, float scale_y) noexcept {
    if (!elem || !art_path || !g_rt.fn_image_from_wstr) {
        return;
    }
    if (!is_readable(elem, kUiElementImageSubobjOffset + sizeof(uintptr_t))) {
        return;
    }
    auto* img_subobj = reinterpret_cast<uint8_t*>(elem) + kUiElementImageSubobjOffset;
    const auto img_vtbl = *reinterpret_cast<const uintptr_t*>(img_subobj);
    if (!img_vtbl || !is_readable_addr(img_vtbl + 0x68u, sizeof(uintptr_t))) {
        return;
    }
    using SetImageFn  = void (*)(void*, const void*, uint8_t);
    using ShowImageFn = void (*)(void*, uint8_t);
    auto set_image  = *reinterpret_cast<const SetImageFn*>(img_vtbl + 0x50u);
    auto show_image = *reinterpret_cast<const ShowImageFn*>(img_vtbl + 0x68u);
    if (!set_image || !show_image) {
        return;
    }
    alignas(16) uint8_t path_buf[0x40]{};
    void* res = g_rt.fn_image_from_wstr(path_buf, art_path);
    set_image(img_subobj, res, 1u);
    void* inner = *reinterpret_cast<void* const*>(path_buf + 8u);
    if (inner && g_rt.fn_image_dtor) {
        g_rt.fn_image_dtor(inner);
    }
    show_image(img_subobj, 1u);

    if (scale_x != 1.0f || scale_y != 1.0f) {
        const auto elem_vtbl = *reinterpret_cast<const uintptr_t*>(elem);
        if (elem_vtbl && is_readable_addr(elem_vtbl + 0x98u, sizeof(uintptr_t))) {
            using GetSizeFn = const float* (*)(void*, float*);
            using SetSizeFn = void (*)(void*, const float*);
            auto get_size = *reinterpret_cast<const GetSizeFn*>(elem_vtbl + 0x80u);
            auto set_size = *reinterpret_cast<const SetSizeFn*>(elem_vtbl + 0x98u);
            if (get_size && set_size) {
                float wh_buf[2] = {0.0f, 0.0f};
                const float* wh = get_size(elem, wh_buf);
                if (wh) {
                    float scaled[2] = {wh[0] * scale_x, wh[1] * scale_y};
                    set_size(elem, scaled);
                }
            }
        }
    }
}

std::wstring build_beacon_tooltip_body(const AtlasWidgetRecord& rec) {
    const std::string& tip_src = (rec.is_active && !rec.active_tooltip.empty())
        ? rec.active_tooltip
        : rec.tooltip;
    return utf8_to_wstring_bounded(tip_src, 512);
}

std::wstring build_beacon_tooltip_title(const AtlasWidgetRecord& rec) {
    std::wstring title = utf8_to_wstring_bounded(rec.title, 128);
    if (rec.max_progress > 0) {
        if (!title.empty()) {
            title += L" ";
        }
        title += L"(" + std::to_wstring(rec.progress) + L"/" + std::to_wstring(rec.max_progress) + L")";
    }
    return title;
}

void apply_beacon_visuals_unlocked(void* tracker, const AtlasWidgetRecord& rec) {
    if (!tracker || !is_readable(tracker, kTrackerAppearProgressOffset + sizeof(float))) {
        return;
    }
    auto* b = reinterpret_cast<uint8_t*>(tracker);
    b[kTrackerUnlockedOffset] = 1u;
    b[kTrackerSelectedOffset] = rec.is_active ? 1u : 0u;
    *reinterpret_cast<uint16_t*>(b + kTrackerDisabledWordOffset) = 0u;
    *reinterpret_cast<float*>(b + kTrackerAppearProgressOffset)  = 1.0f;

    if (g_rt.fn_set_visible) {
        g_rt.fn_set_visible(tracker, 1u);
    }
    if (g_rt.fn_set_interactive) {
        g_rt.fn_set_interactive(tracker, 1u);
    }

    // Refresh uses the embedded image interface, not a pointer to a separate element.
    auto* image = b + kUiElementImageSubobjOffset;
    const auto vtbl = *reinterpret_cast<const uintptr_t*>(image);
    if (vtbl && is_readable_addr(vtbl + 0x58u, sizeof(void*))) {
        using SetSpriteFn = void (*)(void*, const void*);
        if (auto set_sprite = *reinterpret_cast<const SetSpriteFn*>(vtbl + 0x58u)) {
            set_sprite(image, b + atlas_beacon_sprite_offset(rec.is_active));
        }
    }
    g_rt.fn_opacity_scale(tracker);

    auto set_line = [&](size_t offset, const std::wstring& text) {
        if (void* line = *reinterpret_cast<void* const*>(b + offset)) {
            set_text_element_text(line, text);
            g_rt.fn_set_visible(line, !text.empty());
        }
    };
    set_line(kTrackerTooltipTextOffset, build_beacon_tooltip_title(rec));
    set_line(0x2c8u, build_beacon_tooltip_body(rec));
    set_line(0x2d0u, L""); // Stock disabled-reason text must never describe the template boss.

    void* notches = *reinterpret_cast<void* const*>(b + kTrackerNotchesOffset);
    if (notches && is_readable(notches, kNotchesCountOffset + sizeof(int32_t))) {
        const bool show_notches = rec.max_progress > 0;
        if (g_rt.fn_set_visible) {
            g_rt.fn_set_visible(notches, show_notches ? 1u : 0u);
        }
        if (show_notches) {
            auto* n = reinterpret_cast<uint8_t*>(notches);
            const int32_t clamped_max = std::clamp(rec.max_progress, 1, 100);
            *reinterpret_cast<int32_t*>(n + kNotchesCountOffset)     = clamped_max;
            *reinterpret_cast<float*>(n + kNotchesFillRatioOffset)   = compute_progress_ratio(rec.progress, clamped_max);
        }
    }
}

void hide_instance_unlocked(LiveWidgetInstance& inst) noexcept {
    if (inst.elem && g_rt.fn_set_visible) {
        g_rt.fn_set_visible(inst.elem, 0u);
    }
    if (inst.elem && g_rt.fn_set_interactive) {
        g_rt.fn_set_interactive(inst.elem, 0u);
    }
    if (inst.counter_tooltip && g_rt.fn_set_visible) {
        g_rt.fn_set_visible(inst.counter_tooltip, 0u);
    }
}

bool spawn_beacon_instance_unlocked(
    void*                     atlas_screen,
    const AtlasWidgetRecord&  rec,
    LiveWidgetInstance&       out_inst) {
    if (!atlas_screen || !g_rt.fn_tracker_ctor) {
        return false;
    }
    const auto screen_addr = reinterpret_cast<uintptr_t>(atlas_screen);
    if (!is_readable_addr(screen_addr + kAtlasScreenTrackersBeginOffset, 0x10u)) {
        return false;
    }
    const auto trackers_begin = *reinterpret_cast<const uintptr_t*>(screen_addr + kAtlasScreenTrackersBeginOffset);
    const auto trackers_end   = *reinterpret_cast<const uintptr_t*>(screen_addr + kAtlasScreenTrackersEndOffset);
    if (!trackers_begin || trackers_end <= trackers_begin) {
        return false;
    }
    const size_t count = (trackers_end - trackers_begin) / sizeof(void*);
    if (count == 0 || count > 32u || !is_readable_addr(trackers_begin, count * sizeof(void*))) {
        return false;
    }
    const size_t template_idx = count >= 2u ? 1u : 0u;
    const void* template_tracker = reinterpret_cast<void* const*>(trackers_begin)[template_idx];
    if (!template_tracker ||
        !is_readable_addr(reinterpret_cast<uintptr_t>(template_tracker) + kTrackerRowPtrOffset, sizeof(void*))) {
        return false;
    }
    const void* template_row = *reinterpret_cast<const void* const*>(
        reinterpret_cast<uintptr_t>(template_tracker) + kTrackerRowPtrOffset);
    if (!template_row || !is_readable(template_row, kPrimordialBossOptionRowSize)) {
        return false;
    }

    auto row_storage = std::make_unique<BeaconRowStorage>();
    std::memcpy(row_storage->bytes.data(), template_row, kPrimordialBossOptionRowSize);
    const int32_t boss_id = kSyntheticBossIdBase + static_cast<int32_t>(rec.widget_id);
    *reinterpret_cast<int32_t*>(row_storage->bytes.data())       = boss_id;
    *reinterpret_cast<int32_t*>(row_storage->bytes.data() + 4u)  = 0;

    void* mem = alloc_ui_object(kPrimordialTrackerAllocSize);
    if (!mem) {
        return false;
    }
    const DatRowHandle handle{row_storage->bytes.data(), nullptr};
    void* beacon = g_rt.fn_tracker_ctor(mem, &handle);
    if (!beacon) {
        return false;
    }
    *reinterpret_cast<uint64_t*>(reinterpret_cast<uint8_t*>(beacon) + kUiElementSizeFieldOffset) =
        kPrimordialTrackerAllocSize;
    add_child_to_parent(atlas_screen, beacon);

    const float pos_x = kMavenAnchorX + rec.offset_x;
    const float pos_y = kMavenAnchorY + rec.offset_y;
    if (g_rt.fn_set_pos) {
        g_rt.fn_set_pos(beacon, pos_x, pos_y);
    }

    // Copy InGameState* from template tracker if available.
    if (is_readable_addr(reinterpret_cast<uintptr_t>(template_tracker) + kTrackerGameStateOffset, sizeof(void*))) {
        void* gs = *reinterpret_cast<void* const*>(
            reinterpret_cast<uintptr_t>(template_tracker) + kTrackerGameStateOffset);
        if (gs) {
            *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(beacon) + kTrackerGameStateOffset) = gs;
        }
    }
    reinterpret_cast<uint8_t*>(beacon)[kTrackerDirtyOffset] = 1u;

    apply_beacon_visuals_unlocked(beacon, rec);

    out_inst.widget_id       = rec.widget_id;
    out_inst.kind            = NM_ATLAS_WIDGET_BEACON;
    out_inst.boss_id         = boss_id;
    out_inst.elem            = beacon;
    out_inst.counter_tooltip = nullptr;
    out_inst.row_storage     = std::move(row_storage);
    out_inst.last_progress   = rec.progress;
    out_inst.last_max        = rec.max_progress;
    out_inst.last_active     = rec.is_active;
    out_inst.last_offset_x   = rec.offset_x;
    out_inst.last_offset_y   = rec.offset_y;
    out_inst.pos_initialized = true;
    return true;
}

void set_counter_font(void* element, const uint8_t* stock) noexcept {
    const auto vtbl = *reinterpret_cast<const uintptr_t*>(element);
    if (!vtbl || !is_readable_addr(vtbl + 0x130u, sizeof(void*)) || !g_rt.fn_wstring_assign) return;
    using SetFontFn = void (*)(void*, AtlasCounterFont*);
    auto set_font = *reinterpret_cast<const SetFontFn*>(vtbl + 0x130u);
    if (!set_font || !is_readable(stock + kUiElementFontHandleOffset, sizeof(AtlasCounterFont))) return;

    alignas(16) AtlasCounterFont copy{};
    copy_atlas_counter_font(copy, *reinterpret_cast<const AtlasCounterFont*>(stock + kUiElementFontHandleOffset),
        [](void* dst, const char16_t* src, size_t len) {
            g_rt.fn_wstring_assign(dst, reinterpret_cast<const wchar_t*>(src), len);
        },
        [](uint8_t* asset) { InterlockedIncrement(reinterpret_cast<LONG*>(asset + 0x3c)); });
    set_font(element, &copy);
}

bool spawn_counter_instance_unlocked(
    void*                     atlas_screen,
    const AtlasWidgetRecord&  rec,
    LiveWidgetInstance&       out_inst) {
    if (!atlas_screen || !g_rt.fn_text_ctor || !g_rt.fn_set_pos) {
        return false;
    }
    const auto screen_addr = reinterpret_cast<uintptr_t>(atlas_screen);
    if (!is_readable_addr(screen_addr + kAtlasScreenCounterSlotOffset, sizeof(void*))) {
        return false;
    }

    void* mem = alloc_ui_object(kUiTextElementAllocSize);
    if (!mem) {
        return false;
    }
    void* counter = g_rt.fn_text_ctor(mem);
    if (!counter) {
        return false;
    }
    *reinterpret_cast<uint64_t*>(reinterpret_cast<uint8_t*>(counter) + kUiElementSizeFieldOffset) =
        kUiTextElementAllocSize;
    add_child_to_parent(atlas_screen, counter);

    // Enable background frame mode (matches AtlasScreen::ctor 0x140784EA9).
    {
        auto* frame_subobj = reinterpret_cast<uint8_t*>(counter) + kUiElementFrameSubobjOffset;
        const auto frame_vtbl = *reinterpret_cast<const uintptr_t*>(frame_subobj);
        if (frame_vtbl && is_readable_addr(frame_vtbl + 0x10u, sizeof(uintptr_t))) {
            using SetFrameFn = void (*)(void*, int32_t);
            auto set_frame = *reinterpret_cast<const SetFrameFn*>(frame_vtbl + 0x10u);
            if (set_frame) {
                set_frame(frame_subobj, 0);
            }
        }
    }

    set_element_bg_image(
        counter,
        L"Art/2DArt/UIImages/InGame/AtlasScreen/CompletedMapCounterSlot",
        kCounterSlotScaleX,
        kCounterSlotScaleY);

    const auto* stock_counter = *reinterpret_cast<const uint8_t* const*>(screen_addr + kAtlasScreenCounterSlotOffset);
    auto apply_style = [stock_counter](void* element) {
        auto& flags = *reinterpret_cast<uint32_t*>(static_cast<uint8_t*>(element) + kUiElementFlagsOffset);
        if (stock_counter && is_readable(stock_counter + kUiElementFlagsOffset, sizeof(flags))) {
            set_counter_font(element, stock_counter);
            flags = *reinterpret_cast<const uint32_t*>(stock_counter + kUiElementFlagsOffset);
        }
        flags = atlas_counter_style_flags(flags);
    };
    apply_style(counter);

    {
        auto* text_iface = reinterpret_cast<uint8_t*>(counter) + kUiTextElementTextIfaceOffset;
        const auto text_vtbl = *reinterpret_cast<const uintptr_t*>(text_iface);
        if (text_vtbl && is_readable_addr(text_vtbl + 0x18u, sizeof(uintptr_t))) {
            using SetAlignFn = void (*)(void*, uint8_t);
            auto set_align = *reinterpret_cast<const SetAlignFn*>(text_vtbl + 0x18u);
            if (set_align) {
                set_align(text_iface, 4u); // Center
            }
        }
    }

    const float pos_x = kMavenAnchorX + rec.offset_x;
    const float pos_y = kMavenAnchorY + rec.offset_y;
    g_rt.fn_set_pos(counter, pos_x, pos_y);
    if (g_rt.fn_set_visible) {
        g_rt.fn_set_visible(counter, 1u);
    }
    if (g_rt.fn_set_interactive) {
        g_rt.fn_set_interactive(counter, 1u);
    }
    set_text_element_text(counter, utf8_to_wstring_bounded(rec.text, 128));

    // Attach hover tooltip text element above the counter plaque.
    void* tip_txt = nullptr;
    void* tip_mem = alloc_ui_object(kUiTextElementAllocSize);
    if (tip_mem) {
        tip_txt = g_rt.fn_text_ctor(tip_mem);
        if (tip_txt) {
            *reinterpret_cast<uint64_t*>(reinterpret_cast<uint8_t*>(tip_txt) + kUiElementSizeFieldOffset) =
                kUiTextElementAllocSize;
            add_child_to_parent(atlas_screen, tip_txt);

            auto* tip_frame = reinterpret_cast<uint8_t*>(tip_txt) + kUiElementFrameSubobjOffset;
            const auto tip_frame_vtbl = *reinterpret_cast<const uintptr_t*>(tip_frame);
            if (tip_frame_vtbl && is_readable_addr(tip_frame_vtbl + 0x10u, sizeof(uintptr_t))) {
                using SetFrameFn = void (*)(void*, int32_t);
                auto set_frame = *reinterpret_cast<const SetFrameFn*>(tip_frame_vtbl + 0x10u);
                if (set_frame) {
                    set_frame(tip_frame, 0);
                }
            }
            auto* tip_img = reinterpret_cast<uint8_t*>(tip_txt) + kUiElementImageSubobjOffset;
            const auto tip_img_vtbl = *reinterpret_cast<const uintptr_t*>(tip_img);
            if (tip_img_vtbl && is_readable_addr(tip_img_vtbl + 0x08u, sizeof(uintptr_t))) {
                using SetBgColorFn = void (*)(void*, uint32_t);
                auto set_bg = *reinterpret_cast<const SetBgColorFn*>(tip_img_vtbl + 0x08u);
                if (set_bg) {
                    set_bg(tip_img, 0xE6000000u);
                }
            }

            apply_style(tip_txt);
            const auto t_vtbl = *reinterpret_cast<const uintptr_t*>(tip_txt);
            if (t_vtbl && is_readable_addr(t_vtbl + 0x98u, sizeof(uintptr_t))) {
                using SetSizeFn = void (*)(void*, const float*);
                if (auto set_size = *reinterpret_cast<const SetSizeFn*>(t_vtbl + 0x98u)) {
                    const float box_wh[2] = {640.0f, 96.0f};
                    set_size(tip_txt, box_wh);
                }
            }
            g_rt.fn_set_pos(tip_txt, pos_x, pos_y - 96.0f);
            set_text_element_text(tip_txt, utf8_to_wstring_bounded(rec.tooltip, 512));
            if (g_rt.fn_set_visible) {
                g_rt.fn_set_visible(tip_txt, 0u);
            }
        }
    }

    out_inst.widget_id       = rec.widget_id;
    out_inst.kind            = NM_ATLAS_WIDGET_COUNTER;
    out_inst.boss_id         = 0;
    out_inst.elem            = counter;
    out_inst.counter_tooltip = tip_txt;
    out_inst.last_text       = rec.text;
    out_inst.last_tooltip    = rec.tooltip;
    out_inst.last_offset_x   = rec.offset_x;
    out_inst.last_offset_y   = rec.offset_y;
    out_inst.pos_initialized = true;
    return true;
}

void sync_widgets_for_screen_impl(void* atlas_screen) {
    if (!atlas_screen) {
        return;
    }
    const uint64_t current_gen = atlas_widget_registry_generation();
    const std::vector<AtlasWidgetRecord> desired = atlas_widget_registry_snapshot();

    if (atlas_screen != g_rt.atlas_screen) {
        g_rt.instances.clear();
        g_rt.retired_rows.clear();
        g_rt.atlas_screen      = atlas_screen;
        g_rt.synced_generation = 0;
    }

    const bool need_sync = (g_rt.synced_generation != current_gen);
    if (need_sync) {
        // Hide and drop any instances no longer in the desired set, or whose kind changed.
        std::unordered_map<uint32_t, const AtlasWidgetRecord*> desired_map;
        desired_map.reserve(desired.size());
        for (const auto& rec : desired) {
            desired_map.emplace(rec.widget_id, &rec);
        }

        for (auto it = g_rt.instances.begin(); it != g_rt.instances.end();) {
            auto found = desired_map.find(it->first);
            if (found == desired_map.end() || found->second->kind != it->second.kind) {
                hide_instance_unlocked(it->second);
                if (it->second.row_storage) {
                    g_rt.retired_rows.push_back(std::move(it->second.row_storage));
                }
                it = g_rt.instances.erase(it);
            } else {
                ++it;
            }
        }

        bool all_materialized = true;
        for (const auto& rec : desired) {
            auto it = g_rt.instances.find(rec.widget_id);
            if (it == g_rt.instances.end()) {
                LiveWidgetInstance inst{};
                bool ok = (rec.kind == NM_ATLAS_WIDGET_COUNTER)
                    ? spawn_counter_instance_unlocked(atlas_screen, rec, inst)
                    : spawn_beacon_instance_unlocked(atlas_screen, rec, inst);
                if (ok) {
                    g_rt.instances.emplace(rec.widget_id, std::move(inst));
                } else {
                    all_materialized = false;
                }
            } else {
                LiveWidgetInstance& inst = it->second;
                const float pos_x = kMavenAnchorX + rec.offset_x;
                const float pos_y = kMavenAnchorY + rec.offset_y;
                if (!inst.pos_initialized || inst.last_offset_x != rec.offset_x || inst.last_offset_y != rec.offset_y) {
                    if (g_rt.fn_set_pos && inst.elem) {
                        g_rt.fn_set_pos(inst.elem, pos_x, pos_y);
                    }
                    if (g_rt.fn_set_pos && inst.counter_tooltip) {
                        g_rt.fn_set_pos(inst.counter_tooltip, pos_x, pos_y - 96.0f);
                    }
                    inst.last_offset_x   = rec.offset_x;
                    inst.last_offset_y   = rec.offset_y;
                    inst.pos_initialized = true;
                }
                if (inst.kind == NM_ATLAS_WIDGET_BEACON) {
                    apply_beacon_visuals_unlocked(inst.elem, rec);
                    inst.last_progress = rec.progress;
                    inst.last_max      = rec.max_progress;
                    inst.last_active   = rec.is_active;
                } else {
                    if (inst.last_text != rec.text) {
                        set_text_element_text(inst.elem, utf8_to_wstring_bounded(rec.text, 128));
                        inst.last_text = rec.text;
                    }
                    if (inst.counter_tooltip && inst.last_tooltip != rec.tooltip) {
                        set_text_element_text(inst.counter_tooltip, utf8_to_wstring_bounded(rec.tooltip, 512));
                        inst.last_tooltip = rec.tooltip;
                    }
                }
            }
        }

        // Only latch synced_generation if every registered widget materialized (never drop widgets permanently).
        if (all_materialized) {
            g_rt.synced_generation = current_gen;
        }
    }

    // Per-frame maintenance: sync InGameState* onto beacons and toggle counter hover tooltips.
    const auto screen_addr = reinterpret_cast<uintptr_t>(atlas_screen);
    void* stock_gs = nullptr;
    if (is_readable_addr(screen_addr + kAtlasScreenTrackersBeginOffset, 0x10u)) {
        const auto begin = *reinterpret_cast<const uintptr_t*>(screen_addr + kAtlasScreenTrackersBeginOffset);
        const auto end   = *reinterpret_cast<const uintptr_t*>(screen_addr + kAtlasScreenTrackersEndOffset);
        if (begin && end > begin && is_readable_addr(begin, sizeof(void*))) {
            const void* stock0 = *reinterpret_cast<void* const*>(begin);
            if (stock0 && is_readable_addr(reinterpret_cast<uintptr_t>(stock0) + kTrackerGameStateOffset, sizeof(void*))) {
                stock_gs = *reinterpret_cast<void* const*>(reinterpret_cast<uintptr_t>(stock0) + kTrackerGameStateOffset);
            }
        }
    }

    for (auto& [wid, inst] : g_rt.instances) {
        if (inst.kind == NM_ATLAS_WIDGET_BEACON && inst.elem && stock_gs) {
            auto* b = reinterpret_cast<uint8_t*>(inst.elem);
            if (is_readable(b + kTrackerGameStateOffset, sizeof(void*)) &&
                *reinterpret_cast<void* const*>(b + kTrackerGameStateOffset) == nullptr) {
                *reinterpret_cast<void**>(b + kTrackerGameStateOffset) = stock_gs;
                b[kTrackerDirtyOffset] = 1u;
            }
        } else if (inst.kind == NM_ATLAS_WIDGET_COUNTER && inst.elem && inst.counter_tooltip && g_rt.fn_set_visible) {
            if (is_readable_addr(reinterpret_cast<uintptr_t>(inst.elem) + kUiElementManagerOffset, sizeof(void*))) {
                void* ui_mgr = *reinterpret_cast<void* const*>(
                    reinterpret_cast<const uint8_t*>(inst.elem) + kUiElementManagerOffset);
                void* hovered_ctrl = (ui_mgr && is_readable_addr(reinterpret_cast<uintptr_t>(ui_mgr) + kUiManagerHoveredOffset, sizeof(void*)))
                    ? *reinterpret_cast<void* const*>(reinterpret_cast<const uint8_t*>(ui_mgr) + kUiManagerHoveredOffset)
                    : nullptr;
                const bool hovered = (hovered_ctrl == inst.elem) && !inst.last_tooltip.empty();
                g_rt.fn_set_visible(inst.counter_tooltip, hovered ? 1u : 0u);
            }
        }
    }
}

int64_t NM_CALL sync_widgets_guarded_cb(void* ctx) {
    try {
        sync_widgets_for_screen_impl(ctx);
    } catch (...) {
    }
    return 0;
}

bool find_custom_beacon_widget_id(const void* tracker, uint32_t& out_widget_id) noexcept {
    if (!tracker) {
        return false;
    }
    for (const auto& [wid, inst] : g_rt.instances) {
        if (inst.kind == NM_ATLAS_WIDGET_BEACON && inst.elem == tracker) {
            out_widget_id = wid;
            return true;
        }
    }
    // During construction the tracker may not have been inserted into instances yet.
    int32_t boss_id = 0;
    guarded_access([&] {
        const auto* slot = static_cast<const uint8_t*>(tracker) + kTrackerRowPtrOffset;
        if (!is_readable(slot, sizeof(void*))) return;
        const auto* row = *reinterpret_cast<const int32_t* const*>(slot);
        if (is_readable(row, sizeof(*row))) boss_id = *row;
    });
    if (boss_id <= kSyntheticBossIdBase) return false;
    out_widget_id = static_cast<uint32_t>(boss_id - kSyntheticBossIdBase);
    return true;
}

struct BeaconApplyCtx {
    void*             tracker;
    AtlasWidgetRecord rec;
};

int64_t NM_CALL apply_beacon_guarded_cb(void* ctx) {
    try {
        auto* c = reinterpret_cast<BeaconApplyCtx*>(ctx);
        apply_beacon_visuals_unlocked(c->tracker, c->rec);
    } catch (...) {
    }
    return 0;
}

void* detour_atlas_screen_ctor(void* self) {
    ActiveCallGuard guard;
    auto orig = g_rt.orig_atlas_ctor.load();
    void* result = orig ? orig(self) : self;
    // Always reset cached live UI pointers on new AtlasScreen construction (prevents heap-reuse UAF).
    {
        g_rt.instances.clear();
        g_rt.retired_rows.clear();
        g_rt.atlas_screen      = result;
        g_rt.synced_generation = 0;
    }
    int64_t dummy = 0;
    nm_exception_info_t exc{};
    (void)invoke_guarded(&sync_widgets_guarded_cb, result, &dummy, &exc);
    return result;
}

void detour_atlas_screen_update(void* self, void* arg2, float dt, void* arg4) {
    ActiveCallGuard guard;
    if (auto orig = g_rt.orig_atlas_update.load()) {
        orig(self, arg2, dt, arg4);
    }
    int64_t dummy = 0;
    nm_exception_info_t exc{};
    (void)invoke_guarded(&sync_widgets_guarded_cb, self, &dummy, &exc);
}

void detour_tracker_refresh(void* self) {
    ActiveCallGuard guard;
    uint32_t wid = 0;
    if (find_custom_beacon_widget_id(self, wid)) {
        BeaconApplyCtx ctx{};
        ctx.tracker = self;
        if (find_widget_record_copy(wid, ctx.rec)) {
            int64_t dummy = 0;
            nm_exception_info_t exc{};
            (void)invoke_guarded(&apply_beacon_guarded_cb, &ctx, &dummy, &exc);
        }
        return;
    }
    if (auto orig = g_rt.orig_tracker_refresh.load()) {
        orig(self);
    }
}

void detour_tracker_update_progress(void* self) {
    ActiveCallGuard guard;
    uint32_t wid = 0;
    if (find_custom_beacon_widget_id(self, wid)) {
        BeaconApplyCtx ctx{};
        ctx.tracker = self;
        if (find_widget_record_copy(wid, ctx.rec)) {
            int64_t dummy = 0;
            nm_exception_info_t exc{};
            (void)invoke_guarded(&apply_beacon_guarded_cb, &ctx, &dummy, &exc);
        }
        return;
    }
    if (auto orig = g_rt.orig_tracker_progress.load()) {
        orig(self);
    }
}

// MSVC x64 RVO ABI: hidden return-slot pointer is passed in RCX (`out_pair`) and MUST be returned in RAX.
void* detour_get_primordial_tooltip(void* out_pair, int32_t boss_id) {
    ActiveCallGuard guard;
    if (boss_id > kSyntheticBossIdBase && out_pair) {
        auto* pair = reinterpret_cast<GameWString*>(out_pair);
        std::memset(pair, 0, sizeof(GameWString) * 2u);
        pair[0].cap = 7u;
        pair[1].cap = 7u;
        if (g_rt.fn_wstring_assign) {
            try {
                const uint32_t wid = static_cast<uint32_t>(boss_id - kSyntheticBossIdBase);
                AtlasWidgetRecord rec{};
                if (find_widget_record_copy(wid, rec)) {
                    const std::wstring title = build_beacon_tooltip_title(rec);
                    const std::wstring body  = build_beacon_tooltip_body(rec);
                    g_rt.fn_wstring_assign(&pair[0], title.c_str(), title.size());
                    g_rt.fn_wstring_assign(&pair[1], body.c_str(), body.size());
                }
            } catch (...) {
            }
        }
        return out_pair;
    }
    auto orig = g_rt.orig_get_tooltip.load();
    return orig ? orig(out_pair, boss_id) : out_pair;
}

void detour_tracker_on_click(void* self) {
    ActiveCallGuard guard;
    uint32_t wid = 0;
    if (find_custom_beacon_widget_id(self, wid)) {
        (void)atlas_widget_dispatch_click(wid);
        return;
    }
    if (auto orig = g_rt.orig_tracker_on_click.load()) {
        orig(self);
    }
}

void drain_and_reset_widgets() noexcept {
    // Shutdown can race a callback waiting on the host. Let the last detour finish cleanup in that case.
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(500);
    while (g_rt.active_calls.load(std::memory_order_acquire) != 0u &&
           std::chrono::steady_clock::now() < deadline) {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    g_rt.reset_pending.store(true, std::memory_order_release);
    finish_widget_reset();
}

void finish_widget_reset() noexcept {
    std::lock_guard<std::mutex> lock(g_rt.install_mu);
    if (!g_rt.reset_pending.load(std::memory_order_acquire) ||
        g_rt.active_calls.load(std::memory_order_acquire) != 0u) return;

    g_rt.orig_atlas_ctor.reset();
    g_rt.orig_atlas_update.reset();
    g_rt.orig_tracker_refresh.reset();
    g_rt.orig_tracker_progress.reset();
    g_rt.orig_get_tooltip.reset();
    g_rt.orig_tracker_on_click.reset();

    for (auto& [wid, inst] : g_rt.instances) {
        if (inst.row_storage) {
            g_rt.retired_rows.push_back(std::move(inst.row_storage));
        }
    }
    g_rt.instances.clear();
    g_rt.atlas_screen      = nullptr;
    g_rt.synced_generation = 0;
    g_rt.removing = false;
    g_rt.reset_pending.store(false, std::memory_order_release);
}

bool locate_text_section(uintptr_t module_base, const uint8_t*& out_code, size_t& out_size) noexcept {
    if (!module_base) {
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(module_base);
    if (!is_readable_addr(module_base, sizeof(IMAGE_DOS_HEADER)) || dos->e_magic != IMAGE_DOS_SIGNATURE) {
        return false;
    }
    if (dos->e_lfanew <= 0 || dos->e_lfanew > 0x4000) {
        return false;
    }
    const auto nt_addr = module_base + static_cast<uintptr_t>(dos->e_lfanew);
    if (!is_readable_addr(nt_addr, sizeof(IMAGE_NT_HEADERS64))) {
        return false;
    }
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(nt_addr);
    const uint16_t num_sections = nt->FileHeader.NumberOfSections;
    if (nt->Signature != IMAGE_NT_SIGNATURE || num_sections == 0 || num_sections > 128u ||
        nt->FileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER64) ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC ||
        nt->OptionalHeader.SizeOfHeaders > nt->OptionalHeader.SizeOfImage) {
        return false;
    }
    const auto* sections = IMAGE_FIRST_SECTION(nt);
    const size_t table_size = static_cast<size_t>(num_sections) * sizeof(IMAGE_SECTION_HEADER);
    if (reinterpret_cast<uintptr_t>(sections) - module_base + table_size > nt->OptionalHeader.SizeOfHeaders ||
        !is_readable(sections, table_size)) {
        return false;
    }
    for (uint16_t i = 0; i < num_sections; ++i) {
        if (std::memcmp(sections[i].Name, ".text\0\0\0", 8) == 0) {
            const size_t size = sections[i].Misc.VirtualSize != 0
                ? static_cast<size_t>(sections[i].Misc.VirtualSize)
                : static_cast<size_t>(sections[i].SizeOfRawData);
            const uintptr_t va = module_base + static_cast<uintptr_t>(sections[i].VirtualAddress);
            const uint64_t image_size = nt->OptionalHeader.SizeOfImage;
            const uint64_t sec_end =
                static_cast<uint64_t>(sections[i].VirtualAddress) + static_cast<uint64_t>(size);
            if (size == 0 || va < module_base || va + size < va || sec_end > image_size ||
                sections[i].VirtualAddress < nt->OptionalHeader.SizeOfHeaders || !is_readable_addr(va, size)) {
                return false;
            }
            out_code = reinterpret_cast<const uint8_t*>(va);
            out_size = size;
            return true;
        }
    }
    return false;
}

#endif // defined(_WIN32)

} // namespace

// ---------------------------------------------------------------------------
// Public portable helpers & registry API
// ---------------------------------------------------------------------------

bool find_atlas_widgets_patch_locations(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasWidgetsPatchLocations& out) noexcept {
    out = {};
    if (!code || code_size == 0) {
        return false;
    }

    // 1. Unique entry-point patterns across the entire .text section (fail-closed).
    if (find_unique_in_range(code, 0, code_size, kAtlasScreenCtorPat, out.atlas_screen_ctor_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kAtlasScreenUpdatePat, out.atlas_screen_update_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerCtorPat, out.tracker_ctor_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerRefreshPat, out.tracker_refresh_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerUpdateProgressPat, out.tracker_update_progress_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerUpdateTooltipPat, out.tracker_update_tooltip_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kGetPrimordialTooltipPat, out.get_primordial_tooltip_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerOnClickPat, out.tracker_onclick_offset) != 1u ||
        find_unique_in_range(code, 0, code_size, kTrackerUpdateOpacityScalePat, out.tracker_update_opacity_scale_offset) != 1u) {
        return false;
    }

    // 2. Bounded internal anchors inside AtlasScreen::ctor.
    const size_t ctor_end = std::min(code_size, out.atlas_screen_ctor_offset + 0x2200u);
    size_t alloc_anchor = 0;
    size_t img_anchor   = 0;
    size_t pos_anchor   = 0;
    if (find_unique_in_range(code, out.atlas_screen_ctor_offset, ctor_end, kCounterAllocAnchorPat, alloc_anchor) != 1u ||
        find_unique_in_range(code, out.atlas_screen_ctor_offset, ctor_end, kCounterImageAnchorPat, img_anchor) != 1u ||
        find_unique_in_range(code, out.atlas_screen_ctor_offset, ctor_end, kCounterPosTooltipAnchorPat, pos_anchor) != 1u) {
        return false;
    }

    // 3. Bounded internal anchors inside UpdateProgress, Refresh, and GetPrimordialTooltip.
    const size_t prog_end = std::min(code_size, out.tracker_update_progress_offset + 0x260u);
    const size_t ref_end  = std::min(code_size, out.tracker_refresh_offset + 0x160u);
    const size_t tip_end  = std::min(code_size, out.get_primordial_tooltip_offset + 0x100u);
    size_t vis_anchor = 0;
    size_t int_anchor = 0;
    size_t str_anchor = 0;
    if (find_unique_in_range(code, out.tracker_update_progress_offset, prog_end, kSetVisibleAnchorPat, vis_anchor) != 1u ||
        find_unique_in_range(code, out.tracker_refresh_offset, ref_end, kSetInteractiveAnchorPat, int_anchor) != 1u ||
        find_unique_in_range(code, out.get_primordial_tooltip_offset, tip_end, kWstringAssignAnchorPat, str_anchor) != 1u) {
        return false;
    }

    // 4. Decode all relative call targets (fail-closed if any opcode != 0xE8 or target out of .text).
    if (!decode_call_rel32(code, code_size, alloc_anchor + 0u,  out.ui_allocator_get_offset) ||
        !decode_call_rel32(code, code_size, alloc_anchor + 13u, out.ui_allocator_alloc_slot_offset) ||
        !decode_call_rel32(code, code_size, alloc_anchor + 34u, out.ui_text_element_ctor_offset) ||
        !decode_call_rel32(code, code_size, alloc_anchor + 68u, out.ui_element_add_child_offset) ||
        !decode_call_rel32(code, code_size, img_anchor + 30u,   out.ui_image_path_from_wstr_offset) ||
        !decode_call_rel32(code, code_size, img_anchor + 74u,   out.ui_image_path_dtor_offset) ||
        !decode_call_rel32(code, code_size, pos_anchor + 14u,   out.ui_element_set_position_offset) ||
        !decode_call_rel32(code, code_size, pos_anchor + 56u,   out.ui_element_ctor_offset) ||
        !decode_call_rel32(code, code_size, vis_anchor + 5u,    out.ui_element_set_visible_offset) ||
        !decode_call_rel32(code, code_size, int_anchor + 3u,    out.ui_element_set_interactive_offset) ||
        !decode_call_rel32(code, code_size, str_anchor + 13u,   out.game_wstring_assign_offset)) {
        return false;
    }

    return true;
}

std::u16string utf8_to_u16_bounded(const std::string& utf8, size_t max_code_units) {
    std::u16string out;
    if (max_code_units == 0 || utf8.empty()) {
        return out;
    }
    out.reserve(std::min(utf8.size(), max_code_units));
    const size_t n = utf8.size();
    size_t i = 0;
    while (i < n && out.size() < max_code_units) {
        const uint8_t c0 = static_cast<uint8_t>(utf8[i]);
        uint32_t cp = 0xFFFDu;
        size_t adv = 1;
        if (c0 < 0x80u) {
            cp = c0;
        } else if ((c0 & 0xE0u) == 0xC0u && i + 1 < n) {
            const uint8_t c1 = static_cast<uint8_t>(utf8[i + 1]);
            if ((c1 & 0xC0u) == 0x80u) {
                const uint32_t v = ((c0 & 0x1Fu) << 6) | (c1 & 0x3Fu);
                if (v >= 0x80u) {
                    cp = v;
                    adv = 2;
                }
            }
        } else if ((c0 & 0xF0u) == 0xE0u && i + 2 < n) {
            const uint8_t c1 = static_cast<uint8_t>(utf8[i + 1]);
            const uint8_t c2 = static_cast<uint8_t>(utf8[i + 2]);
            if ((c1 & 0xC0u) == 0x80u && (c2 & 0xC0u) == 0x80u) {
                const uint32_t v = ((c0 & 0x0Fu) << 12) | ((c1 & 0x3Fu) << 6) | (c2 & 0x3Fu);
                if (v >= 0x800u && (v < 0xD800u || v > 0xDFFFu)) {
                    cp = v;
                    adv = 3;
                }
            }
        } else if ((c0 & 0xF8u) == 0xF0u && i + 3 < n) {
            const uint8_t c1 = static_cast<uint8_t>(utf8[i + 1]);
            const uint8_t c2 = static_cast<uint8_t>(utf8[i + 2]);
            const uint8_t c3 = static_cast<uint8_t>(utf8[i + 3]);
            if ((c1 & 0xC0u) == 0x80u && (c2 & 0xC0u) == 0x80u && (c3 & 0xC0u) == 0x80u) {
                const uint32_t v = ((c0 & 0x07u) << 18) | ((c1 & 0x3Fu) << 12) | ((c2 & 0x3Fu) << 6) | (c3 & 0x3Fu);
                if (v >= 0x10000u && v <= 0x10FFFFu) {
                    cp = v;
                    adv = 4;
                }
            }
        }
        i += adv;

        if (cp <= 0xFFFFu) {
            out.push_back(static_cast<char16_t>(cp));
        } else {
            if (out.size() + 2u > max_code_units) {
                break; // Never emit a split surrogate pair at the truncation boundary.
            }
            const uint32_t u = cp - 0x10000u;
            out.push_back(static_cast<char16_t>(0xD800u + (u >> 10)));
            out.push_back(static_cast<char16_t>(0xDC00u + (u & 0x3FFu)));
        }
    }
    return out;
}

nm_status_t atlas_widget_register(const nm_atlas_widget_desc_t* desc, uint32_t* out_widget_id) noexcept {
    if (!validate_desc(desc) || !out_widget_id) {
        return NM_ERR_INVALID_ARG;
    }
    try {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        if (g_registry.size() >= kMaxRegisteredAtlasWidgets) {
            return NM_ERR_QUEUE_FULL;
        }
        // Widget ids map onto synthetic int32 boss ids (kSyntheticBossIdBase + id), so keep them in
        // [1, kMaxWidgetId] and skip ids still held by a live registration after wrap-around.
        constexpr uint32_t kMaxWidgetId = 1000000u;
        AtlasWidgetRecord rec{};
        for (;;) {
            if (g_next_widget_id == 0 || g_next_widget_id > kMaxWidgetId) {
                g_next_widget_id = 1;
            }
            const uint32_t candidate = g_next_widget_id++;
            const bool in_use = std::any_of(
                g_registry.begin(),
                g_registry.end(),
                [candidate](const AtlasWidgetRecord& r) { return r.widget_id == candidate; });
            if (!in_use) {
                rec.widget_id = candidate;
                break;
            }
        }
        apply_desc(rec, *desc);
        const uint32_t id = rec.widget_id;
        g_registry.push_back(std::move(rec));
        ++g_registry_gen;
        *out_widget_id = id;
        return NM_OK;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t atlas_widget_update(uint32_t widget_id, const nm_atlas_widget_desc_t* desc) noexcept {
    if (widget_id == 0 || !validate_desc(desc)) {
        return NM_ERR_INVALID_ARG;
    }
    try {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        for (auto& rec : g_registry) {
            if (rec.widget_id == widget_id) {
                apply_desc(rec, *desc);
                ++g_registry_gen;
                return NM_OK;
            }
        }
        return NM_ERR_NOT_FOUND;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

nm_status_t atlas_widget_unregister(uint32_t widget_id) noexcept {
    if (widget_id == 0) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    for (auto it = g_registry.begin(); it != g_registry.end(); ++it) {
        if (it->widget_id == widget_id) {
            g_registry.erase(it);
            ++g_registry_gen;
            return NM_OK;
        }
    }
    return NM_ERR_NOT_FOUND;
}

void atlas_widget_clear_all() noexcept {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    if (!g_registry.empty()) {
        g_registry.clear();
        ++g_registry_gen;
    }
}

void atlas_widget_set_click_callback(nm_atlas_widget_click_fn callback, void* user_data) noexcept {
    std::lock_guard<std::mutex> lock(g_click_cb_mutex);
    g_click_callback  = callback;
    g_click_user_data = user_data;
}

size_t atlas_widget_registry_count() noexcept {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    return g_registry.size();
}

uint64_t atlas_widget_registry_generation() noexcept {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    return g_registry_gen;
}

std::vector<AtlasWidgetRecord> atlas_widget_registry_snapshot() {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    return g_registry;
}

bool atlas_widget_dispatch_click(uint32_t widget_id) noexcept {
    if (widget_id == 0) {
        return false;
    }
    {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        const bool exists = std::any_of(
            g_registry.begin(),
            g_registry.end(),
            [widget_id](const AtlasWidgetRecord& r) { return r.widget_id == widget_id && r.kind == NM_ATLAS_WIDGET_BEACON; });
        if (!exists) {
            return false;
        }
    }
    nm_atlas_widget_click_fn cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_click_cb_mutex);
        cb = g_click_callback;
        ud = g_click_user_data;
    }
    if (!cb) {
        return false;
    }
    cb(widget_id, ud);
    return true;
}

bool atlas_widgets_is_ready() noexcept {
    return g_installed.load(std::memory_order_acquire);
}

bool install_atlas_widgets_patch(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
    if (build_id != NM_BUILD_3_29_3D_328228) {
        return false;
    }
#if !defined(_WIN32)
    (void)image_base;
    (void)hooks;
    return false;
#else
    if (g_installing.exchange(true, std::memory_order_acq_rel)) return false;
    struct InstallingGuard {
        ~InstallingGuard() { g_installing.store(false, std::memory_order_release); }
    } installing_guard;
    if (g_installed.load(std::memory_order_acquire)) {
        return true;
    }

    const uint8_t* code = nullptr;
    size_t code_size = 0;
    bool located = false;
    if (!guarded_access([&] { located = locate_text_section(static_cast<uintptr_t>(image_base), code, code_size); }) ||
        !located) {
        logger_logf("WARN", "atlas_widgets_patch: failed to locate .text section (fail-closed)");
        return false;
    }

    AtlasWidgetsPatchLocations loc{};
    bool matched = false;
    if (!guarded_access([&] { matched = find_atlas_widgets_patch_locations(code, code_size, loc); }) || !matched) {
        logger_logf("WARN", "atlas_widgets_patch: one or more 3.29.3d signatures missing/ambiguous (fail-closed)");
        return false;
    }

    const auto addr = [code](size_t off) -> void* {
        return const_cast<uint8_t*>(code + off);
    };

    {
        std::lock_guard<std::mutex> lock(g_rt.install_mu);
        if (g_installed.load(std::memory_order_relaxed)) {
            return true;
        }
        if (g_rt.removing || g_rt.reset_pending.load(std::memory_order_acquire)) return false;
        g_rt.fn_opacity_scale   = reinterpret_cast<TrackerRefreshFn>(addr(loc.tracker_update_opacity_scale_offset));
        g_rt.fn_tracker_ctor    = reinterpret_cast<TrackerCtorFn>(addr(loc.tracker_ctor_offset));
        g_rt.fn_alloc_get       = reinterpret_cast<UiAllocatorGetFn>(addr(loc.ui_allocator_get_offset));
        g_rt.fn_alloc_slot      = reinterpret_cast<UiAllocatorAllocSlotFn>(addr(loc.ui_allocator_alloc_slot_offset));
        g_rt.fn_text_ctor       = reinterpret_cast<UiTextElementCtorFn>(addr(loc.ui_text_element_ctor_offset));
        g_rt.fn_add_child       = reinterpret_cast<UiElementAddChildFn>(addr(loc.ui_element_add_child_offset));
        g_rt.fn_set_pos         = reinterpret_cast<UiElementSetPositionFn>(addr(loc.ui_element_set_position_offset));
        g_rt.fn_set_visible     = reinterpret_cast<UiElementSetVisibleFn>(addr(loc.ui_element_set_visible_offset));
        g_rt.fn_set_interactive = reinterpret_cast<UiElementSetInteractiveFn>(addr(loc.ui_element_set_interactive_offset));
        g_rt.fn_image_from_wstr = reinterpret_cast<UiImagePathFromWstrFn>(addr(loc.ui_image_path_from_wstr_offset));
        g_rt.fn_image_dtor      = reinterpret_cast<UiImagePathDtorFn>(addr(loc.ui_image_path_dtor_offset));
        g_rt.fn_wstring_assign  = reinterpret_cast<GameWstringAssignFn>(addr(loc.game_wstring_assign_offset));
    }

    // Install hooks WITHOUT holding g_rt.install_mu (avoids lock-order inversion with HookEngine).
    nm_hook_handle_t h_ctor    = NM_HOOK_INVALID;
    nm_hook_handle_t h_update  = NM_HOOK_INVALID;
    nm_hook_handle_t h_refresh = NM_HOOK_INVALID;
    nm_hook_handle_t h_prog    = NM_HOOK_INVALID;
    nm_hook_handle_t h_tooltip = NM_HOOK_INVALID;
    nm_hook_handle_t h_onclick = NM_HOOK_INVALID;

    auto rollback = [&]() noexcept {
        auto rm = [&](nm_hook_handle_t& h) noexcept {
            if (h != NM_HOOK_INVALID) {
                hooks.remove(h);
                h = NM_HOOK_INVALID;
            }
        };
        rm(h_onclick);
        rm(h_tooltip);
        rm(h_prog);
        rm(h_refresh);
        rm(h_update);
        rm(h_ctor);
        drain_and_reset_widgets();
    };

    auto install_one = [&](size_t off, void* detour, nm_hook_handle_t& h_out, auto& orig_slot, const char* name) -> bool {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        if (hooks.install_inline(reinterpret_cast<uint64_t>(addr(off)), nullptr, detour, orig_slot.slot(), &h) != NM_OK) {
            logger_logf("WARN", "atlas_widgets_patch: HookEngine::install_inline failed for %s", name);
            return false;
        }
        h_out = h;
        return true;
    };

    if (!install_one(loc.atlas_screen_ctor_offset, reinterpret_cast<void*>(&detour_atlas_screen_ctor), h_ctor, g_rt.orig_atlas_ctor, "AtlasScreen::ctor") ||
        !install_one(loc.atlas_screen_update_offset, reinterpret_cast<void*>(&detour_atlas_screen_update), h_update, g_rt.orig_atlas_update, "AtlasScreen::Update") ||
        !install_one(loc.tracker_refresh_offset, reinterpret_cast<void*>(&detour_tracker_refresh), h_refresh, g_rt.orig_tracker_refresh, "PrimordialBossTracker::Refresh") ||
        !install_one(loc.tracker_update_progress_offset, reinterpret_cast<void*>(&detour_tracker_update_progress), h_prog, g_rt.orig_tracker_progress, "PrimordialBossTracker::UpdateProgress") ||
        !install_one(loc.get_primordial_tooltip_offset, reinterpret_cast<void*>(&detour_get_primordial_tooltip), h_tooltip, g_rt.orig_get_tooltip, "GetPrimordialTooltip") ||
        !install_one(loc.tracker_onclick_offset, reinterpret_cast<void*>(&detour_tracker_on_click), h_onclick, g_rt.orig_tracker_on_click, "PrimordialBossTracker::OnClick")) {
        rollback();
        return false;
    }

    {
        std::lock_guard<std::mutex> lock(g_rt.install_mu);
        g_rt.handle_atlas_ctor       = h_ctor;
        g_rt.handle_atlas_update     = h_update;
        g_rt.handle_tracker_refresh  = h_refresh;
        g_rt.handle_tracker_progress = h_prog;
        g_rt.handle_get_tooltip      = h_tooltip;
        g_rt.handle_tracker_on_click = h_onclick;
        g_installed.store(true, std::memory_order_release);
    }

    logger_logf("INFO", "atlas_widgets_patch: installed 6 Central Atlas Widget hooks on 3.29.3d");
    return true;
#endif
}

void uninstall_atlas_widgets_patch(HookEngine* hooks) noexcept {
#if !defined(_WIN32)
    (void)hooks;
    g_installed.store(false, std::memory_order_release);
#else
    nm_hook_handle_t h_ctor    = NM_HOOK_INVALID;
    nm_hook_handle_t h_update  = NM_HOOK_INVALID;
    nm_hook_handle_t h_refresh = NM_HOOK_INVALID;
    nm_hook_handle_t h_prog    = NM_HOOK_INVALID;
    nm_hook_handle_t h_tooltip = NM_HOOK_INVALID;
    nm_hook_handle_t h_onclick = NM_HOOK_INVALID;

    {
        std::lock_guard<std::mutex> lock(g_rt.install_mu);
        if (!g_installed.exchange(false, std::memory_order_acq_rel)) {
            return;
        }
        g_rt.removing = true;
        h_ctor    = g_rt.handle_atlas_ctor;       g_rt.handle_atlas_ctor       = NM_HOOK_INVALID;
        h_update  = g_rt.handle_atlas_update;     g_rt.handle_atlas_update     = NM_HOOK_INVALID;
        h_refresh = g_rt.handle_tracker_refresh;  g_rt.handle_tracker_refresh  = NM_HOOK_INVALID;
        h_prog    = g_rt.handle_tracker_progress; g_rt.handle_tracker_progress = NM_HOOK_INVALID;
        h_tooltip = g_rt.handle_get_tooltip;      g_rt.handle_get_tooltip      = NM_HOOK_INVALID;
        h_onclick = g_rt.handle_tracker_on_click; g_rt.handle_tracker_on_click = NM_HOOK_INVALID;
    }

    // Remove hooks WITHOUT holding g_rt.install_mu.
    if (hooks) {
        auto rm = [hooks](nm_hook_handle_t h) noexcept {
            if (h != NM_HOOK_INVALID) {
                hooks->remove(h);
            }
        };
        rm(h_onclick);
        rm(h_tooltip);
        rm(h_prog);
        rm(h_refresh);
        rm(h_update);
        rm(h_ctor);
    }

    drain_and_reset_widgets();
#endif
}

} // namespace nativemods
