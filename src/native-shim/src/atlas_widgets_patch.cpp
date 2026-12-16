#include "atlas_widgets_patch.hpp"

#include "hook_engine.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <mutex>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#include <windows.h>
#endif

namespace nativemods {

namespace {

struct BytePattern {
    const uint8_t* bytes;
    const uint8_t* mask;
    size_t         len;
};

size_t find_unique_in_range(
    const uint8_t*     buf,
    size_t             start,
    size_t             end,
    const BytePattern& pat,
    size_t&            out_offset) noexcept {
    if (!buf || pat.len == 0 || start >= end || (end - start) < pat.len) {
        return 0;
    }
    const size_t limit = end - pat.len;
    size_t count = 0;
    size_t found = 0;
    for (size_t i = start; i <= limit; ++i) {
        bool match = true;
        for (size_t j = 0; j < pat.len; ++j) {
            if (pat.mask[j] != 0 && buf[i + j] != pat.bytes[j]) {
                match = false;
                break;
            }
        }
        if (match) {
            found = i;
            ++count;
            if (count > 1) {
                return count;
            }
        }
    }
    if (count == 1) {
        out_offset = found;
    }
    return count;
}

bool decode_rel32_call(
    const uint8_t* code,
    size_t         code_size,
    size_t         call_off,
    size_t&        out_target) noexcept {
    if (!code || call_off + 5 > code_size || code[call_off] != 0xE8) {
        return false;
    }
    int32_t rel = 0;
    std::memcpy(&rel, code + call_off + 1, sizeof(rel));
    const int64_t dst = static_cast<int64_t>(call_off + 5) + static_cast<int64_t>(rel);
    if (dst < 0 || static_cast<uint64_t>(dst) >= static_cast<uint64_t>(code_size)) {
        return false;
    }
    out_target = static_cast<size_t>(dst);
    return true;
}

// 1. AtlasScreen::ctor (3.29.3d: 0x1406f8ef0)
constexpr uint8_t kAtlasScreenCtorBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18,
    0x48, 0x89, 0x74, 0x24, 0x20,
    0x48, 0x89, 0x4C, 0x24, 0x08,
    0x57, 0x48, 0x83, 0xEC, 0x40,
    0x48, 0x8B, 0xF1, 0xE8, 0x00, 0x00, 0x00, 0x00,
    0x48, 0x8D, 0x05, 0x00, 0x00, 0x00, 0x00,
    0x48, 0x89, 0x06,
    0x48, 0x8D, 0x05, 0x00, 0x00, 0x00, 0x00,
    0x48, 0x89, 0x86, 0x38, 0x01, 0x00, 0x00
};
constexpr uint8_t kAtlasScreenCtorMask[] = {
    1,1,1,1,1, 1,1,1,1,1, 1,1,1,1,1, 1,1,1,1,1,
    1,1,1,1,0,0,0,0, 1,1,1,0,0,0,0, 1,1,1, 1,1,1,0,0,0,0, 1,1,1,1,1,1,1
};
constexpr BytePattern kAtlasScreenCtorPattern{
    kAtlasScreenCtorBytes, kAtlasScreenCtorMask, sizeof(kAtlasScreenCtorBytes)};

// 2. AtlasScreen::Update (3.29.3d: 0x1406ff8e0)
constexpr uint8_t kAtlasScreenUpdateBytes[] = {
    0x48, 0x8B, 0xC4, 0x53, 0x56, 0x57, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x81, 0xEC, 0x90, 0x00, 0x00, 0x00,
    0x0F, 0x29, 0x70, 0xC8, 0x48, 0x8B, 0xD9, 0x0F, 0x28, 0xF1,
    0x80, 0xB9, 0x28, 0x05, 0x00, 0x00, 0x00
};
constexpr uint8_t kAtlasScreenUpdateMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1
};
constexpr BytePattern kAtlasScreenUpdatePattern{
    kAtlasScreenUpdateBytes, kAtlasScreenUpdateMask, sizeof(kAtlasScreenUpdateBytes)};

// 3. PrimordialBossTracker::Refresh (3.29.3d: 0x1407023c0)
constexpr uint8_t kTrackerRefreshBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10,
    0x57, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0xF1,
    0x48, 0x8B, 0x89, 0x60, 0x02, 0x00, 0x00, 0x48, 0x85, 0xC9
};
constexpr uint8_t kTrackerRefreshMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1
};
constexpr BytePattern kTrackerRefreshPattern{
    kTrackerRefreshBytes, kTrackerRefreshMask, sizeof(kTrackerRefreshBytes)};

// 4. PrimordialBossTracker::UpdateProgress (3.29.3d: 0x140702c70)
constexpr uint8_t kTrackerUpdateProgressBytes[] = {
    0x48, 0x8B, 0xC4, 0x48, 0x89, 0x58, 0x18, 0x55, 0x56, 0x57,
    0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0x68, 0xA1, 0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00,
    0x0F, 0x29, 0x70, 0xB8, 0x0F, 0x29, 0x78, 0xA8,
    0x48, 0x8B, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xC4,
    0x48, 0x89, 0x45, 0x27, 0x44, 0x8B, 0xB9, 0x6C, 0x02, 0x00, 0x00
};
constexpr uint8_t kTrackerUpdateProgressMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1,1,
    1,1,1,1,1,1,1,1, 1,1,1,0,0,0,0,1,1,1, 1,1,1,1,1,1,1,1,1,1,1
};
constexpr BytePattern kTrackerUpdateProgressPattern{
    kTrackerUpdateProgressBytes, kTrackerUpdateProgressMask, sizeof(kTrackerUpdateProgressBytes)};

// 5. GetPrimordialTooltip (3.29.3d: 0x1407036d0)
constexpr uint8_t kGetPrimordialTooltipBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18, 0x55, 0x56, 0x57, 0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x8D, 0x6C, 0x24, 0xD9, 0x48, 0x81, 0xEC, 0xC0, 0x00, 0x00, 0x00,
    0x48, 0x8B, 0x05, 0x00, 0x00, 0x00, 0x00, 0x48, 0x33, 0xC4,
    0x48, 0x89, 0x45, 0x17, 0x44, 0x8B, 0xE2, 0x4C, 0x8B, 0xF9, 0x83, 0xFA, 0x02
};
constexpr uint8_t kGetPrimordialTooltipMask[] = {
    1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1,1,1,
    1,1,1,0,0,0,0,1,1,1, 1,1,1,1,1,1,1,1,1,1,1,1,1
};
constexpr BytePattern kGetPrimordialTooltipPattern{
    kGetPrimordialTooltipBytes, kGetPrimordialTooltipMask, sizeof(kGetPrimordialTooltipBytes)};

// 6. PrimordialBossTracker::OnClick (3.29.3d: 0x1407022a0)
constexpr uint8_t kTrackerOnClickBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, 0x57, 0x48, 0x83, 0xEC, 0x20,
    0x48, 0x8B, 0xD9, 0x48, 0x8B, 0x89, 0x60, 0x02, 0x00, 0x00,
    0x48, 0x85, 0xC9, 0x74, 0x00,
    0x80, 0xB9, 0xE8, 0x00, 0x00, 0x00, 0x00, 0x75, 0x00,
    0x48, 0x8B, 0x01, 0xFF, 0x90, 0xA8, 0x01, 0x00, 0x00
};
constexpr uint8_t kTrackerOnClickMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1, 1,1,1,1,0, 1,1,1,1,1,1,1,1,0, 1,1,1,1,1,1,1,1,1
};
constexpr BytePattern kTrackerOnClickPattern{
    kTrackerOnClickBytes, kTrackerOnClickMask, sizeof(kTrackerOnClickBytes)};

// 7. UIElement::Clone (3.29.3d: 0x142b1c200)
constexpr uint8_t kUiElementCloneBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x18, 0x48, 0x89, 0x6C, 0x24, 0x20,
    0x56, 0x57, 0x41, 0x54, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x83, 0xEC, 0x30, 0x4C, 0x8B, 0xFA, 0x48, 0x8B, 0xE9,
    0x48, 0x8D, 0x4A, 0x10
};
constexpr uint8_t kUiElementCloneMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1, 1,1,1,1
};
constexpr BytePattern kUiElementClonePattern{
    kUiElementCloneBytes, kUiElementCloneMask, sizeof(kUiElementCloneBytes)};

// 8. UIElement::AddChild (3.29.3d: 0x142b19d60)
constexpr uint8_t kUiElementAddChildBytes[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10,
    0x48, 0x89, 0x74, 0x24, 0x18, 0x57, 0x41, 0x56, 0x41, 0x57,
    0x48, 0x83, 0xEC, 0x20, 0x49, 0x8B, 0xF0, 0x48, 0x8B, 0xFA,
    0x48, 0x8B, 0xD9, 0x48, 0x83, 0x3A, 0x00
};
constexpr uint8_t kUiElementAddChildMask[] = {
    1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1
};
constexpr BytePattern kUiElementAddChildPattern{
    kUiElementAddChildBytes, kUiElementAddChildMask, sizeof(kUiElementAddChildBytes)};

// 9. Label::SetAlignment (3.29.3d: 0x142b48750)
constexpr uint8_t kLabelSetAlignmentBytes[] = {
    0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x48, 0x8B, 0xD9,
    0x39, 0x91, 0xC8, 0x02, 0x00, 0x00, 0x74, 0x14,
    0x89, 0x91, 0xC8, 0x02, 0x00, 0x00
};
constexpr uint8_t kLabelSetAlignmentMask[] = {
    1,1,1,1,1,1,1,1,1, 1,1,1,1,1,1,1,1, 1,1,1,1,1,1
};
constexpr BytePattern kLabelSetAlignmentPattern{
    kLabelSetAlignmentBytes, kLabelSetAlignmentMask, sizeof(kLabelSetAlignmentBytes)};

// Anchor inside PrimordialBossTracker::UpdateProgress for SetProgressText call
constexpr uint8_t kUpdateProgressTextCallBytes[] = {
    0x48, 0x8B, 0x8B, 0x88, 0x02, 0x00, 0x00,
    0x48, 0x8D, 0x55, 0x07,
    0xE8, 0x00, 0x00, 0x00, 0x00
};
constexpr uint8_t kUpdateProgressTextCallMask[] = {
    1,1,1,1,1,1,1, 1,1,1,1, 1,0,0,0,0
};
constexpr BytePattern kUpdateProgressTextCallPattern{
    kUpdateProgressTextCallBytes, kUpdateProgressTextCallMask, sizeof(kUpdateProgressTextCallBytes)};

// Anchor inside GetPrimordialTooltip for std::wstring::assign(const wchar_t*, size_t)
constexpr uint8_t kWstringAssignCallBytes[] = {
    0x48, 0x8D, 0x15, 0x00, 0x00, 0x00, 0x00,
    0x48, 0x8B, 0xCF,
    0xE8, 0x00, 0x00, 0x00, 0x00
};
constexpr uint8_t kWstringAssignCallMask[] = {
    1,1,1,0,0,0,0, 1,1,1, 1,0,0,0,0
};
constexpr BytePattern kWstringAssignCallPattern{
    kWstringAssignCallBytes, kWstringAssignCallMask, sizeof(kWstringAssignCallBytes)};

// ============================================================================
// Thread-Safe Dynamic Widget Registry (zero hardcoded widgets!)
// ============================================================================

constexpr size_t kMaxRegisteredWidgets = 64;

static_assert(sizeof(nm_atlas_widget_desc_t) == 672, "nm_atlas_widget_desc_t ABI size mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, title) == 0x020, "title offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, tooltip) == 0x060, "tooltip offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, active_tooltip) == 0x160, "active_tooltip offset mismatch");
static_assert(offsetof(nm_atlas_widget_desc_t, text) == 0x260, "text offset mismatch");

std::mutex                     g_registry_mutex;
std::vector<AtlasWidgetRecord> g_registry_widgets;
uint32_t                       g_next_widget_id = 1;
std::atomic<uint64_t>          g_registry_generation{0};
std::atomic<size_t>            g_registry_count{0};

std::mutex                 g_click_cb_mutex;
nm_atlas_widget_click_fn   g_click_callback  = nullptr;
void*                      g_click_user_data = nullptr;

std::string bounded_cstr(const char* src, size_t max_len) {
    if (!src) {
        return {};
    }
    const size_t n = ::strnlen(src, max_len);
    return std::string(src, n);
}

bool validate_desc(const nm_atlas_widget_desc_t* desc) noexcept {
    if (!desc || desc->struct_size != sizeof(nm_atlas_widget_desc_t)) {
        return false;
    }
    if (desc->kind != NM_ATLAS_WIDGET_BEACON && desc->kind != NM_ATLAS_WIDGET_COUNTER) {
        return false;
    }
    if (!std::isfinite(desc->offset_x) || !std::isfinite(desc->offset_y) ||
        !(std::fabs(desc->offset_x) <= 10000.0f) || !(std::fabs(desc->offset_y) <= 10000.0f)) {
        return false;
    }
    return true;
}

void apply_desc(AtlasWidgetRecord& rec, const nm_atlas_widget_desc_t& desc) {
    rec.kind           = desc.kind;
    rec.progress       = desc.progress < 0 ? 0 : desc.progress;
    rec.max_progress   = desc.max_progress < 0 ? 0 : desc.max_progress;
    rec.is_active      = desc.is_active != 0;
    rec.offset_x       = desc.offset_x;
    rec.offset_y       = desc.offset_y;
    rec.title          = bounded_cstr(desc.title, sizeof(desc.title));
    rec.tooltip        = bounded_cstr(desc.tooltip, sizeof(desc.tooltip));
    rec.active_tooltip = bounded_cstr(desc.active_tooltip, sizeof(desc.active_tooltip));
    rec.text           = bounded_cstr(desc.text, sizeof(desc.text));
}

#if defined(_WIN32)

// ============================================================================
// Verified PoE 3.29.3d UI Object Layout Offsets
// ============================================================================
constexpr size_t kAtlasScreenMavenWidgetOffset    = 0x2d0; // shared_ptr<PrimordialBossTracker>
constexpr size_t kUiElementPosXOffset             = 0x0a8;
constexpr size_t kUiElementPosYOffset             = 0x0ac;
constexpr size_t kUiElementFlagsOffset            = 0x160; // bit 3 = visible, bit 4 = enabled
constexpr size_t kUiElementUIManagerOffset        = 0x148;
constexpr size_t kUIManagerHoveredOffset          = 0x230;
constexpr size_t kUiElementParentOffset           = 0x0d0;
constexpr size_t kUiElementChildrenBeginOffset    = 0x038;
constexpr size_t kUiElementChildrenEndOffset      = 0x040;
constexpr size_t kTrackerOwnerOffset              = 0x260;
constexpr size_t kTrackerBossTypeOffset           = 0x26c;
constexpr size_t kTrackerProgressBarOffset        = 0x270;
constexpr size_t kTrackerRingOverlayOffset        = 0x278;
constexpr size_t kTrackerGlowButtonOffset         = 0x280;
constexpr size_t kTrackerProgressTextOffset       = 0x288;
constexpr size_t kTrackerProgressPctOffset        = 0x294;
constexpr size_t kTrackerIsActiveOffset           = 0x298;
constexpr size_t kTooltipContainerOffset          = 0x110;
constexpr size_t kUiElementOnPosChangedVOff       = 0x2c8;
constexpr int32_t kCustomBossTypeBase             = 100;

struct SharedPtrRaw {
    void* ptr;
    void* ctrl;
};

struct GameWString {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    } bx;
    uint64_t size;
    uint64_t res;
};

using AtlasScreenCtorFn           = void*(__fastcall*)(void* self, void* a2);
using AtlasScreenUpdateFn         = void(__fastcall*)(void* self, float dt);
using TrackerRefreshFn            = void(__fastcall*)(void* self);
using TrackerUpdateProgressFn     = void(__fastcall*)(void* self, uint8_t a2);
using GetPrimordialTooltipFn      = void(__fastcall*)(GameWString* out_ws, int32_t boss_type, uint8_t is_active);
using TrackerOnClickFn            = void(__fastcall*)(void* self);
using UiElementCloneFn            = SharedPtrRaw*(__fastcall*)(void* self, SharedPtrRaw* out_sp);
using UiElementAddChildFn         = void(__fastcall*)(void* parent, SharedPtrRaw* child_sp, void* after);
using LabelSetAlignmentFn         = void(__fastcall*)(void* label, int32_t alignment);
using TrackerSetProgressTextFn    = void(__fastcall*)(void* label, const GameWString* ws);
using WStringAssignFn             = GameWString*(__fastcall*)(GameWString* dst, const wchar_t* src, uint64_t len);
using UiElementNotifyFn           = void(__fastcall*)(void* self);

bool ptr_readable(const void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) {
        return false;
    }
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    if (addr < 0x10000) {
        return false;
    }
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(ptr, &mbi, sizeof(mbi)) || mbi.State != MEM_COMMIT) {
        return false;
    }
    if ((mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0) {
        return false;
    }
    const uintptr_t end = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
    return addr + len <= end;
}

template <typename T>
bool read_mem(const void* addr, T& out) noexcept {
    if (!ptr_readable(addr, sizeof(T))) {
        return false;
    }
    std::memcpy(&out, addr, sizeof(T));
    return true;
}

template <typename T>
bool write_mem(void* addr, const T& val) noexcept {
    if (!ptr_readable(addr, sizeof(T))) {
        return false;
    }
    std::memcpy(addr, &val, sizeof(T));
    return true;
}

struct LiveWidgetInstance {
    uint32_t       widget_id     = 0;
    uint32_t       kind          = NM_ATLAS_WIDGET_BEACON;
    int32_t        boss_type     = 0;
    void*          atlas_screen  = nullptr;
    void*          widget_ptr    = nullptr;
    int32_t        progress      = 0;
    int32_t        max_progress  = 0;
    bool           is_active     = false;
    float          offset_x      = 0.0f;
    float          offset_y      = 0.0f;
    std::wstring   title_w;
    std::wstring   tooltip_w;
    std::wstring   active_tooltip_w;
    std::wstring   text_w;
    std::wstring   last_pushed_label;
    bool           label_pushed       = false;
    bool           active_in_registry = true;
};

struct AtlasWidgetsRuntimeState {
    std::mutex        mutex;
    bool              installed = false;
    std::atomic<bool> has_live_instances{false};
    std::vector<nm_hook_handle_t> hook_handles;

    HookOriginal<AtlasScreenCtorFn>       orig_ctor;
    HookOriginal<AtlasScreenUpdateFn>     orig_update;
    HookOriginal<TrackerRefreshFn>        orig_refresh;
    HookOriginal<TrackerUpdateProgressFn> orig_update_progress;
    HookOriginal<GetPrimordialTooltipFn>  orig_get_tooltip;
    HookOriginal<TrackerOnClickFn>        orig_onclick;

    std::atomic<UiElementCloneFn>         fn_clone{nullptr};
    std::atomic<UiElementAddChildFn>      fn_add_child{nullptr};
    std::atomic<LabelSetAlignmentFn>      fn_set_alignment{nullptr};
    std::atomic<TrackerSetProgressTextFn> fn_set_progress_text{nullptr};
    std::atomic<WStringAssignFn>          fn_wstring_assign{nullptr};

    void*                                 current_atlas_screen = nullptr;
    uint64_t                              synced_generation    = 0;
    int32_t                               next_boss_type       = kCustomBossTypeBase;
    std::vector<LiveWidgetInstance>       instances;
    // Single reusable PoE-heap GameWString passed to SetProgressText (which copies synchronously on the UI thread),
    // preventing per-instance PoE-heap leaks across AtlasScreen recreations and uninstalls.
    GameWString                           scratch_label_ws{};
};

AtlasWidgetsRuntimeState g_rt;

std::wstring u16_to_wstring(const std::u16string& s) {
    std::wstring out;
    out.reserve(s.size());
    for (char16_t c : s) {
        out.push_back(static_cast<wchar_t>(c));
    }
    return out;
}

void notify_pos_changed(void* elem) noexcept {
    void* vtable = nullptr;
    if (!read_mem(elem, vtable) || !vtable) {
        return;
    }
    UiElementNotifyFn fn = nullptr;
    if (read_mem(static_cast<const uint8_t*>(vtable) + kUiElementOnPosChangedVOff, fn) && fn) {
        fn(elem);
    }
}

void set_element_visible_enabled(void* elem, bool visible, bool enabled) noexcept {
    if (!elem) {
        return;
    }
    uint32_t flags = 0;
    auto* ptr = static_cast<uint8_t*>(elem) + kUiElementFlagsOffset;
    if (!read_mem(ptr, flags)) {
        return;
    }
    if (visible) {
        flags |= (1u << 3);
    } else {
        flags &= ~(1u << 3);
    }
    if (enabled) {
        flags |= (1u << 4);
    } else {
        flags &= ~(1u << 4);
    }
    (void)write_mem(ptr, flags);
}

void set_label_text_on_poe_heap(void* label, GameWString& persistent_ws, const std::wstring& text) noexcept {
    if (!label) {
        return;
    }
    auto set_text = g_rt.fn_set_progress_text.load(std::memory_order_acquire);
    auto ws_assign = g_rt.fn_wstring_assign.load(std::memory_order_acquire);
    if (!set_text || !ws_assign) {
        return;
    }
    if (persistent_ws.res < 7) {
        persistent_ws.size      = 0;
        persistent_ws.res       = 7;
        persistent_ws.bx.buf[0] = L'\0';
    }
    ws_assign(&persistent_ws, text.c_str(), static_cast<uint64_t>(text.size()));
    set_text(label, &persistent_ws);
}

bool is_widget_or_child_hovered(void* widget) noexcept {
    if (!widget) {
        return false;
    }
    void* ui_mgr = nullptr;
    if (!read_mem(static_cast<const uint8_t*>(widget) + kUiElementUIManagerOffset, ui_mgr) || !ui_mgr) {
        return false;
    }
    void* hovered = nullptr;
    if (!read_mem(static_cast<const uint8_t*>(ui_mgr) + kUIManagerHoveredOffset, hovered) || !hovered) {
        return false;
    }
    void* cur = hovered;
    for (int depth = 0; depth < 8 && cur; ++depth) {
        if (cur == widget) {
            return true;
        }
        void* parent = nullptr;
        if (!read_mem(static_cast<const uint8_t*>(cur) + kUiElementParentOffset, parent)) {
            break;
        }
        cur = parent;
    }
    return false;
}

void update_widget_visuals(void* atlas_screen, LiveWidgetInstance& inst) noexcept {
    try {
    if (!atlas_screen || !inst.widget_ptr) {
        return;
    }
    SharedPtrRaw maven_sp{};
    if (!read_mem(static_cast<const uint8_t*>(atlas_screen) + kAtlasScreenMavenWidgetOffset, maven_sp) ||
        !maven_sp.ptr) {
        return;
    }

    float base_x = 0.0f;
    float base_y = 0.0f;
    if (read_mem(static_cast<const uint8_t*>(maven_sp.ptr) + kUiElementPosXOffset, base_x) &&
        read_mem(static_cast<const uint8_t*>(maven_sp.ptr) + kUiElementPosYOffset, base_y) &&
        std::isfinite(base_x) && std::isfinite(base_y)) {
        const float target_x = base_x + inst.offset_x;
        const float target_y = base_y + inst.offset_y;
        if (std::isfinite(target_x) && std::isfinite(target_y)) {
            (void)write_mem(static_cast<uint8_t*>(inst.widget_ptr) + kUiElementPosXOffset, target_x);
            (void)write_mem(static_cast<uint8_t*>(inst.widget_ptr) + kUiElementPosYOffset, target_y);
            notify_pos_changed(inst.widget_ptr);
        }
    }

    if (!inst.active_in_registry) {
        set_element_visible_enabled(inst.widget_ptr, false, false);
        return;
    }

    set_element_visible_enabled(inst.widget_ptr, true, true);
    (void)write_mem(static_cast<uint8_t*>(inst.widget_ptr) + kTrackerBossTypeOffset, inst.boss_type);

    void* progress_bar  = nullptr;
    void* ring_overlay  = nullptr;
    void* glow_button   = nullptr;
    void* progress_text = nullptr;
    (void)read_mem(static_cast<const uint8_t*>(inst.widget_ptr) + kTrackerProgressBarOffset, progress_bar);
    (void)read_mem(static_cast<const uint8_t*>(inst.widget_ptr) + kTrackerRingOverlayOffset, ring_overlay);
    (void)read_mem(static_cast<const uint8_t*>(inst.widget_ptr) + kTrackerGlowButtonOffset, glow_button);
    (void)read_mem(static_cast<const uint8_t*>(inst.widget_ptr) + kTrackerProgressTextOffset, progress_text);

    if (inst.kind == NM_ATLAS_WIDGET_COUNTER) {
        // Counter plaque: hide ring/progress/glow, show centered text label, show tooltip only when hovered.
        set_element_visible_enabled(progress_bar, false, false);
        set_element_visible_enabled(ring_overlay, false, false);
        set_element_visible_enabled(glow_button, false, false);
        if (progress_text) {
            set_element_visible_enabled(progress_text, true, false);
            if (!inst.label_pushed || inst.last_pushed_label != inst.text_w) {
                if (auto set_align = g_rt.fn_set_alignment.load(std::memory_order_acquire)) {
                    set_align(progress_text, 4); // Center alignment
                }
                set_label_text_on_poe_heap(progress_text, g_rt.scratch_label_ws, inst.text_w);
                inst.last_pushed_label = inst.text_w;
                inst.label_pushed      = true;
            }
        }
        void* tooltip_elem = nullptr;
        if (read_mem(static_cast<const uint8_t*>(inst.widget_ptr) + kTooltipContainerOffset, tooltip_elem) &&
            tooltip_elem) {
            const bool show_tip = !inst.tooltip_w.empty() && is_widget_or_child_hovered(inst.widget_ptr);
            set_element_visible_enabled(tooltip_elem, show_tip, false);
        }
    } else {
        // Beacon widget: restore progress bar & ring (in case slot was previously used as a Counter),
        // then update progress fraction, active glow, and centered progress counter.
        set_element_visible_enabled(progress_bar, true, false);
        set_element_visible_enabled(ring_overlay, true, false);
        const float pct = (inst.max_progress > 0)
            ? std::clamp(static_cast<float>(inst.progress) / static_cast<float>(inst.max_progress), 0.0f, 1.0f)
            : 0.0f;
        (void)write_mem(static_cast<uint8_t*>(inst.widget_ptr) + kTrackerProgressPctOffset, pct);
        const uint8_t active_byte = inst.is_active ? 1u : 0u;
        (void)write_mem(static_cast<uint8_t*>(inst.widget_ptr) + kTrackerIsActiveOffset, active_byte);
        set_element_visible_enabled(glow_button, inst.is_active, inst.is_active);
        if (progress_text) {
            if (inst.max_progress > 0) {
                std::wstring counter = std::to_wstring(inst.progress) + L"/" + std::to_wstring(inst.max_progress);
                if (!inst.label_pushed || inst.last_pushed_label != counter) {
                    set_label_text_on_poe_heap(progress_text, g_rt.scratch_label_ws, counter);
                    inst.last_pushed_label = std::move(counter);
                    inst.label_pushed      = true;
                }
                set_element_visible_enabled(progress_text, true, false);
            } else if (!inst.title_w.empty()) {
                if (!inst.label_pushed || inst.last_pushed_label != inst.title_w) {
                    set_label_text_on_poe_heap(progress_text, g_rt.scratch_label_ws, inst.title_w);
                    inst.last_pushed_label = inst.title_w;
                    inst.label_pushed      = true;
                }
                set_element_visible_enabled(progress_text, true, false);
            } else {
                set_element_visible_enabled(progress_text, false, false);
            }
        }
    }
    } catch (...) {
    }
}

void sync_live_widgets_for_screen(void* atlas_screen) noexcept {
    if (!atlas_screen) {
        return;
    }

    // Lock-free fast path when zero widgets are registered and no live instances exist.
    if (g_registry_count.load(std::memory_order_acquire) == 0 &&
        !g_rt.has_live_instances.load(std::memory_order_acquire)) {
        return;
    }

    try {
        const uint64_t reg_gen = g_registry_generation.load(std::memory_order_acquire);

        bool need_reconcile = false;
        {
            std::lock_guard<std::mutex> lock(g_rt.mutex);
            if (g_rt.current_atlas_screen != atlas_screen) {
                g_rt.instances.clear();
                g_rt.has_live_instances.store(false, std::memory_order_release);
                g_rt.current_atlas_screen = atlas_screen;
                g_rt.next_boss_type       = kCustomBossTypeBase;
                g_rt.synced_generation    = 0;
                need_reconcile            = true;
            } else if (g_rt.synced_generation != reg_gen) {
                need_reconcile = true;
            }
        }

        if (need_reconcile) {
            const std::vector<AtlasWidgetRecord> desired = atlas_widget_registry_snapshot();

            SharedPtrRaw maven_sp{};
            void*        parent_elem = nullptr;
            auto         fn_clone     = g_rt.fn_clone.load(std::memory_order_acquire);
            auto         fn_add_child = g_rt.fn_add_child.load(std::memory_order_acquire);
            const bool   can_clone =
                fn_clone && fn_add_child &&
                read_mem(static_cast<const uint8_t*>(atlas_screen) + kAtlasScreenMavenWidgetOffset, maven_sp) &&
                maven_sp.ptr != nullptr &&
                read_mem(static_cast<const uint8_t*>(maven_sp.ptr) + kUiElementParentOffset, parent_elem) &&
                parent_elem != nullptr;

            // Phase 1 (locked): update existing instances and recycle inactive slots; collect records needing a new clone.
            std::vector<AtlasWidgetRecord> to_clone;
            {
                std::lock_guard<std::mutex> lock(g_rt.mutex);
                if (g_rt.current_atlas_screen != atlas_screen) {
                    return;
                }
                std::unordered_map<uint32_t, size_t> by_id;
                for (size_t i = 0; i < g_rt.instances.size(); ++i) {
                    g_rt.instances[i].active_in_registry = false;
                    by_id[g_rt.instances[i].widget_id]   = i;
                }

                for (const auto& rec : desired) {
                    auto it = by_id.find(rec.widget_id);
                    if (it != by_id.end()) {
                        auto& inst = g_rt.instances[it->second];
                        inst.kind               = rec.kind;
                        inst.progress           = rec.progress;
                        inst.max_progress       = rec.max_progress;
                        inst.is_active          = rec.is_active;
                        inst.offset_x           = rec.offset_x;
                        inst.offset_y           = rec.offset_y;
                        inst.title_w            = u16_to_wstring(utf8_to_u16_bounded(rec.title));
                        inst.tooltip_w          = u16_to_wstring(utf8_to_u16_bounded(rec.tooltip));
                        inst.active_tooltip_w   = u16_to_wstring(utf8_to_u16_bounded(rec.active_tooltip));
                        inst.text_w             = u16_to_wstring(utf8_to_u16_bounded(rec.text));
                        inst.active_in_registry = true;
                    } else {
                        // Reuse an inactive widget slot of the same kind if available to keep g_rt.instances bounded.
                        size_t reuse_idx = g_rt.instances.size();
                        for (size_t i = 0; i < g_rt.instances.size(); ++i) {
                            if (!g_rt.instances[i].active_in_registry && g_rt.instances[i].kind == rec.kind) {
                                reuse_idx = i;
                                break;
                            }
                        }
                        if (reuse_idx < g_rt.instances.size()) {
                            auto& inst = g_rt.instances[reuse_idx];
                            inst.widget_id          = rec.widget_id;
                            inst.kind               = rec.kind;
                            inst.progress           = rec.progress;
                            inst.max_progress       = rec.max_progress;
                            inst.is_active          = rec.is_active;
                            inst.offset_x           = rec.offset_x;
                            inst.offset_y           = rec.offset_y;
                            inst.title_w            = u16_to_wstring(utf8_to_u16_bounded(rec.title));
                            inst.tooltip_w          = u16_to_wstring(utf8_to_u16_bounded(rec.tooltip));
                            inst.active_tooltip_w   = u16_to_wstring(utf8_to_u16_bounded(rec.active_tooltip));
                            inst.text_w             = u16_to_wstring(utf8_to_u16_bounded(rec.text));
                            inst.label_pushed       = false;
                            inst.active_in_registry = true;
                        } else if (can_clone) {
                            to_clone.push_back(rec);
                        }
                    }
                }
                if (to_clone.empty()) {
                    g_rt.synced_generation = reg_gen;
                    g_rt.has_live_instances.store(!g_rt.instances.empty(), std::memory_order_release);
                }
            }

            // Phase 2 (unlocked): invoke game UI clone/add_child outside g_rt.mutex to prevent self-deadlock.
            if (!to_clone.empty() && can_clone) {
                std::vector<LiveWidgetInstance> newly_cloned;
                newly_cloned.reserve(to_clone.size());
                for (const auto& rec : to_clone) {
                    SharedPtrRaw cloned{nullptr, nullptr};
                    fn_clone(maven_sp.ptr, &cloned);
                    if (!cloned.ptr) {
                        continue;
                    }
                    fn_add_child(parent_elem, &cloned, nullptr);

                    LiveWidgetInstance inst{};
                    inst.widget_id          = rec.widget_id;
                    inst.kind               = rec.kind;
                    inst.atlas_screen       = atlas_screen;
                    inst.widget_ptr         = cloned.ptr;
                    inst.progress           = rec.progress;
                    inst.max_progress       = rec.max_progress;
                    inst.is_active          = rec.is_active;
                    inst.offset_x           = rec.offset_x;
                    inst.offset_y           = rec.offset_y;
                    inst.title_w            = u16_to_wstring(utf8_to_u16_bounded(rec.title));
                    inst.tooltip_w          = u16_to_wstring(utf8_to_u16_bounded(rec.tooltip));
                    inst.active_tooltip_w   = u16_to_wstring(utf8_to_u16_bounded(rec.active_tooltip));
                    inst.text_w             = u16_to_wstring(utf8_to_u16_bounded(rec.text));
                    inst.active_in_registry = true;
                    newly_cloned.push_back(std::move(inst));
                }

                std::lock_guard<std::mutex> lock(g_rt.mutex);
                if (g_rt.current_atlas_screen == atlas_screen) {
                    for (auto& inst : newly_cloned) {
                        inst.boss_type = g_rt.next_boss_type++;
                        g_rt.instances.push_back(std::move(inst));
                    }
                    g_rt.synced_generation = reg_gen;
                    g_rt.has_live_instances.store(!g_rt.instances.empty(), std::memory_order_release);
                }
            }
        }

        // Phase 3: update visuals on the game thread outside g_rt.mutex.
        std::vector<LiveWidgetInstance> to_refresh;
        {
            std::lock_guard<std::mutex> lock(g_rt.mutex);
            if (g_rt.current_atlas_screen != atlas_screen || g_rt.instances.empty()) {
                return;
            }
            to_refresh = g_rt.instances;
        }

        for (auto& inst : to_refresh) {
            update_widget_visuals(atlas_screen, inst);
        }

        // Commit updated label_pushed / last_pushed_label cache back so subsequent frames do not re-assign.
        {
            std::lock_guard<std::mutex> lock(g_rt.mutex);
            if (g_rt.current_atlas_screen == atlas_screen) {
                for (const auto& updated : to_refresh) {
                    for (auto& live : g_rt.instances) {
                        if (live.widget_ptr == updated.widget_ptr) {
                            live.label_pushed      = updated.label_pushed;
                            live.last_pushed_label = updated.last_pushed_label;
                            break;
                        }
                    }
                }
            }
        }
    } catch (...) {
    }
}

bool is_live_instance_ptr(const void* widget_ptr) noexcept {
    if (!g_rt.has_live_instances.load(std::memory_order_acquire)) {
        return false;
    }
    std::lock_guard<std::mutex> lock(g_rt.mutex);
    for (const auto& inst : g_rt.instances) {
        if (inst.widget_ptr == widget_ptr) {
            return true;
        }
    }
    return false;
}

bool find_live_click_target(const void* widget_ptr, bool& out_is_live, uint32_t& out_widget_id) noexcept {
    out_is_live   = false;
    out_widget_id = 0;
    if (!g_rt.has_live_instances.load(std::memory_order_acquire)) {
        return false;
    }
    std::lock_guard<std::mutex> lock(g_rt.mutex);
    for (const auto& inst : g_rt.instances) {
        if (inst.widget_ptr == widget_ptr) {
            out_is_live = true;
            if (inst.active_in_registry) {
                out_widget_id = inst.widget_id;
                return true;
            }
            return false;
        }
    }
    return false;
}

bool copy_live_tooltip_by_boss_type(int32_t boss_type, bool is_active, std::wstring& out_tip) {
    if (!g_rt.has_live_instances.load(std::memory_order_acquire)) {
        return false;
    }
    std::lock_guard<std::mutex> lock(g_rt.mutex);
    for (const auto& inst : g_rt.instances) {
        if (inst.boss_type == boss_type && inst.active_in_registry) {
            out_tip = (is_active && !inst.active_tooltip_w.empty()) ? inst.active_tooltip_w : inst.tooltip_w;
            return true;
        }
    }
    return false;
}

void* __fastcall detour_atlas_screen_ctor(void* self, void* a2) {
    auto orig = g_rt.orig_ctor.load();
    void* res = orig ? orig(self, a2) : self;
    if (res) {
        sync_live_widgets_for_screen(res);
    }
    return res;
}

void __fastcall detour_atlas_screen_update(void* self, float dt) {
    auto orig = g_rt.orig_update.load();
    if (orig) {
        orig(self, dt);
    }
    if (self) {
        sync_live_widgets_for_screen(self);
    }
}

void __fastcall detour_tracker_refresh(void* self) {
    if (self && is_live_instance_ptr(self)) {
        // Custom widget visuals are driven by sync_live_widgets_for_screen; skip stock Maven overwrite.
        return;
    }
    auto orig = g_rt.orig_refresh.load();
    if (orig) {
        orig(self);
    }
}

void __fastcall detour_tracker_update_progress(void* self, uint8_t a2) {
    if (self && is_live_instance_ptr(self)) {
        return;
    }
    auto orig = g_rt.orig_update_progress.load();
    if (orig) {
        orig(self, a2);
    }
}

void __fastcall detour_get_primordial_tooltip(GameWString* out_ws, int32_t boss_type, uint8_t is_active) {
    try {
        std::wstring tip;
        if (out_ws && boss_type >= kCustomBossTypeBase && copy_live_tooltip_by_boss_type(boss_type, is_active != 0, tip)) {
            auto ws_assign = g_rt.fn_wstring_assign.load(std::memory_order_acquire);
            if (ws_assign) {
                // MSVC x64 RVO passes uninitialized stack memory in out_ws; initialize SSO state first.
                out_ws->size      = 0;
                out_ws->res       = 7;
                out_ws->bx.buf[0] = L'\0';
                ws_assign(out_ws, tip.c_str(), static_cast<uint64_t>(tip.size()));
                return;
            }
        }
    } catch (...) {
        // Swallow allocation failures across native detour boundary and fall through to orig.
    }
    auto orig = g_rt.orig_get_tooltip.load();
    if (orig) {
        orig(out_ws, boss_type, is_active);
    }
}

void __fastcall detour_tracker_onclick(void* self) {
    bool is_live = false;
    uint32_t widget_id = 0;
    if (self && (find_live_click_target(self, is_live, widget_id) || is_live)) {
        if (widget_id != 0) {
            (void)atlas_widget_dispatch_click(widget_id);
        }
        return;
    }
    auto orig = g_rt.orig_onclick.load();
    if (orig) {
        orig(self);
    }
}

bool locate_text_section(uint64_t image_base, const uint8_t*& out_ptr, size_t& out_size, uint64_t& out_va) noexcept {
    if (image_base == 0) {
        return false;
    }
    const auto* base = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(image_base));
    if (!ptr_readable(base, sizeof(IMAGE_DOS_HEADER))) {
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0) {
        return false;
    }
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (!ptr_readable(nt, sizeof(IMAGE_NT_HEADERS64)) || nt->Signature != IMAGE_NT_SIGNATURE) {
        return false;
    }
    const auto* sec = IMAGE_FIRST_SECTION(nt);
    for (WORD i = 0; i < nt->FileHeader.NumberOfSections; ++i) {
        if (std::memcmp(sec[i].Name, ".text", 5) == 0 && sec[i].Misc.VirtualSize > 0) {
            out_va   = image_base + sec[i].VirtualAddress;
            out_ptr  = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(out_va));
            out_size = sec[i].Misc.VirtualSize;
            return true;
        }
    }
    return false;
}

std::string format_first_bytes_hex(const uint8_t* ptr, size_t count) {
    static constexpr char kHex[] = "0123456789ABCDEF";
    std::string out;
    out.reserve(count * 2);
    for (size_t i = 0; i < count; ++i) {
        out.push_back(kHex[(ptr[i] >> 4) & 0xF]);
        out.push_back(kHex[ptr[i] & 0xF]);
    }
    return out;
}

#endif // _WIN32

} // namespace

// ============================================================================
// Pure Cross-Platform Functions
// ============================================================================

bool find_atlas_widgets_patch_locations(
    const uint8_t*              code,
    size_t                      code_size,
    AtlasWidgetsPatchLocations& out) noexcept {
    out = AtlasWidgetsPatchLocations{};
    if (!code || code_size < 128) {
        return false;
    }
    if (find_unique_in_range(code, 0, code_size, kAtlasScreenCtorPattern, out.atlas_screen_ctor_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kAtlasScreenUpdatePattern, out.atlas_screen_update_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kTrackerRefreshPattern, out.tracker_refresh_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kTrackerUpdateProgressPattern, out.tracker_update_progress_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kGetPrimordialTooltipPattern, out.get_primordial_tooltip_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kTrackerOnClickPattern, out.tracker_onclick_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kUiElementClonePattern, out.ui_element_clone_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kUiElementAddChildPattern, out.ui_element_add_child_offset) != 1 ||
        find_unique_in_range(code, 0, code_size, kLabelSetAlignmentPattern, out.label_set_alignment_offset) != 1) {
        return false;
    }

    // Bounded call-target decode for SetProgressText inside UpdateProgress
    const size_t up_end = std::min(code_size, out.tracker_update_progress_offset + 0x500u);
    size_t text_call_anchor = 0;
    if (find_unique_in_range(code, out.tracker_update_progress_offset, up_end,
                             kUpdateProgressTextCallPattern, text_call_anchor) != 1 ||
        !decode_rel32_call(code, code_size, text_call_anchor + 11, out.tracker_set_progress_text_offset)) {
        return false;
    }

    // Bounded call-target decode for wstring::assign inside GetPrimordialTooltip.
    // Multiple branches in GetPrimordialTooltip may call wstring::assign; require >= 1 match
    // and verify every matching call site resolves to the exact same target.
    const size_t tip_end = std::min(code_size, out.get_primordial_tooltip_offset + 0x400u);
    size_t       resolved_assign_target = 0;
    size_t       assign_matches         = 0;
    if (tip_end > out.get_primordial_tooltip_offset + kWstringAssignCallPattern.len) {
        const size_t limit = tip_end - kWstringAssignCallPattern.len;
        for (size_t off = out.get_primordial_tooltip_offset; off <= limit; ++off) {
            bool match = true;
            for (size_t j = 0; j < kWstringAssignCallPattern.len; ++j) {
                if (kWstringAssignCallPattern.mask[j] != 0 && code[off + j] != kWstringAssignCallPattern.bytes[j]) {
                    match = false;
                    break;
                }
            }
            if (!match) {
                continue;
            }
            size_t target = 0;
            if (!decode_rel32_call(code, code_size, off + 10, target)) {
                return false;
            }
            if (assign_matches == 0) {
                resolved_assign_target = target;
            } else if (resolved_assign_target != target) {
                return false;
            }
            ++assign_matches;
        }
    }
    if (assign_matches == 0) {
        return false;
    }
    out.wstring_assign_offset = resolved_assign_target;

    return true;
}

std::u16string utf8_to_u16_bounded(const std::string& utf8, size_t max_code_units) {
    std::u16string out;
    out.reserve(std::min(utf8.size(), max_code_units));
    size_t i = 0;
    while (i < utf8.size() && out.size() < max_code_units) {
        const uint8_t b0 = static_cast<uint8_t>(utf8[i]);
        uint32_t cp = 0;
        if (b0 < 0x80) {
            cp = b0;
            i += 1;
        } else if ((b0 & 0xE0) == 0xC0 && i + 1 < utf8.size()) {
            cp = ((b0 & 0x1Fu) << 6) | (static_cast<uint8_t>(utf8[i + 1]) & 0x3Fu);
            i += 2;
        } else if ((b0 & 0xF0) == 0xE0 && i + 2 < utf8.size()) {
            cp = ((b0 & 0x0Fu) << 12) |
                 ((static_cast<uint8_t>(utf8[i + 1]) & 0x3Fu) << 6) |
                 (static_cast<uint8_t>(utf8[i + 2]) & 0x3Fu);
            i += 3;
        } else if ((b0 & 0xF8) == 0xF0 && i + 3 < utf8.size()) {
            cp = ((b0 & 0x07u) << 18) |
                 ((static_cast<uint8_t>(utf8[i + 1]) & 0x3Fu) << 12) |
                 ((static_cast<uint8_t>(utf8[i + 2]) & 0x3Fu) << 6) |
                 (static_cast<uint8_t>(utf8[i + 3]) & 0x3Fu);
            i += 4;
        } else {
            cp = 0xFFFDu;
            i += 1;
        }

        if (cp <= 0xFFFFu) {
            out.push_back(static_cast<char16_t>(cp));
        } else if (cp <= 0x10FFFFu && out.size() + 2 <= max_code_units) {
            cp -= 0x10000u;
            out.push_back(static_cast<char16_t>(0xD800u + (cp >> 10)));
            out.push_back(static_cast<char16_t>(0xDC00u + (cp & 0x3FFu)));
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
        if (g_registry_widgets.size() >= kMaxRegisteredWidgets) {
            return NM_ERR_BUFFER_TOO_SMALL;
        }
        AtlasWidgetRecord rec{};
        rec.widget_id = g_next_widget_id++;
        if (g_next_widget_id == 0) {
            g_next_widget_id = 1;
        }
        apply_desc(rec, *desc);
        const uint32_t assigned = rec.widget_id;
        g_registry_widgets.push_back(std::move(rec));
        g_registry_count.store(g_registry_widgets.size(), std::memory_order_release);
        g_registry_generation.fetch_add(1, std::memory_order_release);
        *out_widget_id = assigned;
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
        for (auto& rec : g_registry_widgets) {
            if (rec.widget_id == widget_id) {
                apply_desc(rec, *desc);
                g_registry_generation.fetch_add(1, std::memory_order_release);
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
    for (auto it = g_registry_widgets.begin(); it != g_registry_widgets.end(); ++it) {
        if (it->widget_id == widget_id) {
            g_registry_widgets.erase(it);
            g_registry_count.store(g_registry_widgets.size(), std::memory_order_release);
            g_registry_generation.fetch_add(1, std::memory_order_release);
            return NM_OK;
        }
    }
    return NM_ERR_NOT_FOUND;
}

void atlas_widget_clear_all() noexcept {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    if (!g_registry_widgets.empty()) {
        g_registry_widgets.clear();
        g_registry_count.store(0, std::memory_order_release);
        g_registry_generation.fetch_add(1, std::memory_order_release);
    }
}

void atlas_widget_set_click_callback(nm_atlas_widget_click_fn callback, void* user_data) noexcept {
    std::lock_guard<std::mutex> lock(g_click_cb_mutex);
    g_click_callback  = callback;
    g_click_user_data = user_data;
}

size_t atlas_widget_registry_count() noexcept {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    return g_registry_widgets.size();
}

uint64_t atlas_widget_registry_generation() noexcept {
    return g_registry_generation.load(std::memory_order_acquire);
}

std::vector<AtlasWidgetRecord> atlas_widget_registry_snapshot() {
    std::lock_guard<std::mutex> lock(g_registry_mutex);
    return g_registry_widgets;
}

bool atlas_widget_dispatch_click(uint32_t widget_id) noexcept {
    if (widget_id == 0) {
        return false;
    }
    bool exists = false;
    {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        for (const auto& rec : g_registry_widgets) {
            if (rec.widget_id == widget_id) {
                exists = true;
                break;
            }
        }
    }
    if (!exists) {
        return false;
    }

    nm_atlas_widget_click_fn cb = nullptr;
    void*                    ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_click_cb_mutex);
        cb = g_click_callback;
        ud = g_click_user_data;
    }
    if (!cb) {
        return false;
    }
    try {
        cb(widget_id, ud);
        return true;
    } catch (...) {
        return false;
    }
}

bool install_atlas_widgets_patch(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    if (build_id != NM_BUILD_3_29_3D_328228 || image_base == 0) {
        return false;
    }
    std::lock_guard<std::mutex> lock(g_rt.mutex);
    if (g_rt.installed) {
        return true;
    }

    const uint8_t* text_ptr  = nullptr;
    size_t         text_size = 0;
    uint64_t       text_va   = 0;
    if (!locate_text_section(image_base, text_ptr, text_size, text_va)) {
        logger_logf("WARN", "[ATLAS-WIDGETS] SKIP: could not locate .text section");
        return false;
    }

    AtlasWidgetsPatchLocations loc{};
    if (!find_atlas_widgets_patch_locations(text_ptr, text_size, loc)) {
        logger_logf("WARN", "[ATLAS-WIDGETS] SKIP: signature mismatch (fail-closed)");
        return false;
    }

    g_rt.fn_clone.store(
        reinterpret_cast<UiElementCloneFn>(static_cast<uintptr_t>(text_va + loc.ui_element_clone_offset)),
        std::memory_order_release);
    g_rt.fn_add_child.store(
        reinterpret_cast<UiElementAddChildFn>(static_cast<uintptr_t>(text_va + loc.ui_element_add_child_offset)),
        std::memory_order_release);
    g_rt.fn_set_alignment.store(
        reinterpret_cast<LabelSetAlignmentFn>(static_cast<uintptr_t>(text_va + loc.label_set_alignment_offset)),
        std::memory_order_release);
    g_rt.fn_set_progress_text.store(
        reinterpret_cast<TrackerSetProgressTextFn>(static_cast<uintptr_t>(text_va + loc.tracker_set_progress_text_offset)),
        std::memory_order_release);
    g_rt.fn_wstring_assign.store(
        reinterpret_cast<WStringAssignFn>(static_cast<uintptr_t>(text_va + loc.wstring_assign_offset)),
        std::memory_order_release);

    auto arm = [&](size_t off, void* detour, void** orig_slot) -> bool {
        const uint64_t addr = text_va + off;
        const std::string hex = format_first_bytes_hex(text_ptr + off, 16);
        nm_hook_handle_t h = NM_HOOK_INVALID;
        if (hooks.install_inline(addr, hex.c_str(), detour, orig_slot, &h) != NM_OK || h == NM_HOOK_INVALID) {
            return false;
        }
        g_rt.hook_handles.push_back(h);
        return true;
    };

    const bool ok =
        arm(loc.atlas_screen_ctor_offset,       reinterpret_cast<void*>(&detour_atlas_screen_ctor),       g_rt.orig_ctor.slot()) &&
        arm(loc.atlas_screen_update_offset,     reinterpret_cast<void*>(&detour_atlas_screen_update),     g_rt.orig_update.slot()) &&
        arm(loc.tracker_refresh_offset,         reinterpret_cast<void*>(&detour_tracker_refresh),         g_rt.orig_refresh.slot()) &&
        arm(loc.tracker_update_progress_offset, reinterpret_cast<void*>(&detour_tracker_update_progress), g_rt.orig_update_progress.slot()) &&
        arm(loc.get_primordial_tooltip_offset,  reinterpret_cast<void*>(&detour_get_primordial_tooltip),  g_rt.orig_get_tooltip.slot()) &&
        arm(loc.tracker_onclick_offset,         reinterpret_cast<void*>(&detour_tracker_onclick),         g_rt.orig_onclick.slot());

    if (!ok) {
        logger_logf("WARN", "[ATLAS-WIDGETS] Failed to arm one or more inline hooks; rolling back");
        for (nm_hook_handle_t h : g_rt.hook_handles) {
            (void)hooks.remove(h);
        }
        g_rt.hook_handles.clear();
        g_rt.orig_ctor.reset();
        g_rt.orig_update.reset();
        g_rt.orig_refresh.reset();
        g_rt.orig_update_progress.reset();
        g_rt.orig_get_tooltip.reset();
        g_rt.orig_onclick.reset();
        return false;
    }

    g_rt.installed = true;
    logger_logf("INFO", "[ATLAS-WIDGETS] Armed dynamic Central Atlas Widgets hooks (6 inline hooks; 0 default widgets)");
    return true;
#else
    (void)build_id;
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

void uninstall_atlas_widgets_patch(HookEngine* hooks) noexcept {
    atlas_widget_clear_all();
    atlas_widget_set_click_callback(nullptr, nullptr);
#if defined(_WIN32)
    std::lock_guard<std::mutex> lock(g_rt.mutex);
    if (hooks) {
        for (nm_hook_handle_t h : g_rt.hook_handles) {
            (void)hooks->remove(h);
        }
    }
    g_rt.hook_handles.clear();
    g_rt.orig_ctor.reset();
    g_rt.orig_update.reset();
    g_rt.orig_refresh.reset();
    g_rt.orig_update_progress.reset();
    g_rt.orig_get_tooltip.reset();
    g_rt.orig_onclick.reset();
    g_rt.fn_clone.store(nullptr, std::memory_order_release);
    g_rt.fn_add_child.store(nullptr, std::memory_order_release);
    g_rt.fn_set_alignment.store(nullptr, std::memory_order_release);
    g_rt.fn_set_progress_text.store(nullptr, std::memory_order_release);
    g_rt.fn_wstring_assign.store(nullptr, std::memory_order_release);
    g_rt.current_atlas_screen = nullptr;
    g_rt.synced_generation    = 0;
    g_rt.instances.clear();
    g_rt.has_live_instances.store(false, std::memory_order_release);
    g_rt.installed = false;
#else
    (void)hooks;
#endif
}

} // namespace nativemods
