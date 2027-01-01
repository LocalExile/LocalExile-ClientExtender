#include "readable_cache.hpp"
#include "phase4_services.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "phase6_services.hpp"
#include "phase1_services.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <array>
#include <atomic>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <cwctype>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

// --- ABI 0.5.0 prefix layout static_asserts (zero hidden padding, exact C# LayoutKind.Sequential parity) ---
static_assert(NM_ABI_VERSION >= 0x00000500u, "NM_ABI_VERSION must be >= 0.5.0");
static_assert(sizeof(nm_abi_table_t) >= 1120u, "nm_abi_table_t must preserve 0.5.0 prefix (8 + 139*8)");
static_assert(offsetof(nm_abi_table_t, camera_set_zoom_override) == 8u + 106u * 8u, "ABI 0.4.0 prefix preserved");
static_assert(offsetof(nm_abi_table_t, ui_create_control) == 8u + 107u * 8u, "ABI 0.5.0 starts at slot 107");
static_assert(offsetof(nm_abi_table_t, ui_listbox_subscribe_changed) == 8u + 128u * 8u, "Rich UI ends at slot 128");
static_assert(offsetof(nm_abi_table_t, tooltip_set_item_augment_callback) == 8u + 129u * 8u, "Tooltips at slot 129");
static_assert(offsetof(nm_abi_table_t, tooltip_add_item_section) == 8u + 130u * 8u, "Tooltip add at slot 130");
static_assert(offsetof(nm_abi_table_t, affinity_set_router_callback) == 8u + 131u * 8u, "Affinity at slot 131");
static_assert(offsetof(nm_abi_table_t, geal_register_builtin) == 8u + 132u * 8u, "GEAL builtin at slot 132");
static_assert(offsetof(nm_abi_table_t, geal_invoke_function) == 8u + 134u * 8u, "GEAL invoke at slot 134");
static_assert(offsetof(nm_abi_table_t, ruleset_register_native) == 8u + 135u * 8u, "Ruleset native at slot 135");
static_assert(offsetof(nm_abi_table_t, ui_register_custom_control_kind) == 8u + 137u * 8u, "Custom UI at slot 137");
static_assert(offsetof(nm_abi_table_t, ui_unregister_custom_control_kind) == 8u + 138u * 8u, "ABI 0.5.0 ends at slot 138");
static_assert(sizeof(nm_affinity_target_t) == 4u, "nm_affinity_target_t must be 4 bytes");
static_assert(sizeof(nm_affinity_route_result_t) == 32u, "nm_affinity_route_result_t must be 32 bytes");
static_assert(offsetof(nm_affinity_route_result_t, targets) == 16u, "targets at +16");
static_assert(sizeof(nm_native_ruleset_callbacks_t) == 64u, "nm_native_ruleset_callbacks_t must be 64 bytes");
static_assert(offsetof(nm_native_ruleset_callbacks_t, on_created) == 8u, "on_created at +8");
static_assert(offsetof(nm_native_ruleset_callbacks_t, on_area_left) == 56u, "on_area_left at +56");
static_assert(sizeof(nm_custom_ui_control_callbacks_t) == 32u, "nm_custom_ui_control_callbacks_t must be 32 bytes");
static_assert(offsetof(nm_custom_ui_control_callbacks_t, on_created) == 8u, "on_created at +8");
static_assert(offsetof(nm_custom_ui_control_callbacks_t, on_destroyed) == 24u, "on_destroyed at +24");

namespace {

constexpr uint64_t kPhase4UiTokenTag       = 0x4000000000000000ull;
constexpr size_t   kMaxGealBuiltins        = 512u;
constexpr size_t   kMaxCustomUiKinds       = 1024u;
constexpr uint32_t kRulesetSlot6Sentinel   = 0x50u;
constexpr uint32_t kTabEntryStride         = 0x90u;
constexpr uint32_t kComboBoxItemStride     = 0x10u;
constexpr uint32_t kListBoxItemStride      = 0x18u;

// --- Shared global state (atomic fast-paths + mutex-protected registries) ---
std::atomic<nm_build_id_t>  g_p4_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>       g_p4_image_base{0};

std::mutex                    g_p4_cb_mutex;
nm_tooltip_augment_callback_t g_tooltip_cb = nullptr;
void*                         g_tooltip_ud = nullptr;
nm_affinity_route_callback_t  g_affinity_cb = nullptr;
void*                         g_affinity_ud = nullptr;
std::atomic<bool>             g_has_tooltip_cb{false};
std::atomic<bool>             g_has_affinity_cb{false};

// --- Rich UI int-event subscriptions (TabContainer / ComboBox / ListBox) ---
struct UiIntSubEntry {
    uint64_t                   token;
    int32_t                    ctrl_kind;
    void*                      control;
    nm_ui_int_event_callback_t cb;
    void*                      user_data;
};

std::mutex                 g_ui_int_sub_mutex;
std::vector<UiIntSubEntry> g_ui_int_subs;
std::atomic<uint64_t>      g_next_ui_int_token{1};
std::atomic<size_t>        g_ui_int_sub_count{0};

// --- GEAL Builtin Indirection Registry ---
struct GealBuiltinSlot {
    std::atomic<uint64_t>      generation{0};
    uint64_t                   handle = 0;
    std::string                name_utf8;
    std::wstring               name_w;
    uint32_t                   min_args = 0;
    uint32_t                   max_args = 0;
    bool                       has_return = false;
    bool                       installed_in_live_table = false;
    nm_geal_builtin_callback_t cb = nullptr;
    void*                      user_data = nullptr;
};

std::mutex                                  g_geal_mutex;
std::array<GealBuiltinSlot, kMaxGealBuiltins> g_geal_slots;
std::atomic<uint64_t>                       g_next_geal_handle{1};

// --- Native Ruleset Proxy Registry (0x00..0xAE) ---
struct NativeRulesetSlot {
    std::atomic<uint64_t>         generation{0};
    uint64_t                      handle = 0;
    bool                          installed_in_live_table = false;
    nm_native_ruleset_callbacks_t callbacks{};
    void*                         user_data = nullptr;
};

std::mutex                                          g_ruleset_mutex;
std::array<NativeRulesetSlot, NM_RULESET_SLOT_COUNT> g_ruleset_slots;
std::atomic<uint64_t>                               g_next_ruleset_handle{1};

// --- Custom .ui Control Kind Registry ---
struct CustomUiKindSlot {
    std::atomic<uint64_t>            generation{0};
    uint64_t                         handle = 0;
    std::string                      kind_utf8;
    std::wstring                     kind_w;
    bool                             installed_in_live_map = false;
    bool                             unlinking = false;
    size_t                           node_alignment = 0;
    void*                            detached_node = nullptr;
    bool                             key_pending = false;
    nm_custom_ui_control_callbacks_t callbacks{};
    void*                            user_data = nullptr;
};

struct LiveCustomControlRecord {
    size_t   slot_idx;
    uint64_t generation;
};

std::mutex                                         g_custom_ui_mutex;
std::deque<CustomUiKindSlot>                       g_custom_ui_slots;
std::unordered_map<void*, LiveCustomControlRecord> g_live_custom_controls;
std::atomic<uint64_t>                              g_next_custom_ui_handle{1};
std::atomic<size_t>                                g_live_custom_control_count{0};

// --- Verified 3.29.3d free-slot table for rulesets.creator_table (107 free / 68 occupied, #128/#132) ---
constexpr bool is_3293d_free_ruleset_slot(uint32_t id) noexcept {
    if (id <= 0x10u) return true;
    if (id >= 0x12u && id <= 0x3Fu) return true;
    if (id >= 0x41u && id <= 0x45u) return true;
    if (id == 0x47u || id == 0x48u) return true;
    if (id >= 0x4Du && id <= 0x50u) return true;
    if (id >= 0x52u && id <= 0x57u) return true;
    if (id == 0x61u || id == 0x62u) return true;
    if (id >= 0x6Cu && id <= 0x6Eu) return true;
    if (id == 0x71u || id == 0x73u || id == 0x79u || id == 0x7Bu) return true;
    if (id >= 0x80u && id <= 0x84u) return true;
    if (id == 0x8Au || id == 0x8Bu) return true;
    if (id == 0x90u) return true;
    if (id >= 0x92u && id <= 0x96u) return true;
    if (id == 0x9Cu) return true;
    if (id == 0xA3u || id == 0xA9u || id == 0xAAu || id == 0xAEu) return true;
    return false;
}

bool ascii_iequals(const std::string& a, const std::string& b) noexcept {
    if (a.size() != b.size()) return false;
    for (size_t i = 0; i < a.size(); ++i) {
        if (std::tolower(static_cast<unsigned char>(a[i])) !=
            std::tolower(static_cast<unsigned char>(b[i]))) {
            return false;
        }
    }
    return true;
}

bool ptr_readable_p4(const void* p, size_t len) noexcept {
    return nativemods::ptr_readable_cached(p, len);
}

template <typename T>
bool read_mem_p4(const void* base, size_t offset, T& out) noexcept {
    if (!base) return false;
    const auto* addr = static_cast<const uint8_t*>(base) + offset;
    if (!ptr_readable_p4(addr, sizeof(T))) return false;
    std::memcpy(&out, addr, sizeof(T));
    return true;
}

std::wstring utf8_to_wide_p4(const char* s) {
    if (!s || s[0] == '\0') return {};
#if defined(_WIN32)
    const int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, w.data(), n);
    return w;
#else
    std::wstring out;
    const auto* bytes = reinterpret_cast<const unsigned char*>(s);
    for (size_t i = 0; bytes[i] != 0;) {
        uint32_t cp = bytes[i];
        if (cp < 0x80u) {
            ++i;
        } else if ((cp & 0xE0u) == 0xC0u && bytes[i + 1]) {
            cp = ((cp & 0x1Fu) << 6) | (bytes[i + 1] & 0x3Fu);
            i += 2;
        } else if ((cp & 0xF0u) == 0xE0u && bytes[i + 1] && bytes[i + 2]) {
            cp = ((cp & 0x0Fu) << 12) | ((bytes[i + 1] & 0x3Fu) << 6) | (bytes[i + 2] & 0x3Fu);
            i += 3;
        } else {
            ++i;
            cp = '?';
        }
        out.push_back(static_cast<wchar_t>(cp));
    }
    return out;
#endif
}

// --- Native ClientRuleset 9-slot C++ Proxy (used on BOTH live Win64 and unit tests) ---
struct ClientRulesetProxy {
    void**   vtable;
    uint32_t ruleset_id;
    uint32_t pad;
    void*    instance_client;
    uint64_t expected_generation;
};
static_assert(offsetof(ClientRulesetProxy, vtable) == 0x00u, "ClientRuleset+0x00 vtable");
static_assert(offsetof(ClientRulesetProxy, ruleset_id) == 0x08u, "ClientRuleset+0x08 id");
static_assert(offsetof(ClientRulesetProxy, instance_client) == 0x10u, "ClientRuleset+0x10 instance_client");

bool snapshot_ruleset_slot(
    uint32_t                       ruleset_id,
    uint64_t                       expected_gen,
    nm_native_ruleset_callbacks_t& out_cbs,
    void*&                         out_ud) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) return false;
    auto& slot = g_ruleset_slots[ruleset_id];
    if (slot.generation.load(std::memory_order_acquire) != expected_gen) return false;
    std::lock_guard<std::mutex> lock(g_ruleset_mutex);
    if (slot.handle == 0 || slot.generation.load(std::memory_order_acquire) != expected_gen) return false;
    out_cbs = slot.callbacks;
    out_ud = slot.user_data;
    return true;
}

void* NM_CALL ruleset_proxy_slot0_dtor(ClientRulesetProxy* self, uint32_t flags) {
    if (!self) return nullptr;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (work.admitted() && snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) && cbs.on_area_left) {
        struct Ctx {
            nm_ruleset_area_left_cb_t cb;
            uint32_t                  id;
            void*                     ud;
        } ctx{cbs.on_area_left, self->ruleset_id, ud};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->id, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
    if ((flags & 1u) != 0u) {
        delete self;
    }
    return self;
}

void NM_CALL ruleset_proxy_slot1_on_created(ClientRulesetProxy* self) {
    if (!self) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_created) return;
    struct Ctx {
        nm_ruleset_created_cb_t cb;
        uint32_t                id;
        void*                   ic;
        void*                   ud;
    } ctx{cbs.on_created, self->ruleset_id, self->instance_client, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->ic, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void NM_CALL ruleset_proxy_slot2_on_area_entered(ClientRulesetProxy* self, void* local_player) {
    if (!self) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_area_entered) return;

    uint32_t entity_id = 0;
    if (local_player) {
        (void)read_mem_p4(local_player, 0x88u, entity_id);
    }

    struct Ctx {
        nm_ruleset_area_entered_cb_t cb;
        uint32_t                     id;
        uint32_t                     eid;
        void*                        ud;
    } ctx{cbs.on_area_entered, self->ruleset_id, entity_id, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->eid, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

struct MsvcStdString {
    union {
        char  buf[16];
        char* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcStdString) == 32u, "MSVC std::string must be 32 bytes");

void NM_CALL ruleset_proxy_slot3_on_script_event(ClientRulesetProxy* self, void* source_entity, const void* event_name_msvc_str) {
    if (!self) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_script_event) return;

    uint32_t source_id = 0;
    if (source_entity) {
        (void)read_mem_p4(source_entity, 0x88u, source_id);
    }
    std::string ev_name;
    if (event_name_msvc_str && ptr_readable_p4(event_name_msvc_str, sizeof(MsvcStdString))) {
        const auto* ms = static_cast<const MsvcStdString*>(event_name_msvc_str);
        if (ms->size > 0 && ms->size <= 1024u) {
            const char* chars = (ms->cap >= 16u) ? ms->ptr : ms->buf;
            if (chars && ptr_readable_p4(chars, static_cast<size_t>(ms->size))) {
                ev_name.assign(chars, static_cast<size_t>(ms->size));
            }
        }
    }

    struct Ctx {
        nm_ruleset_script_event_cb_t cb;
        uint32_t                     id;
        uint32_t                     src;
        const char*                  name;
        void*                        ud;
    } ctx{cbs.on_script_event, self->ruleset_id, source_id, ev_name.c_str(), ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->src, c->name, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void NM_CALL ruleset_proxy_slot4_on_frame(ClientRulesetProxy* self, float delta_seconds) {
    if (!self) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_frame) return;
    struct Ctx {
        nm_ruleset_frame_cb_t cb;
        uint32_t              id;
        float                 dt;
        void*                 ud;
    } ctx{cbs.on_frame, self->ruleset_id, delta_seconds, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->dt, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void NM_CALL ruleset_proxy_slot5_on_tick(ClientRulesetProxy* self, float fixed_dt) {
    if (!self) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_tick) return;
    struct Ctx {
        nm_ruleset_tick_cb_t cb;
        uint32_t             id;
        float                dt;
        void*                ud;
    } ctx{cbs.on_tick, self->ruleset_id, fixed_dt, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->dt, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

uint32_t NM_CALL ruleset_proxy_slot6_get_sentinel(ClientRulesetProxy* /*self*/) {
    return kRulesetSlot6Sentinel;
}

void NM_CALL ruleset_proxy_slot7_reserved(ClientRulesetProxy* /*self*/) {}

void NM_CALL ruleset_proxy_slot8_deserialise(ClientRulesetProxy* self, const Phase4Services::NativeRulesetBufferView* view) {
    if (!self || !view) return;
    ActiveWork work;
    nm_native_ruleset_callbacks_t cbs{};
    void* ud = nullptr;
    if (!work.admitted() || !snapshot_ruleset_slot(self->ruleset_id, self->expected_generation, cbs, ud) || !cbs.on_ruleset_update) return;

    Phase4Services::NativeRulesetBufferView bv{};
    if (!read_mem_p4(view, 0, bv)) return;
    const uint64_t rem = (bv.position <= bv.length) ? (bv.length - bv.position) : 0ull;
    if (rem > NM_RULESET_MAX_PAYLOAD) return;
    const uint8_t* ptr = (rem > 0 && bv.data) ? (bv.data + bv.position) : nullptr;
    if (rem > 0 && (!ptr || !ptr_readable_p4(ptr, static_cast<size_t>(rem)))) return;

    struct Ctx {
        nm_ruleset_update_cb_t cb;
        uint32_t               id;
        const uint8_t*         data;
        uint32_t               len;
        void*                  ud;
    } ctx{cbs.on_ruleset_update, self->ruleset_id, ptr, static_cast<uint32_t>(rem), ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->id, c->data, c->len, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void* g_ruleset_proxy_vtable[NM_RULESET_VTABLE_SLOTS] = {
    reinterpret_cast<void*>(&ruleset_proxy_slot0_dtor),
    reinterpret_cast<void*>(&ruleset_proxy_slot1_on_created),
    reinterpret_cast<void*>(&ruleset_proxy_slot2_on_area_entered),
    reinterpret_cast<void*>(&ruleset_proxy_slot3_on_script_event),
    reinterpret_cast<void*>(&ruleset_proxy_slot4_on_frame),
    reinterpret_cast<void*>(&ruleset_proxy_slot5_on_tick),
    reinterpret_cast<void*>(&ruleset_proxy_slot6_get_sentinel),
    reinterpret_cast<void*>(&ruleset_proxy_slot7_reserved),
    reinterpret_cast<void*>(&ruleset_proxy_slot8_deserialise),
};

ClientRulesetProxy* allocate_ruleset_proxy(uint32_t ruleset_id, void* instance_client) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) return nullptr;
    const uint64_t gen = g_ruleset_slots[ruleset_id].generation.load(std::memory_order_acquire);
    auto* proxy = new ClientRulesetProxy();
    proxy->vtable = g_ruleset_proxy_vtable;
    proxy->ruleset_id = ruleset_id;
    proxy->pad = 0;
    proxy->instance_client = instance_client;
    proxy->expected_generation = gen;
    return proxy;
}

#if defined(_WIN32)
template <uint32_t RulesetId>
ClientRulesetProxy** NM_CALL ruleset_creator_thunk(ClientRulesetProxy** out_unique_ptr, void* instance_client) {
    if (out_unique_ptr) {
        *out_unique_ptr = allocate_ruleset_proxy(RulesetId, instance_client);
    }
    return out_unique_ptr;
}

using RulesetCreatorThunkFn = ClientRulesetProxy**(NM_CALL*)(ClientRulesetProxy**, void*);

template <size_t... Is>
constexpr std::array<RulesetCreatorThunkFn, sizeof...(Is)> make_ruleset_creator_table(std::index_sequence<Is...>) {
    return {&ruleset_creator_thunk<static_cast<uint32_t>(Is)>...};
}

constexpr auto kRulesetCreatorThunks = make_ruleset_creator_table(std::make_index_sequence<NM_RULESET_SLOT_COUNT>{});
#endif

// --- Guarded callback dispatchers ---
void fire_ui_int_event_guarded(int32_t ctrl_kind, void* control, int32_t value) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!control || g_ui_int_sub_count.load(std::memory_order_acquire) == 0) return;
    std::vector<UiIntSubEntry> matches;
    {
        std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
        for (const auto& s : g_ui_int_subs) {
            if (s.ctrl_kind == ctrl_kind && s.control == control && s.cb != nullptr) {
                matches.push_back(s);
            }
        }
    }
    for (const auto& m : matches) {
        struct Ctx {
            nm_ui_int_event_callback_t cb;
            void*                      ctrl;
            int32_t                    val;
            void*                      ud;
        } ctx{m.cb, control, value, m.user_data};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->ctrl, c->val, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
}

void fire_tooltip_augment_guarded(void* popup_control, const nm_item_snapshot_t* item, int32_t alt_held) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!popup_control || !item || !g_has_tooltip_cb.load(std::memory_order_acquire)) return;
    nm_tooltip_augment_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p4_cb_mutex);
        cb = g_tooltip_cb;
        ud = g_tooltip_ud;
    }
    if (!cb) return;

    struct Ctx {
        nm_tooltip_augment_callback_t cb;
        void*                         popup;
        const nm_item_snapshot_t*     item;
        int32_t                       alt;
        void*                         ud;
    } ctx{cb, popup_control, item, alt_held, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->popup, c->item, c->alt, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

int32_t fire_affinity_route_guarded(
    const nm_item_snapshot_t*   item,
    int32_t                     stash_kind,
    nm_affinity_route_result_t* out_result) {
    ActiveWork work;
    if (!work.admitted()) return 0;
    if (!item || !out_result) return 0;
    std::memset(out_result, 0, sizeof(*out_result));
    out_result->struct_size = sizeof(nm_affinity_route_result_t);
    out_result->action = NM_AFFINITY_ACTION_STOCK;

    if (!g_has_affinity_cb.load(std::memory_order_acquire)) return 0;
    nm_affinity_route_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p4_cb_mutex);
        cb = g_affinity_cb;
        ud = g_affinity_ud;
    }
    if (!cb) return 0;

    struct Ctx {
        nm_affinity_route_callback_t cb;
        const nm_item_snapshot_t*    item;
        int32_t                      kind;
        nm_affinity_route_result_t*  res;
        void*                        ud;
    } ctx{cb, item, stash_kind, out_result, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        return static_cast<int64_t>(c->cb(c->item, c->kind, c->res, c->ud));
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &ctx, &rc, &ex) != NM_OK) {
        return 0;
    }
    if (out_result->target_count > NM_AFFINITY_MAX_TARGETS) {
        out_result->target_count = NM_AFFINITY_MAX_TARGETS;
    }
    return (rc != 0) ? 1 : 0;
}

nm_status_t invoke_geal_slot_guarded(
    size_t       slot_idx,
    uint64_t     expected_gen,
    uint32_t     entity_id,
    const char*  args_json_utf8,
    std::string& out_result) {
    out_result.clear();
    if (slot_idx >= kMaxGealBuiltins) return NM_ERR_NOT_FOUND;
    ActiveWork work;
    if (!work.admitted()) return NM_OK;

    nm_geal_builtin_callback_t cb = nullptr;
    void* ud = nullptr;
    bool has_return = false;
    {
        auto& slot = g_geal_slots[slot_idx];
        if (slot.generation.load(std::memory_order_acquire) != expected_gen) {
            return NM_OK; // Safely no-op when mod has unloaded!
        }
        std::lock_guard<std::mutex> lock(g_geal_mutex);
        if (slot.handle == 0 || slot.generation.load(std::memory_order_acquire) != expected_gen) {
            return NM_OK; // Safely no-op when mod has unloaded!
        }
        cb = slot.cb;
        ud = slot.user_data;
        has_return = slot.has_return;
    }
    if (!cb) return NM_OK;

    std::string buf(4096u, '\0');
    size_t out_len = 0;
    struct Ctx {
        nm_geal_builtin_callback_t cb;
        uint32_t                   entity_id;
        const char*                args_json;
        char*                      out_buf;
        size_t                     out_cap;
        size_t*                    out_len;
        void*                      ud;
    };
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        return static_cast<int64_t>(c->cb(c->entity_id, c->args_json, c->out_buf, c->out_cap, c->out_len, c->ud));
    };
    constexpr size_t kMaxGealResultBytes = 1024u * 1024u;
    int64_t rc = 0;
    nm_exception_info_t ex{};
    for (int attempt = 0; attempt < 9; ++attempt) {
        out_len = 0;
        Ctx ctx{
            cb,
            entity_id,
            args_json_utf8 ? args_json_utf8 : "[]",
            has_return ? buf.data() : nullptr,
            has_return ? buf.size() : 0u,
            &out_len,
            ud,
        };
        const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
        if (st != NM_OK) return st;
        const auto cb_st = static_cast<nm_status_t>(rc);
        if (cb_st == NM_ERR_BUFFER_TOO_SMALL && has_return) {
            if (out_len >= kMaxGealResultBytes) {
                return NM_ERR_BUFFER_TOO_SMALL;
            }
            if (buf.size() < kMaxGealResultBytes) {
                const size_t wanted = out_len + 1u;
                const size_t doubled = (buf.size() <= kMaxGealResultBytes / 2u)
                    ? (buf.size() * 2u)
                    : kMaxGealResultBytes;
                const size_t next_cap = std::min<size_t>(std::max<size_t>(wanted, doubled), kMaxGealResultBytes);
                if (next_cap > buf.size()) {
                    buf.assign(next_cap, '\0');
                    continue;
                }
            }
        }
        if (cb_st == NM_OK && has_return) {
            if (out_len > 0 && out_len < buf.size()) {
                out_result.assign(buf.data(), out_len);
            } else if (buf[0] != '\0') {
                out_result.assign(buf.c_str());
            }
        }
        return cb_st;
    }
    return static_cast<nm_status_t>(rc);
}

// geal.builtin_register_entry (0x141de9780) executes `movaps xmm0, XMMWORD PTR [rdi]`
// at 0x141de9858 and 0x141de9870, requiring `begin` to be 16-byte aligned!
struct alignas(16) GealBuiltinEntry {
    const wchar_t* name;
    void*          factory;
};
static_assert(sizeof(GealBuiltinEntry) == 16u, "GealBuiltinEntry must be 16 bytes");
static_assert(alignof(GealBuiltinEntry) == 16u, "GealBuiltinEntry must be 16-byte aligned for movaps");

struct alignas(16) GealRegisterCtx {
    GealBuiltinEntry entry;
    uint64_t         reg_addr;
};
static_assert(alignof(GealRegisterCtx) == 16u, "GealRegisterCtx must be 16-byte aligned");
static_assert(offsetof(GealRegisterCtx, entry) % 16u == 0u, "GealRegisterCtx::entry must be 16-byte aligned for movaps");

#if defined(_WIN32)

// --- Win32 live helpers ---
struct MsvcWString {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcWString) == 32u, "MSVC std::wstring must be 32 bytes");

struct alignas(16) ImageHandle16 {
    uint64_t vtable;
    void*    img_obj;
};
static_assert(sizeof(ImageHandle16) == 16u, "ImageHandle must be 16 bytes");
static_assert(alignof(ImageHandle16) == 16u, "ImageHandle must be 16-byte aligned");

struct MsvcStdFunc64 {
    uint8_t storage[0x38];
    void*   impl;
};
static_assert(sizeof(MsvcStdFunc64) == 0x40u, "MSVC std::function must be 0x40 bytes");

struct GealFuncWrapper {
    MsvcStdFunc64 fn;
    uint8_t       has_return;
    uint8_t       pad0[7];
    uint32_t      return_type_tag;
    uint32_t      pad1;
};
static_assert(sizeof(GealFuncWrapper) == 0x50u, "GealFuncWrapper must be 0x50 bytes");
static_assert(offsetof(GealFuncWrapper, has_return) == 0x40u, "has_return at +0x40");
static_assert(offsetof(GealFuncWrapper, return_type_tag) == 0x48u, "return_type_tag at +0x48");

struct GealValueRaw {
    uint8_t data[0x20];
    int8_t  tag;
    uint8_t pad[7];
};
static_assert(sizeof(GealValueRaw) == 0x28u, "GealValue must be 0x28 bytes");

struct GealValueVectorRaw {
    GealValueRaw* begin;
    GealValueRaw* end;
    GealValueRaw* cap;
    GealValueRaw  inline0;
};
static_assert(sizeof(GealValueVectorRaw) == 0x40u, "GealValueVector must be 0x40 bytes");

struct GealArgSpan {
    const uint8_t* begin;
    const uint8_t* end;
};

struct MsvcVectorRaw {
    uint8_t* begin;
    uint8_t* end;
    uint8_t* cap;
};

size_t off_or_p4(nm_build_id_t bid, std::string_view name, size_t fallback) noexcept {
    if (bid != NM_BUILD_UNKNOWN && bid != NM_BUILD_SYNTHETIC) {
        if (const EmbeddedOffset* o = find_offset(bid, name)) {
            return o->offset;
        }
    }
    return fallback;
}

uint64_t sym_addr_p4(nm_build_id_t bid, uint64_t base, std::string_view name) noexcept {
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return 0;
    const EmbeddedSymbol* s = find_symbol(bid, name);
    if (!s || s->rva == 0 || s->status == NM_SYM_STATUS_UNVERIFIED) return 0;
    return base + s->rva;
}

std::string wide_to_utf8_p4(const wchar_t* ptr, size_t len) {
    if (!ptr || len == 0 || len > 8192u) return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
}

std::string read_c_wstr_p4(const wchar_t* ptr) {
    if (!ptr || !ptr_readable_p4(ptr, sizeof(wchar_t))) return {};
    size_t len = 0;
    while (len < 1024u && ptr_readable_p4(ptr + len, sizeof(wchar_t)) && ptr[len] != L'\0') {
        ++len;
    }
    return wide_to_utf8_p4(ptr, len);
}

void init_msvc_ws_unguarded(nm_build_id_t bid, uint64_t base, MsvcWString& ws, const std::wstring& src) {
    std::memset(&ws, 0, sizeof(ws));
    ws.cap = 7;
    if (src.empty()) return;
    const uint64_t assign_addr = sym_addr_p4(bid, base, "runtime.wstring_assign");
    if (assign_addr != 0) {
        using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        reinterpret_cast<AssignFn>(static_cast<uintptr_t>(assign_addr))(
            &ws, src.c_str(), static_cast<uint64_t>(src.size()));
    } else if (src.size() <= 7u) {
        std::memcpy(ws.buf, src.data(), src.size() * sizeof(wchar_t));
        ws.buf[src.size()] = L'\0';
        ws.size = src.size();
    }
}

bool destroy_msvc_ws_unguarded(nm_build_id_t bid, uint64_t base, MsvcWString& ws) {
    const uint64_t dtor = sym_addr_p4(bid, base, "runtime.wstring_destroy");
    if (dtor != 0) {
        using DtorFn = void(NM_CALL*)(void*);
        reinterpret_cast<DtorFn>(static_cast<uintptr_t>(dtor))(&ws);
        return true;
    }
    return ws.cap < 8u;
}

void attach_child_unguarded(nm_build_id_t bid, uint64_t base, void* parent, void* child) {
    if (!parent || !child) return;
    const uint64_t add_addr = sym_addr_p4(bid, base, "ui.add_child");
    if (add_addr == 0) return;
    const size_t children_off = off_or_p4(bid, "ui.control.children_container", 0xB8u);
    const size_t begin_off    = off_or_p4(bid, "ui.control.children_begin", 0xC0u);
    const size_t end_off      = off_or_p4(bid, "ui.control.children_end", 0xC8u);

    uint8_t* begin = nullptr;
    uint8_t* end = nullptr;
    uint64_t count = 0;
    if (read_mem_p4(parent, begin_off, begin) && read_mem_p4(parent, end_off, end) &&
        begin && end && end >= begin) {
        count = static_cast<uint64_t>(end - begin) / sizeof(void*);
    }
    using AddChildFn = void(NM_CALL*)(void*, uint64_t, void*);
    reinterpret_cast<AddChildFn>(static_cast<uintptr_t>(add_addr))(
        static_cast<uint8_t*>(parent) + children_off, count, child);
}

// Factory-created controls (Label, Picture, Button, ...) on 3.29.3d leave Control::max_size at (0, 0),
// so Control::SetSize clamps every requested size to 0. Frame's constructor initializes max_size to FLT_MAX;
// do the same for dynamically created factory controls so Host CreateControl/SetSize works.
void init_dynamic_control_bounds_unguarded(void* ctrl) {
    if (!ctrl || !ptr_readable_p4(ctrl, 0x298u)) return;
    constexpr uint32_t kFloatMaxBits = 0x7f7fffffu;
    constexpr uint32_t kZero = 0u;
    std::memcpy(static_cast<uint8_t*>(ctrl) + 0x278u, &kFloatMaxBits, sizeof(kFloatMaxBits));
    std::memcpy(static_cast<uint8_t*>(ctrl) + 0x27cu, &kFloatMaxBits, sizeof(kFloatMaxBits));
    std::memcpy(static_cast<uint8_t*>(ctrl) + 0x270u, &kZero, sizeof(kZero));
    std::memcpy(static_cast<uint8_t*>(ctrl) + 0x274u, &kZero, sizeof(kZero));
    // Label enables auto-width/auto-height in its constructor (+0x294 bits 0/1); clear them so explicit
    // Host SetSize is honored instead of the label collapsing back to zero before its text is laid out.
    static_cast<uint8_t*>(ctrl)[0x294u] &= static_cast<uint8_t>(~0x03u);
}

// --- Runtime control font binding (native .ui Style/font face resolution) ---
// The game keeps a base Control text style at Control+0x170 (0x48 bytes: wstring font/family name,
// uint16 font_size at +0x20, ...); Label copies it into its text component when the style is applied.
struct FontWStringView {
    const wchar_t* ptr;
    uint64_t       len;
};
static_assert(sizeof(FontWStringView) == 16u, "WStringView must be 16 bytes");

struct UiFontNameParts {
    std::wstring fontSet;
    std::wstring face;
    bool         valid = false;
};

std::wstring trim_wide_p4(const std::wstring& in) {
    size_t a = 0;
    size_t b = in.size();
    while (a < b && std::iswspace(in[a])) ++a;
    while (b > a && std::iswspace(in[b - 1])) --b;
    return in.substr(a, b - a);
}

bool starts_with_ci_p4(const std::wstring& s, const wchar_t* prefix) {
    const size_t n = std::wcslen(prefix);
    if (s.size() < n) return false;
    for (size_t i = 0; i < n; ++i) {
        if (std::towlower(s[i]) != std::towlower(prefix[i])) return false;
    }
    return true;
}

UiFontNameParts parse_font_name_p4(const std::wstring& raw) {
    UiFontNameParts out;
    std::wstring s = trim_wide_p4(raw);
    if (s.empty()) return out;
    size_t pos = 0;
    if (starts_with_ci_p4(s, L"Fonts") &&
        (s.size() == 5 || s[5] == L'.' || s[5] == L'[' || std::iswspace(s[5]))) {
        pos = 5;
        while (pos < s.size() && std::iswspace(s[pos])) ++pos;
        if (pos < s.size() && s[pos] == L'[') {
            const size_t close = s.find(L']', pos + 1);
            if (close == std::wstring::npos) return out;
            std::wstring inner = trim_wide_p4(s.substr(pos + 1, close - pos - 1));
            if (inner.size() >= 2 && ((inner.front() == L'"' && inner.back() == L'"') ||
                                      (inner.front() == L'\'' && inner.back() == L'\''))) {
                inner = inner.substr(1, inner.size() - 2);
            }
            if (inner.empty()) return out;
            out.fontSet = inner;
            pos = close + 1;
            while (pos < s.size() && std::iswspace(s[pos])) ++pos;
        }
        if (pos >= s.size() || s[pos] != L'.') return out;
        ++pos;
        out.face = trim_wide_p4(s.substr(pos));
        out.valid = !out.face.empty();
        return out;
    }
    out.face = s;
    out.valid = !out.face.empty();
    return out;
}

// Walks a FontSet scope's inheritance chain (+0x120 -> struct{next@+8, map@+0x10}).
// Returns an explicitly declared face only; the last-resort embedded face at +0x20 is not treated as a hit.
void* find_inherited_font_face_unguarded(uint64_t map_find_addr, void* chain,
                                         const FontWStringView& face_view) {
    using MapFindFn = void*(NM_CALL*)(void*, const FontWStringView*);
    uint8_t* scope = static_cast<uint8_t*>(chain);
    for (int depth = 0; scope != nullptr && depth < 64; ++depth) {
        if (!ptr_readable_p4(scope, 0x20u)) return nullptr;
        uint8_t* map_obj = scope + 0x10u;
        void* map_end = nullptr;
        std::memcpy(&map_end, map_obj, sizeof(map_end));
        void* node = reinterpret_cast<MapFindFn>(static_cast<uintptr_t>(map_find_addr))(map_obj, &face_view);
        if (node != nullptr && node != map_end) {
            void* face = static_cast<uint8_t*>(node) + 0x40u;
            return ptr_readable_p4(face, 0x30u) ? face : nullptr;
        }
        void* next = nullptr;
        std::memcpy(&next, scope + 0x8u, sizeof(next));
        scope = static_cast<uint8_t*>(next);
    }
    return nullptr;
}

void* lookup_font_face_unguarded(nm_build_id_t bid, uint64_t base, const UiFontNameParts& parts, bool& found) {
    found = false;
    if (!parts.valid || base == 0) return nullptr;
    const uint64_t font_mgr_addr = sym_addr_p4(bid, base, "ui.font_manager_global");
    const uint64_t set_map_find_addr = sym_addr_p4(bid, base, "ui.font_set_map_find");
    const uint64_t map_find_addr = sym_addr_p4(bid, base, "ui.font_face_map_find");
    if (font_mgr_addr == 0 || set_map_find_addr == 0 || map_find_addr == 0) return nullptr;
    uint8_t* mgr = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(font_mgr_addr));
    if (!ptr_readable_p4(mgr, 0x368u)) return nullptr;
    uint8_t* set_base = mgr;
    if (!parts.fontSet.empty()) {
        // Strict named FontSet lookup in FontManager+0x358 (std::map<wstring, FontSet*>):
        // miss returns the map sentinel; hit stores the node; the value is FontSet* at node+0x40.
        FontWStringView set_view{parts.fontSet.c_str(), parts.fontSet.size()};
        uint8_t* set_map = mgr + 0x358u;
        void* map_end = nullptr;
        std::memcpy(&map_end, set_map, sizeof(map_end));
        void* node = nullptr;
        using SetMapFindFn = void*(NM_CALL*)(void*, void*, const FontWStringView*);
        reinterpret_cast<SetMapFindFn>(static_cast<uintptr_t>(set_map_find_addr))(set_map, &node, &set_view);
        if (node == nullptr || node == map_end) return nullptr;
        void* set_ptr = nullptr;
        std::memcpy(&set_ptr, static_cast<uint8_t*>(node) + 0x40u, sizeof(set_ptr));
        if (set_ptr == nullptr) return nullptr;
        set_base = static_cast<uint8_t*>(set_ptr);
    }
    if (!ptr_readable_p4(set_base, 0x140u)) return nullptr;
    FontWStringView face_view{parts.face.c_str(), parts.face.size()};
    uint8_t* face_map = set_base + 0x128u;
    void* face_map_end = nullptr;
    std::memcpy(&face_map_end, face_map, sizeof(face_map_end));
    using MapFindFn = void*(NM_CALL*)(void*, const FontWStringView*);
    void* node = reinterpret_cast<MapFindFn>(static_cast<uintptr_t>(map_find_addr))(face_map, &face_view);
    if (node != nullptr && node != face_map_end) {
        void* face = static_cast<uint8_t*>(node) + 0x40u;
        if (!ptr_readable_p4(face, 0x30u)) return nullptr;
        found = true;
        return face;
    }
    void* fallback_chain = nullptr;
    std::memcpy(&fallback_chain, set_base + 0x120u, sizeof(fallback_chain));
    if (fallback_chain != nullptr) {
        void* face = find_inherited_font_face_unguarded(map_find_addr, fallback_chain, face_view);
        if (face != nullptr) {
            found = true;
            return face;
        }
    }
    return nullptr;
}

// Applies a native font style to any Control. `fontSize == 0` keeps the face's default point size.
bool apply_font_style_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                                const UiFontNameParts& parts, uint32_t font_size) {
    if (!control || !ptr_readable_p4(control, 0x280u)) return false;
    bool found = false;
    void* face = lookup_font_face_unguarded(bid, base, parts, found);
    if (!found || face == nullptr) return false;
    const uint64_t from_face_addr = sym_addr_p4(bid, base, "ui.font_style_from_face");
    const uint64_t finalize_addr = sym_addr_p4(bid, base, "ui.font_style_finalize");
    const uint64_t set_style_addr = sym_addr_p4(bid, base, "ui.control_set_style");
    const uint64_t wstring_dtor = sym_addr_p4(bid, base, "runtime.wstring_destroy");
    if (from_face_addr == 0 || finalize_addr == 0 || set_style_addr == 0 || wstring_dtor == 0) return false;

    alignas(16) uint8_t raw_style[0x40] = {};
    // Empty MSVC std::wstring (SSO cap 7) and neutral font scale.
    const uint64_t sso_cap = 7u;
    std::memcpy(raw_style + 0x18u, &sso_cap, sizeof(sso_cap));
    const float scale = 1.0f;
    std::memcpy(raw_style + 0x28u, &scale, sizeof(scale));

    using FromFaceFn = void*(NM_CALL*)(void*, const void*);
    reinterpret_cast<FromFaceFn>(static_cast<uintptr_t>(from_face_addr))(raw_style, face);
    if (font_size > 0u) {
        const uint16_t size_clamped = static_cast<uint16_t>(std::min<uint32_t>(font_size, 0xFFFFu));
        std::memcpy(raw_style + 0x20u, &size_clamped, sizeof(size_clamped));
    }

    alignas(16) uint8_t final_style[0x48] = {};
    using FinalizeFn = void*(NM_CALL*)(void*, void*);
    reinterpret_cast<FinalizeFn>(static_cast<uintptr_t>(finalize_addr))(final_style, raw_style);

    using SetStyleFn = void(NM_CALL*)(void*, const void*);
    reinterpret_cast<SetStyleFn>(static_cast<uintptr_t>(set_style_addr))(control, final_style);

    void* atlas = nullptr;
    std::memcpy(&atlas, final_style + 0x40u, sizeof(atlas));
    if (atlas != nullptr) {
        auto* refcount = reinterpret_cast<int32_t*>(static_cast<uint8_t*>(atlas) + 0x3cu);
        std::atomic_ref<int32_t>(*refcount).fetch_sub(1, std::memory_order_acq_rel);
    }
    using WStringDtorFn = void(NM_CALL*)(void*);
    reinterpret_cast<WStringDtorFn>(static_cast<uintptr_t>(wstring_dtor))(final_style);
    return true;
}

void init_dynamic_label_font_unguarded(nm_build_id_t bid, uint64_t base, void* ctrl) {
    if (!ctrl || !ptr_readable_p4(ctrl, 0x280u)) return;
    const uint64_t lbl_vt = sym_addr_p4(bid, base, "ui.vtable_label");
    void* vt = nullptr;
    if (lbl_vt == 0 || !read_mem_p4(ctrl, 0, vt) || !vt ||
        reinterpret_cast<uint64_t>(vt) != lbl_vt) {
        return;
    }
    uint16_t current_size = 0;
    std::memcpy(&current_size, static_cast<uint8_t*>(ctrl) + 0x190u, sizeof(current_size));
    if (current_size != 0u) return; // .ui properties or an explicit font already configured the style.
    UiFontNameParts default_normal;
    default_normal.face = L"Normal";
    default_normal.valid = true;
    (void)apply_font_style_unguarded(bid, base, ctrl, default_normal, 0u);
}

// --- Runtime styling helpers (colors, button state images, native text measurement) ---
bool set_style_color_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                               int32_t color_slot, uint32_t rgba_0xrrggbbaa) {
    if (!control || !ptr_readable_p4(control, 0x10u)) return false;
    size_t vtable_slot = 0;
    switch (color_slot) {
        case NM_UI_COLOR_BACKGROUND: vtable_slot = 0x08u; break;
        case NM_UI_COLOR_BORDER:     vtable_slot = 0x20u; break;
        case NM_UI_COLOR_FOREGROUND: vtable_slot = 0x18u; break;
        case NM_UI_COLOR_OUTLINE:    vtable_slot = 0x48u; break;
        case NM_UI_COLOR_GLOW:       vtable_slot = 0x38u; break;
        default: return false;
    }
    (void)bid;
    (void)base;
    void* ctrl_vt = nullptr;
    if (!read_mem_p4(control, 0, ctrl_vt) || !ctrl_vt || !ptr_readable_p4(ctrl_vt, 0x18u)) return false;
    uint64_t get_style_addr = 0;
    std::memcpy(&get_style_addr, static_cast<uint8_t*>(ctrl_vt) + 0x10u, sizeof(get_style_addr));
    if (!get_style_addr) return false;
    using GetStyleFn = void*(NM_CALL*)(void*);
    void* style = reinterpret_cast<GetStyleFn>(static_cast<uintptr_t>(get_style_addr))(control);
    if (!style || !ptr_readable_p4(style, 0x10u)) return false;
    void* style_vt = nullptr;
    if (!read_mem_p4(style, 0, style_vt) || !style_vt || !ptr_readable_p4(style_vt, vtable_slot + sizeof(void*))) {
        return false;
    }
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(style_vt) + vtable_slot, sizeof(setter_addr));
    if (!setter_addr) return false;
    // Engine .ui colors are packed 0xAARRGGBB; the SDK uses 0xRRGGBBAA.
    const uint32_t native_color = (rgba_0xrrggbbaa << 24) | (rgba_0xrrggbbaa >> 8);
    using SetColorFn = void(NM_CALL*)(void*, uint32_t);
    reinterpret_cast<SetColorFn>(static_cast<uintptr_t>(setter_addr))(style, native_color);
    return true;
}

bool set_button_state_image_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                                      int32_t state, const std::wstring& path_w) {
    if (!control || state < 0 || state > 2) return false;
    void* ctrl_vt = nullptr;
    if (!read_mem_p4(control, 0, ctrl_vt) || !ctrl_vt || !ptr_readable_p4(ctrl_vt, 0x10u)) return false;
    uint64_t get_iface_addr = 0;
    std::memcpy(&get_iface_addr, ctrl_vt, sizeof(get_iface_addr));
    if (!get_iface_addr) return false;
    using GetIfaceFn = void*(NM_CALL*)(void*);
    void* iface = reinterpret_cast<GetIfaceFn>(static_cast<uintptr_t>(get_iface_addr))(control);
    if (!iface || !ptr_readable_p4(iface, 0x10u)) return false;
    void* iface_vt = nullptr;
    if (!read_mem_p4(iface, 0, iface_vt) || !iface_vt || !ptr_readable_p4(iface_vt, 0x10u)) return false;
    uint64_t set_image_addr = 0;
    std::memcpy(&set_image_addr, static_cast<uint8_t*>(iface_vt) + 0x08u, sizeof(set_image_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, "ui.button_style_set_image");
    if (expected_addr == 0 || set_image_addr != expected_addr) return false;
    FontWStringView view{path_w.c_str(), path_w.size()};
    using SetImageFn = void(NM_CALL*)(void*, uint8_t, const FontWStringView*);
    reinterpret_cast<SetImageFn>(static_cast<uintptr_t>(set_image_addr))(
        iface, static_cast<uint8_t>(state), &view);
    return true;
}

bool set_text_align_unguarded(nm_build_id_t bid, uint64_t base, void* control, int32_t align) {
    if (!control || align < 0 || align > 8) return false;
    void* ctrl_vt = nullptr;
    if (!read_mem_p4(control, 0, ctrl_vt) || !ctrl_vt || !ptr_readable_p4(ctrl_vt, 0x30u)) return false;
    uint64_t get_iface_addr = 0;
    std::memcpy(&get_iface_addr, static_cast<uint8_t*>(ctrl_vt) + 0x28u, sizeof(get_iface_addr));
    if (!get_iface_addr) return false;
    using GetIfaceFn = void*(NM_CALL*)(void*);
    void* iface = reinterpret_cast<GetIfaceFn>(static_cast<uintptr_t>(get_iface_addr))(control);
    if (!iface || !ptr_readable_p4(iface, 0x10u)) return false;
    void* iface_vt = nullptr;
    if (!read_mem_p4(iface, 0, iface_vt) || !iface_vt || !ptr_readable_p4(iface_vt, 0x20u)) return false;
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(iface_vt) + 0x18u, sizeof(setter_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, "ui.label_set_text_align");
    if (expected_addr == 0 || setter_addr != expected_addr) return false;
    using SetAlignFn = void(NM_CALL*)(void*, uint8_t);
    reinterpret_cast<SetAlignFn>(static_cast<uintptr_t>(setter_addr))(iface, static_cast<uint8_t>(align));
    return true;
}

bool set_style_image_slot_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                                    size_t vtable_slot, const char* expected_symbol,
                                    const std::wstring& path_w, bool clear) {
    if (!control || !ptr_readable_p4(control, 0x10u)) return false;
    void* ctrl_vt = nullptr;
    if (!read_mem_p4(control, 0, ctrl_vt) || !ctrl_vt || !ptr_readable_p4(ctrl_vt, 0x18u)) return false;
    uint64_t get_style_addr = 0;
    std::memcpy(&get_style_addr, static_cast<uint8_t*>(ctrl_vt) + 0x10u, sizeof(get_style_addr));
    if (!get_style_addr) return false;
    using GetStyleFn = void*(NM_CALL*)(void*);
    void* style = reinterpret_cast<GetStyleFn>(static_cast<uintptr_t>(get_style_addr))(control);
    if (!style || !ptr_readable_p4(style, 0x10u)) return false;
    void* style_vt = nullptr;
    if (!read_mem_p4(style, 0, style_vt) || !style_vt || !ptr_readable_p4(style_vt, vtable_slot + sizeof(void*))) {
        return false;
    }
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(style_vt) + vtable_slot, sizeof(setter_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, expected_symbol);
    if (expected_addr == 0 || setter_addr != expected_addr) return false;

    if (vtable_slot == 0x58u) {
        const uint64_t from_path_addr = sym_addr_p4(bid, base, "ui.image_handle_from_path");
        const uint64_t rel_addr = sym_addr_p4(bid, base, "ui.image_handle_release");
        const uint64_t img_vt = sym_addr_p4(bid, base, "ui.vtable_image_handle");
        if (from_path_addr == 0 || rel_addr == 0 || img_vt == 0) return false;
        ImageHandle16 h{img_vt, nullptr};
        if (!clear) {
            using FromPathFn = ImageHandle16*(NM_CALL*)(ImageHandle16*, const wchar_t*);
            reinterpret_cast<FromPathFn>(static_cast<uintptr_t>(from_path_addr))(&h, path_w.c_str());
        }
        using SetImageFn = void(NM_CALL*)(void*, ImageHandle16*);
        reinterpret_cast<SetImageFn>(static_cast<uintptr_t>(setter_addr))(style, &h);
        if (h.img_obj != nullptr) {
            using ReleaseFn = void(NM_CALL*)(void*);
            reinterpret_cast<ReleaseFn>(static_cast<uintptr_t>(rel_addr))(h.img_obj);
        }
        return true;
    }
    return false;
}

struct alignas(16) BorderImages8 {
    ImageHandle16 images[8];
    float param0;
    float param1;
    uint8_t flag;
    uint8_t pad[7];
};
static_assert(sizeof(BorderImages8) == 0x90u, "BorderImages8 layout must match the engine border descriptor");

bool set_border_sprites_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                                  const std::vector<std::wstring>&paths, bool clear_all) {
    if (!control || !ptr_readable_p4(control, 0x10u)) return false;
    void* ctrl_vt = nullptr;
    if (!read_mem_p4(control, 0, ctrl_vt) || !ctrl_vt || !ptr_readable_p4(ctrl_vt, 0x18u)) return false;
    uint64_t get_style_addr = 0;
    std::memcpy(&get_style_addr, static_cast<uint8_t*>(ctrl_vt) + 0x10u, sizeof(get_style_addr));
    if (!get_style_addr) return false;
    using GetStyleFn = void*(NM_CALL*)(void*);
    void* style = reinterpret_cast<GetStyleFn>(static_cast<uintptr_t>(get_style_addr))(control);
    if (!style || !ptr_readable_p4(style, 0x10u)) return false;
    void* style_vt = nullptr;
    if (!read_mem_p4(style, 0, style_vt) || !style_vt || !ptr_readable_p4(style_vt, 0x98u)) return false;
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(style_vt) + 0x90u, sizeof(setter_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, "ui.style_set_border_images");
    if (expected_addr == 0 || setter_addr != expected_addr) return false;

    const uint64_t from_path_addr = sym_addr_p4(bid, base, "ui.image_handle_from_path");
    const uint64_t rel_addr = sym_addr_p4(bid, base, "ui.image_handle_release");
    const uint64_t img_vt = sym_addr_p4(bid, base, "ui.vtable_image_handle");
    if (from_path_addr == 0 || rel_addr == 0 || img_vt == 0) return false;

    BorderImages8 desc{};
    desc.param0 = 0.0f;
    desc.param1 = 0.0f;
    desc.flag = 0u;
    for (size_t i = 0; i < 8u; ++i) desc.images[i] = ImageHandle16{img_vt, nullptr};
    if (!clear_all) {
        using FromPathFn = ImageHandle16*(NM_CALL*)(ImageHandle16*, const wchar_t*);
        for (size_t i = 0; i < 8u; ++i) {
            const size_t src_index = paths.size() == 1u ? 0u : i;
            if (src_index >= paths.size() || paths[src_index].empty()) continue;
            reinterpret_cast<FromPathFn>(static_cast<uintptr_t>(from_path_addr))(
                &desc.images[i], paths[src_index].c_str());
        }
    }
    using SetBorderFn = void(NM_CALL*)(void*, BorderImages8*);
    reinterpret_cast<SetBorderFn>(static_cast<uintptr_t>(setter_addr))(style, &desc);
    using ReleaseFn = void(NM_CALL*)(void*);
    for (size_t i = 0; i < 8u; ++i) {
        if (desc.images[i].img_obj != nullptr) {
            reinterpret_cast<ReleaseFn>(static_cast<uintptr_t>(rel_addr))(desc.images[i].img_obj);
            desc.images[i].img_obj = nullptr;
        }
    }
    return true;
}

bool set_auto_size_unguarded(nm_build_id_t bid, uint64_t base, void* control, bool auto_w, bool auto_h) {
    if (!control || !ptr_readable_p4(control, 0x10u)) return false;
    const size_t layout_off = off_or_p4(bid, "ui.control.layout", 0x220u);
    void* layout = static_cast<uint8_t*>(control) + layout_off;
    if (!ptr_readable_p4(layout, sizeof(void*))) return false;
    void* layout_vt = nullptr;
    if (!read_mem_p4(layout, 0, layout_vt) || !layout_vt || !ptr_readable_p4(layout_vt, 0x20u)) return false;
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(layout_vt) + 0x18u, sizeof(setter_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, "ui.layout_set_auto_size");
    if (expected_addr == 0 || setter_addr != expected_addr) return false;
    using SetAutoSizeFn = void(NM_CALL*)(void*, uint8_t, uint8_t);
    reinterpret_cast<SetAutoSizeFn>(static_cast<uintptr_t>(setter_addr))(
        layout, static_cast<uint8_t>(auto_w ? 1u : 0u), static_cast<uint8_t>(auto_h ? 1u : 0u));
    return true;
}

bool textbox_set_empty_text_unguarded(nm_build_id_t bid, uint64_t base, void* control, const std::wstring& text_w) {
    if (!control || !ptr_readable_p4(control, 0x710u)) return false;
    const size_t input_off = off_or_p4(bid, "ui.textbox.text_input_interface", 0x6b8u);
    void* iface = static_cast<uint8_t*>(control) + input_off;
    void* iface_vt = nullptr;
    if (!read_mem_p4(iface, 0, iface_vt) || !iface_vt || !ptr_readable_p4(iface_vt, 0x50u)) return false;
    uint64_t setter_addr = 0;
    std::memcpy(&setter_addr, static_cast<uint8_t*>(iface_vt) + 0x48u, sizeof(setter_addr));
    const uint64_t expected_addr = sym_addr_p4(bid, base, "ui.textbox_set_empty_text");
    if (expected_addr == 0 || setter_addr != expected_addr) return false;
    const uint64_t assign_addr = sym_addr_p4(bid, base, "runtime.wstring_assign");
    if (assign_addr == 0) return false;
    alignas(16) MsvcWString ws{};
    ws.cap = 7u;
    using AssignFn = void*(NM_CALL*)(MsvcWString*, const wchar_t*, uint64_t);
    reinterpret_cast<AssignFn>(static_cast<uintptr_t>(assign_addr))( &ws, text_w.c_str(), static_cast<uint64_t>(text_w.size()));
    using SetEmptyFn = void(NM_CALL*)(void*, MsvcWString*);
    reinterpret_cast<SetEmptyFn>(static_cast<uintptr_t>(setter_addr))(iface, &ws);
    return true;
}

bool measure_text_unguarded(nm_build_id_t bid, uint64_t base, void* control,
                            const std::wstring& text_w, float& out_w, float& out_h) {
    if (!control || !ptr_readable_p4(control, 0x1e0u)) return false;
    if (!ptr_readable_p4(static_cast<uint8_t*>(control) + 0x170u, 0x48u)) return false;
    const uint64_t factory_addr = sym_addr_p4(bid, base, "ui.label_factory");
    const uint64_t set_style_addr = sym_addr_p4(bid, base, "ui.control_set_style");
    const uint64_t update_addr = sym_addr_p4(bid, base, "ui.label_update_layout");
    const uint64_t release_addr = sym_addr_p4(bid, base, "ui.control_release_or_destroy");
    if (factory_addr == 0 || set_style_addr == 0 || update_addr == 0 || release_addr == 0) return false;
    using FactoryFn = void*(NM_CALL*)(void*);
    void* temp = reinterpret_cast<FactoryFn>(static_cast<uintptr_t>(factory_addr))(nullptr);
    if (!temp) return false;
    bool ok = false;
    if (ptr_readable_p4(temp, 0x6b8u)) {
        using SetStyleFn = void(NM_CALL*)(void*, const void*);
        reinterpret_cast<SetStyleFn>(static_cast<uintptr_t>(set_style_addr))(
            temp, static_cast<const uint8_t*>(control) + 0x170u);
        uint8_t* sub = static_cast<uint8_t*>(temp) + 0x298u;
        void** svt = nullptr;
        if (read_mem_p4(sub, 0, svt) && svt && ptr_readable_p4(svt, 3u * sizeof(void*)) && svt[2]) {
            alignas(16) MsvcWString ws{};
            init_msvc_ws_unguarded(bid, base, ws, text_w);
            using SetTextFn = void(NM_CALL*)(void*, void*);
            // Label text interface SetText takes std::wstring by value and destroys ws internally.
            reinterpret_cast<SetTextFn>(svt[2])(sub, &ws);
            using UpdateLayoutFn = void(NM_CALL*)(void*);
            reinterpret_cast<UpdateLayoutFn>(static_cast<uintptr_t>(update_addr))(temp);
            float w = 0.0f;
            float h = 0.0f;
            if (read_mem_p4(temp, 0x670u, w) && read_mem_p4(temp, 0x674u, h) &&
                std::isfinite(w) && std::isfinite(h) && w >= 0.0f && h >= 0.0f) {
                out_w = w;
                out_h = h;
                ok = true;
            }
        }
    }
    using ReleaseFn = void(NM_CALL*)(void*);
    reinterpret_cast<ReleaseFn>(static_cast<uintptr_t>(release_addr))(temp);
    return ok;
}

// Read-only lookup of a stock/registered .ui control factory in g_uiControlFactoryMap (MSVC std::map RB-tree)
// followed by invoking its std::function. Traverses the tree without calling operator[] so missing names or
// unqualified prefix probes never insert empty nodes into the game's global factory map.
void* call_map_factory_unguarded(nm_build_id_t bid, uint64_t base, const wchar_t* type_name) {
    if (!type_name || type_name[0] == L'\0') return nullptr;
    const uint64_t get_map = sym_addr_p4(bid, base, "ui.control_factory_map_get");
    if (get_map == 0) return nullptr;
    using PoolFn     = void*(NM_CALL*)();
    using Create1Fn  = void*(NM_CALL*)(void*);
    void* map = reinterpret_cast<PoolFn>(static_cast<uintptr_t>(get_map))();
    if (!map || !ptr_readable_p4(map, sizeof(void*))) return nullptr;

    void* head = nullptr;
    if (!read_mem_p4(map, 0, head) || !head || !ptr_readable_p4(head, 0x20u)) return nullptr;
    void* node = nullptr;
    if (!read_mem_p4(head, 0x08u, node)) return nullptr;

    const size_t target_len = std::wcslen(type_name);
    MsvcStdFunc64* fn_slot = nullptr;
    for (int step = 0; step < 512 && node != nullptr && node != head; ++step) {
        if (!ptr_readable_p4(node, 0x40u + sizeof(MsvcStdFunc64))) return nullptr;
        uint8_t is_nil = 1u;
        if (!read_mem_p4(node, 0x19u, is_nil) || is_nil != 0u) break;

        MsvcWString node_key{};
        std::memcpy(&node_key, static_cast<const uint8_t*>(node) + 0x20u, sizeof(node_key));
        if (node_key.size > 4096u) return nullptr;
        const wchar_t* node_chars = (node_key.cap >= 8u) ? node_key.ptr : node_key.buf;
        if (!node_chars || (node_key.size > 0u && !ptr_readable_p4(node_chars, static_cast<size_t>(node_key.size) * sizeof(wchar_t)))) {
            return nullptr;
        }

        const size_t nlen = static_cast<size_t>(node_key.size);
        const size_t min_len = (nlen < target_len) ? nlen : target_len;
        int cmp = 0;
        for (size_t i = 0; i < min_len; ++i) {
            const uint16_t a = static_cast<uint16_t>(node_chars[i]);
            const uint16_t b = static_cast<uint16_t>(type_name[i]);
            if (a != b) {
                cmp = (a < b) ? -1 : 1;
                break;
            }
        }
        if (cmp == 0 && nlen != target_len) {
            cmp = (nlen < target_len) ? -1 : 1;
        }

        if (cmp == 0) {
            fn_slot = reinterpret_cast<MsvcStdFunc64*>(static_cast<uint8_t*>(node) + 0x40u);
            break;
        }
        void* next = nullptr;
        // cmp < 0 => node_key < target => go right (+0x10); cmp > 0 => go left (+0x00).
        if (!read_mem_p4(node, (cmp < 0) ? 0x10u : 0x00u, next)) return nullptr;
        node = next;
    }

    if (!fn_slot || !ptr_readable_p4(fn_slot, sizeof(MsvcStdFunc64)) || !fn_slot->impl) return nullptr;
    void** vtbl = nullptr;
    if (!read_mem_p4(fn_slot->impl, 0, vtbl) || !vtbl || !ptr_readable_p4(vtbl, 3 * sizeof(void*)) || !vtbl[2]) {
        return nullptr;
    }
    return reinterpret_cast<Create1Fn>(vtbl[2])(fn_slot->impl);
}

std::string json_escape_str(const std::string& s) {
    std::string out;
    out.reserve(s.size() + 2);
    out.push_back('"');
    for (char ch : s) {
        if (ch == '"' || ch == '\\') {
            out.push_back('\\');
            out.push_back(ch);
        } else if (ch == '\n') {
            out += "\\n";
        } else if (ch == '\r') {
            out += "\\r";
        } else if (ch == '\t') {
            out += "\\t";
        } else {
            out.push_back(ch);
        }
    }
    out.push_back('"');
    return out;
}

std::string encode_geal_value_json(const GealValueRaw& v) {
    switch (v.tag) {
        case 0x08: { // int32 / uint32
            int32_t iv = 0;
            std::memcpy(&iv, v.data, sizeof(iv));
            return std::to_string(iv);
        }
        case 0x09: { // float
            float fv = 0.0f;
            std::memcpy(&fv, v.data, sizeof(fv));
            char buf[64];
            std::snprintf(buf, sizeof(buf), "%.6g", static_cast<double>(fv));
            return std::string(buf);
        }
        case 0x0A: { // bool
            return (v.data[0] != 0) ? "true" : "false";
        }
        case 0x0B: { // MSVC std::wstring
            const auto* ws = reinterpret_cast<const MsvcWString*>(v.data);
            if (ws->size == 0 || ws->size > 4096u) return "\"\"";
            const wchar_t* chars = (ws->cap >= 8u) ? ws->ptr : ws->buf;
            if (!chars || !ptr_readable_p4(chars, static_cast<size_t>(ws->size) * sizeof(wchar_t))) {
                return "\"\"";
            }
            return json_escape_str(wide_to_utf8_p4(chars, static_cast<size_t>(ws->size)));
        }
        default:
            return "null";
    }
}

void write_json_to_geal_vec_unguarded(
    nm_build_id_t       bid,
    uint64_t            base,
    const std::string&  json_str,
    GealValueVectorRaw* out_vec) {
    if (!out_vec) return;
    std::memset(out_vec, 0, sizeof(*out_vec));
    out_vec->begin = &out_vec->inline0;
    out_vec->end = &out_vec->inline0;
    out_vec->cap = &out_vec->inline0 + 1;
    out_vec->inline0.tag = -1;

    // Trim whitespace
    size_t a = 0;
    size_t b = json_str.size();
    while (a < b && std::isspace(static_cast<unsigned char>(json_str[a]))) ++a;
    while (b > a && std::isspace(static_cast<unsigned char>(json_str[b - 1]))) --b;
    if (a == b) return;
    const std::string tok = json_str.substr(a, b - a);
    if (tok == "null") {
        out_vec->inline0.tag = 0x00;
        out_vec->end = &out_vec->inline0 + 1;
        return;
    }
    if (tok == "true" || tok == "false") {
        out_vec->inline0.tag = 0x0A;
        out_vec->inline0.data[0] = (tok == "true") ? 1u : 0u;
        out_vec->end = &out_vec->inline0 + 1;
        return;
    }
    if (tok.size() >= 2 && tok.front() == '"' && tok.back() == '"') {
        const std::wstring w = utf8_to_wide_p4(tok.substr(1, tok.size() - 2).c_str());
        auto* ws = reinterpret_cast<MsvcWString*>(out_vec->inline0.data);
        init_msvc_ws_unguarded(bid, base, *ws, w);
        out_vec->inline0.tag = 0x0B;
        out_vec->end = &out_vec->inline0 + 1;
        return;
    }
    if (tok.find('.') != std::string::npos || tok.find('e') != std::string::npos || tok.find('E') != std::string::npos) {
        char* endp = nullptr;
        const float fv = std::strtof(tok.c_str(), &endp);
        if (endp != tok.c_str()) {
            std::memcpy(out_vec->inline0.data, &fv, sizeof(fv));
            out_vec->inline0.tag = 0x09;
            out_vec->end = &out_vec->inline0 + 1;
            return;
        }
    }
    char* endp = nullptr;
    const long iv = std::strtol(tok.c_str(), &endp, 10);
    if (endp != tok.c_str()) {
        const int32_t i32 = static_cast<int32_t>(iv);
        std::memcpy(out_vec->inline0.data, &i32, sizeof(i32));
        out_vec->inline0.tag = 0x08;
        out_vec->end = &out_vec->inline0 + 1;
    }
}

// --- DLL-owned SBO MSVC std::function _Func_impl for GEAL Builtins (#128) ---
struct alignas(16) GealCompiledArgSlot {
    uint8_t bytes[0x50];
};
static_assert(sizeof(GealCompiledArgSlot) == 0x50u, "GealCompiledArgSlot must be 0x50 bytes");
static_assert(alignof(GealCompiledArgSlot) == 16u, "GealCompiledArgSlot must be 16-byte aligned");

struct GealCompiledArgsHolder {
    std::atomic<uint32_t>            ref_count{1};
    uint32_t                         count = 0;
    std::vector<GealCompiledArgSlot> arg_storage; // count * 0x50 bytes, 16-byte aligned
};

struct GealFuncImpl {
    void**                  vtable;
    uint64_t                slot_index;
    uint64_t                expected_gen;
    GealCompiledArgsHolder* args_holder;
    uint32_t                has_return;
    uint32_t                pad;
};
static_assert(sizeof(GealFuncImpl) <= 0x38u, "GealFuncImpl must fit in MSVC std::function 0x38B SBO storage");

extern void* g_geal_void_impl_vtable[7];
extern void* g_geal_value_impl_vtable[7];

GealFuncImpl* NM_CALL geal_impl_copy(const GealFuncImpl* self, void* dst) {
    auto* out = static_cast<GealFuncImpl*>(dst);
    *out = *self;
    if (out->args_holder) {
        out->args_holder->ref_count.fetch_add(1u, std::memory_order_relaxed);
    }
    return out;
}

GealFuncImpl* NM_CALL geal_impl_move(GealFuncImpl* self, void* dst) {
    auto* out = static_cast<GealFuncImpl*>(dst);
    *out = *self;
    self->args_holder = nullptr;
    return out;
}

std::string eval_geal_args_to_json_unguarded(
    nm_build_id_t           bid,
    uint64_t                base,
    GealCompiledArgsHolder* holder) {
    if (!holder || holder->count == 0) return "[]";
    const uint64_t eval_addr = sym_addr_p4(bid, base, "geal.compiled_arg_eval");
    if (eval_addr == 0) return "[]";
    using EvalFn = void(NM_CALL*)(void*);
    auto eval_fn = reinterpret_cast<EvalFn>(static_cast<uintptr_t>(eval_addr));

    std::string json = "[";
    for (uint32_t i = 0; i < holder->count; ++i) {
        if (i > 0) json.push_back(',');
        uint8_t* arg_mem = holder->arg_storage[i].bytes;
        eval_fn(arg_mem);
        const auto* vec = reinterpret_cast<const GealValueVectorRaw*>(arg_mem + 0x08u);
        if (vec->begin && vec->end && vec->end > vec->begin && ptr_readable_p4(vec->begin, sizeof(GealValueRaw))) {
            json += encode_geal_value_json(*vec->begin);
        } else {
            json += "null";
        }
    }
    json.push_back(']');
    return json;
}

uint32_t extract_geal_entity_id_unguarded(nm_build_id_t bid, uint64_t base, void* target) {
    if (!target) return 0;
    const uint64_t get_ent_addr = sym_addr_p4(bid, base, "geal.exec_ctx_get_entity");
    if (get_ent_addr == 0) return 0;
    using GetEntFn = void*(NM_CALL*)(void*);
    void* ent = reinterpret_cast<GetEntFn>(static_cast<uintptr_t>(get_ent_addr))(target);
    uint32_t eid = 0;
    if (ent) (void)read_mem_p4(ent, 0x88u, eid);
    return eid;
}

void NM_CALL geal_impl_do_call_void(GealFuncImpl* self, void* target, void* /*ctx*/) {
    if (!self) return;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);

    struct EvalCtx {
        nm_build_id_t           bid;
        uint64_t                base;
        void*                   target;
        GealCompiledArgsHolder* holder;
        uint32_t                eid = 0;
        std::string             args_json;
    } ectx{bid, base, target, self->args_holder, 0, "[]"};
    auto eval_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<EvalCtx*>(raw);
        c->eid = extract_geal_entity_id_unguarded(c->bid, c->base, c->target);
        c->args_json = eval_geal_args_to_json_unguarded(c->bid, c->base, c->holder);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(eval_fn, &ectx, nullptr, &ex);

    std::string ignored;
    (void)invoke_geal_slot_guarded(
        static_cast<size_t>(self->slot_index), self->expected_gen, ectx.eid, ectx.args_json.c_str(), ignored);
}

GealValueVectorRaw* NM_CALL geal_impl_do_call_value(GealFuncImpl* self, GealValueVectorRaw* out_vec, void* target, void* /*ctx*/) {
    if (out_vec) {
        std::memset(out_vec, 0, sizeof(*out_vec));
        out_vec->begin = &out_vec->inline0;
        out_vec->end = &out_vec->inline0;
        out_vec->cap = &out_vec->inline0 + 1;
        out_vec->inline0.tag = -1;
    }
    if (!self || !out_vec) return out_vec;

    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);

    struct EvalCtx {
        nm_build_id_t           bid;
        uint64_t                base;
        void*                   target;
        GealCompiledArgsHolder* holder;
        uint32_t                eid = 0;
        std::string             args_json;
    } ectx{bid, base, target, self->args_holder, 0, "[]"};
    auto eval_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<EvalCtx*>(raw);
        c->eid = extract_geal_entity_id_unguarded(c->bid, c->base, c->target);
        c->args_json = eval_geal_args_to_json_unguarded(c->bid, c->base, c->holder);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(eval_fn, &ectx, nullptr, &ex);

    std::string ret_json;
    if (invoke_geal_slot_guarded(
            static_cast<size_t>(self->slot_index), self->expected_gen, ectx.eid, ectx.args_json.c_str(), ret_json) == NM_OK &&
        !ret_json.empty()) {
        struct WriteCtx {
            nm_build_id_t       bid;
            uint64_t            base;
            const std::string*  json;
            GealValueVectorRaw* out;
        } wctx{bid, base, &ret_json, out_vec};
        auto wfn = [](void* raw) -> int64_t {
            auto* c = static_cast<WriteCtx*>(raw);
            write_json_to_geal_vec_unguarded(c->bid, c->base, *c->json, c->out);
            return 0;
        };
        (void)invoke_guarded(wfn, &wctx, nullptr, &ex);
    }
    return out_vec;
}

void NM_CALL geal_impl_delete_this(GealFuncImpl* self, uint8_t dealloc) {
    if (!self) return;
    if (self->args_holder) {
        if (self->args_holder->ref_count.fetch_sub(1u, std::memory_order_acq_rel) == 1u) {
            delete self->args_holder;
        }
        self->args_holder = nullptr;
    }
    if (dealloc != 0) {
        std::free(self);
    }
}

const void* NM_CALL geal_impl_type(const GealFuncImpl* /*self*/) { return nullptr; }
const void* NM_CALL geal_impl_get(const GealFuncImpl* self) { return self; }

void* NM_CALL geal_impl_scalar_dtor(GealFuncImpl* self, uint32_t flags) {
    geal_impl_delete_this(self, (flags & 1u) != 0u ? 1u : 0u);
    return self;
}

// Exact 7-slot MSVC std::_Func_base vtable layout verified on Game.exe 3.29.3d (0x143031688):
//   [0] +0x00 _Copy, [1] +0x08 _Move, [2] +0x10 _Do_call, [3] +0x18 _Type,
//   [4] +0x20 _Delete_this, [5] +0x28 _Get, [6] +0x30 ~_Func_base(flags)
void* g_geal_void_impl_vtable[7] = {
    reinterpret_cast<void*>(&geal_impl_copy),
    reinterpret_cast<void*>(&geal_impl_move),
    reinterpret_cast<void*>(&geal_impl_do_call_void),
    reinterpret_cast<void*>(&geal_impl_type),
    reinterpret_cast<void*>(&geal_impl_delete_this),
    reinterpret_cast<void*>(&geal_impl_get),
    reinterpret_cast<void*>(&geal_impl_scalar_dtor),
};

void* g_geal_value_impl_vtable[7] = {
    reinterpret_cast<void*>(&geal_impl_copy),
    reinterpret_cast<void*>(&geal_impl_move),
    reinterpret_cast<void*>(&geal_impl_do_call_value),
    reinterpret_cast<void*>(&geal_impl_type),
    reinterpret_cast<void*>(&geal_impl_delete_this),
    reinterpret_cast<void*>(&geal_impl_get),
    reinterpret_cast<void*>(&geal_impl_scalar_dtor),
};

GealFuncWrapper* build_geal_func_wrapper(size_t slot_idx, GealFuncWrapper* out_sret, const GealArgSpan* args) {
    if (!out_sret) return nullptr;
    std::memset(out_sret, 0, sizeof(*out_sret));

    bool has_return = false;
    uint64_t gen = 0;
    {
        std::lock_guard<std::mutex> lock(g_geal_mutex);
        has_return = g_geal_slots[slot_idx].has_return;
        gen = g_geal_slots[slot_idx].generation.load(std::memory_order_acquire);
    }

    GealCompiledArgsHolder* holder = nullptr;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);
    const uint64_t compile_addr = sym_addr_p4(bid, base, "geal.compiled_arg_compile");
    if (args && args->begin && args->end && args->end > args->begin && compile_addr != 0) {
        const size_t n = static_cast<size_t>(args->end - args->begin) / 16u;
        if (n > 0 && n <= 64u) {
            holder = new GealCompiledArgsHolder();
            holder->count = static_cast<uint32_t>(n);
            holder->arg_storage.assign(n, GealCompiledArgSlot{});
            using CompileArgFn = void*(NM_CALL*)(void*, const void*);
            auto compile_fn = reinterpret_cast<CompileArgFn>(static_cast<uintptr_t>(compile_addr));
            for (size_t i = 0; i < n; ++i) {
                compile_fn(holder->arg_storage[i].bytes, args->begin + i * 16u);
            }
        } else if (n > 64u) {
            logger_logf("WARN",
                        "[GEAL] Builtin slot %zu called with %zu args (exceeds max 64); dropping args.",
                        slot_idx, n);
        }
    }

    auto* impl = reinterpret_cast<GealFuncImpl*>(out_sret->fn.storage);
    impl->vtable = has_return ? g_geal_value_impl_vtable : g_geal_void_impl_vtable;
    impl->slot_index = static_cast<uint64_t>(slot_idx);
    impl->expected_gen = gen;
    impl->args_holder = holder;
    impl->has_return = has_return ? 1u : 0u;
    impl->pad = 0;
    out_sret->fn.impl = impl;
    out_sret->has_return = has_return ? 1u : 0u;
    out_sret->return_type_tag = 0x0Du; // Dynamic / Any
    return out_sret;
}

template <size_t Slot>
GealFuncWrapper* NM_CALL geal_builtin_factory_thunk(GealFuncWrapper* out_sret, const GealArgSpan* args) {
    return build_geal_func_wrapper(Slot, out_sret, args);
}

using GealFactoryThunkFn = GealFuncWrapper*(NM_CALL*)(GealFuncWrapper*, const GealArgSpan*);

template <size_t... Is>
constexpr std::array<GealFactoryThunkFn, sizeof...(Is)> make_geal_factory_table(std::index_sequence<Is...>) {
    return {&geal_builtin_factory_thunk<Is>...};
}

constexpr auto kGealFactoryThunks = make_geal_factory_table(std::make_index_sequence<kMaxGealBuiltins>{});

// --- DLL-owned SBO MSVC std::function<Control*()> _Func_impl for Custom UI Control Kinds (#128) ---
struct CustomUiFuncImpl {
    void**   vtable;
    uint64_t slot_index;
    uint64_t expected_gen;
};
static_assert(sizeof(CustomUiFuncImpl) <= 0x38u, "CustomUiFuncImpl must fit in MSVC std::function 0x38B SBO storage");

CustomUiFuncImpl* NM_CALL custom_ui_impl_copy(const CustomUiFuncImpl* self, void* dst) {
    auto* out = static_cast<CustomUiFuncImpl*>(dst);
    *out = *self;
    return out;
}

CustomUiFuncImpl* NM_CALL custom_ui_impl_move(CustomUiFuncImpl* self, void* dst) {
    auto* out = static_cast<CustomUiFuncImpl*>(dst);
    *out = *self;
    return out;
}

void* NM_CALL custom_ui_impl_do_call(CustomUiFuncImpl* self) {
    ActiveWork work;
    if (!work.admitted()) return nullptr;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);
    const uint64_t pool_addr = sym_addr_p4(bid, base, "ui.control_pool");
    const uint64_t frame_create_addr = sym_addr_p4(bid, base, "ui.frame_create");
    if (pool_addr == 0 || frame_create_addr == 0) return nullptr;

    using PoolFn = void*(NM_CALL*)();
    using FrameCreateFn = void*(NM_CALL*)(void*);
    void* pool = reinterpret_cast<PoolFn>(static_cast<uintptr_t>(pool_addr))();
    if (!pool) return nullptr;
    void* frame = reinterpret_cast<FrameCreateFn>(static_cast<uintptr_t>(frame_create_addr))(pool);
    if (!frame || !self) return frame;

    std::string kind_name;
    nm_custom_ui_created_cb_t on_created = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        if (self->slot_index >= g_custom_ui_slots.size()) return frame;
        auto& slot = g_custom_ui_slots[self->slot_index];
        if (slot.handle != 0 && slot.generation.load(std::memory_order_acquire) == self->expected_gen) {
            kind_name = slot.kind_utf8;
            on_created = slot.callbacks.on_created;
            ud = slot.user_data;
            g_live_custom_controls[frame] = LiveCustomControlRecord{
                static_cast<size_t>(self->slot_index), self->expected_gen};
            g_live_custom_control_count.store(g_live_custom_controls.size(), std::memory_order_release);
        }
    }

    if (on_created) {
        struct Ctx {
            nm_custom_ui_created_cb_t cb;
            const char*               kind;
            void*                     ctrl;
            void*                     ud;
        } ctx{on_created, kind_name.c_str(), frame, ud};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->kind, c->ctrl, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
    return frame;
}

void NM_CALL custom_ui_impl_delete_this(CustomUiFuncImpl* self, uint8_t dealloc) {
    if (dealloc != 0 && self) {
        std::free(self);
    }
}

const void* NM_CALL custom_ui_impl_type(const CustomUiFuncImpl* /*self*/) { return nullptr; }
const void* NM_CALL custom_ui_impl_get(const CustomUiFuncImpl* self) { return self; }

void* NM_CALL custom_ui_impl_scalar_dtor(CustomUiFuncImpl* self, uint32_t flags) {
    custom_ui_impl_delete_this(self, (flags & 1u) != 0u ? 1u : 0u);
    return self;
}

// Exact 7-slot MSVC std::_Func_base vtable layout verified on Game.exe 3.29.3d (0x143031688):
//   [0] +0x00 _Copy, [1] +0x08 _Move, [2] +0x10 _Do_call, [3] +0x18 _Type,
//   [4] +0x20 _Delete_this, [5] +0x28 _Get, [6] +0x30 ~_Func_base(flags)
void* g_custom_ui_impl_vtable[7] = {
    reinterpret_cast<void*>(&custom_ui_impl_copy),
    reinterpret_cast<void*>(&custom_ui_impl_move),
    reinterpret_cast<void*>(&custom_ui_impl_do_call),
    reinterpret_cast<void*>(&custom_ui_impl_type),
    reinterpret_cast<void*>(&custom_ui_impl_delete_this),
    reinterpret_cast<void*>(&custom_ui_impl_get),
    reinterpret_cast<void*>(&custom_ui_impl_scalar_dtor),
};

// --- Live TargetChain Hooks (ALL verified >= 14B and <= 8 args in #132) ---

void NM_CALL hook_tab_container_select_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || g_ui_int_sub_count.load(std::memory_order_acquire) == 0) return;
    void* tc = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!tc) return;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    uint8_t has_val = 0;
    uint64_t idx = 0;
    int32_t active = -1;
    if (read_mem_p4(tc, off_or_p4(bid, "ui.tab_container.active_tab_has_value", 0x328u), has_val) && has_val != 0 &&
        read_mem_p4(tc, off_or_p4(bid, "ui.tab_container.active_tab_index", 0x320u), idx)) {
        active = static_cast<int32_t>(idx);
    }
    fire_ui_int_event_guarded(NM_UI_CTRL_TAB_CONTAINER, tc, active);
}

void NM_CALL hook_combobox_selection_changed_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || g_ui_int_sub_count.load(std::memory_order_acquire) == 0) return;
    void* cb = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!cb) return;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    uint8_t has_val = 0;
    uint64_t idx = 0;
    int32_t sel = -1;
    if (read_mem_p4(cb, off_or_p4(bid, "ui.combobox.selected_has_value", 0x4F0u), has_val) && has_val != 0 &&
        read_mem_p4(cb, off_or_p4(bid, "ui.combobox.selected_index", 0x4E8u), idx)) {
        sel = static_cast<int32_t>(idx);
    }
    fire_ui_int_event_guarded(NM_UI_CTRL_COMBOBOX, cb, sel);
}

void NM_CALL hook_listbox_set_selected_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || g_ui_int_sub_count.load(std::memory_order_acquire) == 0) return;
    void* lb = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!lb) return;
    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    uint8_t has_val = 0;
    uint64_t idx = 0;
    int32_t sel = -1;
    if (read_mem_p4(lb, off_or_p4(bid, "ui.control_listbox.selected_has_value", 0x498u), has_val) && has_val != 0 &&
        read_mem_p4(lb, off_or_p4(bid, "ui.control_listbox.selected_index", 0x490u), idx)) {
        sel = static_cast<int32_t>(idx);
    }
    fire_ui_int_event_guarded(NM_UI_CTRL_LISTBOX, lb, sel);
}

struct ActiveTooltipRebuild {
    void*    popup = nullptr;
    uint32_t frame_style = 0u;
    uint8_t  is_compact = 0u;
};

thread_local ActiveTooltipRebuild g_active_tooltip_rebuild{};

struct ActiveTooltipRebuildScope {
    ActiveTooltipRebuild prev;
    ActiveTooltipRebuildScope(void* popup, uint32_t frame_style, uint8_t is_compact) noexcept
        : prev(g_active_tooltip_rebuild) {
        g_active_tooltip_rebuild = ActiveTooltipRebuild{popup, frame_style, is_compact};
    }
    ~ActiveTooltipRebuildScope() noexcept {
        g_active_tooltip_rebuild = prev;
    }
    ActiveTooltipRebuildScope(const ActiveTooltipRebuildScope&) = delete;
    ActiveTooltipRebuildScope& operator=(const ActiveTooltipRebuildScope&) = delete;
};

void NM_CALL hook_item_popup_rebuild_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_tooltip_cb.load(std::memory_order_acquire)) return;
    void* popup = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    void* desc  = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!popup) return;

    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);

    struct ReadSnapCtx {
        nm_build_id_t      bid;
        uint64_t           base;
        void*              popup;
        void*              desc;
        uint32_t           frame_style;
        uint8_t            is_compact;
        nm_item_snapshot_t snap{};
    } rctx{bid, base, popup, desc, 0u, 0u, {}};
    rctx.snap.grid_x = -1;
    rctx.snap.grid_y = -1;

    auto rfn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReadSnapCtx*>(raw);
        if (c->desc) {
            (void)read_mem_p4(c->desc, off_or_p4(c->bid, "ui.item_desc.frame_style", 0x90u), c->frame_style);
            (void)read_mem_p4(c->desc, off_or_p4(c->bid, "ui.item_desc.is_compact", 0xF14u), c->is_compact);
        }
        void* item_entity = nullptr;
        if (read_mem_p4(c->popup, off_or_p4(c->bid, "ui.item_hover.entity", 0x370u), item_entity) && item_entity) {
            Phase1Services::populate_item_snapshot_unguarded(c->bid, c->base, item_entity, c->snap);

            void* hint_inv = nullptr;
            void* ic = nullptr;
            void* ui_mgr = nullptr;
            (void)read_mem_p4(c->popup, off_or_p4(c->bid, "ui.item_hover.inventory", 0x2E0u), hint_inv);
            (void)read_mem_p4(c->popup, off_or_p4(c->bid, "ui.item_hover.instance_client", 0x2B8u), ic);
            (void)read_mem_p4(c->popup, off_or_p4(c->bid, "ui.control.ui_manager", 0x148u), ui_mgr);
            if (!ui_mgr) {
                ui_mgr = Phase1Services::get_active_ui_manager_unguarded(c->bid, c->base);
            }

            const Phase4Services::TooltipInventoryLayout lay{
                off_or_p4(c->bid, "items.instance_client.inv_mgr_personal", 0xC890u),
                off_or_p4(c->bid, "items.instance_client.inv_mgr_guild",    0xCA10u),
                off_or_p4(c->bid, "items.instance_client.inv_mgr_trade",    0xCB90u),
                off_or_p4(c->bid, "items.inv_mgr.entries_begin",            0x168u),
                off_or_p4(c->bid, "items.inv_mgr.entries_end",              0x170u),
                off_or_p4(c->bid, "items.inventory.slot_map",               0x188u),
                off_or_p4(c->bid, "ui.manager.hovered",                     0x230u),
                off_or_p4(c->bid, "ui.manager.active_tooltip_owner",        0x270u),
                off_or_p4(c->bid, "ui.control.parent",                      0x1E0u),
                off_or_p4(c->bid, "ui.control.tag",                         0x1D8u),
                off_or_p4(c->bid, "items.item_view.entity",                 0x420u),
                off_or_p4(c->bid, "items.item_view.inventory",              0x670u),
                off_or_p4(c->bid, "items.item_view.item_id",                0x678u),
                off_or_p4(c->bid, "items.inv_grid.inventory_id",            0x5C0u),
                sym_addr_p4(c->bid, c->base, "items.vtable_inv_item_view"),
            };
            Phase4Services::resolve_item_inventory_identity_raw(item_entity, hint_inv, ic, ui_mgr, lay, c->snap);
        }
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(rfn, &rctx, nullptr, &ex);

    const int32_t alt_held = ((GetAsyncKeyState(VK_MENU) & 0x8000) != 0) ? 1 : 0;
    ActiveTooltipRebuildScope scope(popup, rctx.frame_style, rctx.is_compact);
    fire_tooltip_augment_guarded(popup, &rctx.snap, alt_held);
}

void NM_CALL hook_compute_affinity_bitset_post(nm_hook_context_t* ctx, void* /*ud*/) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!ctx || !g_has_affinity_cb.load(std::memory_order_acquire)) return;
    auto* out7b = reinterpret_cast<uint8_t*>(static_cast<uintptr_t>(ctx->args[0]));
    void* item_entity = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!out7b || !item_entity) return;

    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);

    struct ReadSnapCtx {
        nm_build_id_t      bid;
        uint64_t           base;
        void*              entity;
        nm_item_snapshot_t snap{};
    } rctx{bid, base, item_entity, {}};
    auto rfn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReadSnapCtx*>(raw);
        Phase1Services::populate_item_snapshot_unguarded(c->bid, c->base, c->entity, c->snap);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(rfn, &rctx, nullptr, &ex) != NM_OK) return;

    nm_affinity_route_result_t res{};
    if (fire_affinity_route_guarded(&rctx.snap, -1, &res) != 0 && res.stock_affinity_bitmask != 0u) {
        if (ptr_writable(out7b, 7u)) {
            Phase4Services::apply_affinity_bitset_mask(out7b, res.stock_affinity_bitmask);
        }
    }
}

void NM_CALL hook_stash_get_affinity_targets_post(nm_hook_context_t* ctx, void* /*ud*/) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!ctx || !g_has_affinity_cb.load(std::memory_order_acquire)) return;
    void* stash_ctrl = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    auto* out_vec = reinterpret_cast<MsvcVectorRaw*>(static_cast<uintptr_t>(ctx->args[1]));
    void* item_entity = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[2]));
    if (!stash_ctrl || !out_vec || !item_entity) return;

    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);

    struct ReadCtx {
        nm_build_id_t      bid;
        uint64_t           base;
        void*              stash;
        void*              entity;
        uint8_t            stash_kind = 0;
        nm_item_snapshot_t snap{};
    } rctx{bid, base, stash_ctrl, item_entity, 0, {}};
    auto rfn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReadCtx*>(raw);
        (void)read_mem_p4(c->stash, off_or_p4(c->bid, "ui.stash_control.stash_kind", 0x580u), c->stash_kind);
        Phase1Services::populate_item_snapshot_unguarded(c->bid, c->base, c->entity, c->snap);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(rfn, &rctx, nullptr, &ex) != NM_OK) return;

    nm_affinity_route_result_t res{};
    if (fire_affinity_route_guarded(&rctx.snap, static_cast<int32_t>(rctx.stash_kind), &res) == 0 ||
        res.action == NM_AFFINITY_ACTION_STOCK) {
        return;
    }

    constexpr size_t kMaxExistingTargets = 512u;
    nm_affinity_target_t merged[kMaxExistingTargets + NM_AFFINITY_MAX_TARGETS]{};
    struct PatchVecCtx {
        nm_build_id_t                     bid;
        uint64_t                          base;
        MsvcVectorRaw*                    vec;
        const nm_affinity_route_result_t* res;
        nm_affinity_target_t*             merged;
        size_t                            merged_cap;
    } pctx{bid, base, out_vec, &res, merged, kMaxExistingTargets + NM_AFFINITY_MAX_TARGETS};

    auto pfn = [](void* raw) -> int64_t {
        auto* c = static_cast<PatchVecCtx*>(raw);
        if (!ptr_writable(c->vec, sizeof(MsvcVectorRaw))) return -1;

        size_t merged_count = 0;
        if (c->res->action == NM_AFFINITY_ACTION_APPEND &&
            c->vec->begin && c->vec->end && c->vec->end > c->vec->begin) {
            const size_t existing =
                static_cast<size_t>(c->vec->end - c->vec->begin) / sizeof(nm_affinity_target_t);
            if (existing > kMaxExistingTargets) return -2;
            const size_t existing_bytes = existing * sizeof(nm_affinity_target_t);
            if (!ptr_readable_p4(c->vec->begin, existing_bytes)) return -3;
            std::memcpy(c->merged, c->vec->begin, existing_bytes);
            merged_count = existing;
        }

        const uint32_t add_count = std::min<uint32_t>(c->res->target_count, NM_AFFINITY_MAX_TARGETS);
        for (uint32_t i = 0; i < add_count; ++i) {
            if (merged_count >= c->merged_cap) return -4;
            c->merged[merged_count++] = c->res->targets[i];
        }

        if (merged_count == 0) {
            c->vec->end = c->vec->begin;
            return 0;
        }

        const size_t needed_bytes = merged_count * sizeof(nm_affinity_target_t);
        const size_t current_cap_bytes =
            (c->vec->begin && c->vec->cap && c->vec->cap >= c->vec->begin)
                ? static_cast<size_t>(c->vec->cap - c->vec->begin)
                : 0u;
        if (needed_bytes > current_cap_bytes) {
            // Game.exe's std::vector<AffinityTarget> allocates via operator new (0x2c8cb50,
            // jumping to mi_heap_malloc 0x2c8cad0) and frees via 0x2c8cac0 (jmp thunk to mi_free
            // 0x2c8ca30) with NO 16-byte GameAllocator header.
            // Using GameAllocator::alloc/free shifts pointers by +16/-16 and corrupts mimalloc freelists.
            // Allocations >= MSVC _Big_allocation_threshold (0x1000) use a [ptr-8] base header;
            // refuse to reallocate past that threshold so raw mi_malloc_aligned/mi_free stay exact.
            constexpr size_t kMsvcBigAllocThreshold = 0x1000u;
            const size_t alloc_bytes = std::max<size_t>(needed_bytes, 16u);
            if (alloc_bytes >= kMsvcBigAllocThreshold) return -5;

            const uint64_t fn_alloc = sym_addr_p4(c->bid, c->base, "allocator.alloc");
            const uint64_t fn_free  = sym_addr_p4(c->bid, c->base, "allocator.free");
            if (fn_alloc == 0 || (c->vec->begin && fn_free == 0)) return -6;

            uint8_t* old_raw = c->vec->begin;
            auto raw_alloc = reinterpret_cast<GameAllocator::RawAllocFn>(static_cast<uintptr_t>(fn_alloc));
            void* new_buf = raw_alloc(static_cast<uint64_t>(alloc_bytes), 16u);
            if (!new_buf) return -7;

            std::memcpy(new_buf, c->merged, needed_bytes);
            auto* new_bytes = static_cast<uint8_t*>(new_buf);
            c->vec->begin = new_bytes;
            c->vec->end = new_bytes + needed_bytes;
            c->vec->cap = new_bytes + alloc_bytes;
            if (old_raw) {
                auto raw_free = reinterpret_cast<GameAllocator::RawFreeFn>(static_cast<uintptr_t>(fn_free));
                raw_free(old_raw);
            }
            return 0;
        }
        if (!ptr_writable(c->vec->begin, needed_bytes)) return -8;
        std::memcpy(c->vec->begin, c->merged, needed_bytes);
        c->vec->end = c->vec->begin + needed_bytes;
        return 0;
    };
    (void)invoke_guarded(pfn, &pctx, nullptr, &ex);
}

void NM_CALL hook_parser_parse_property_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!ctx || g_live_custom_control_count.load(std::memory_order_acquire) == 0) return;
    void* parser = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    void* ctrl   = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!parser || !ctrl) return;

    nm_custom_ui_property_cb_t on_prop = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        auto it = g_live_custom_controls.find(ctrl);
        if (it == g_live_custom_controls.end() || it->second.slot_idx >= g_custom_ui_slots.size()) return;
        auto& slot = g_custom_ui_slots[it->second.slot_idx];
        if (slot.handle == 0 || slot.generation.load(std::memory_order_acquire) != it->second.generation) return;
        on_prop = slot.callbacks.on_property;
        ud = slot.user_data;
    }

    const nm_build_id_t bid = g_p4_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p4_image_base.load(std::memory_order_acquire);
    const uint64_t get_tok_addr = sym_addr_p4(bid, base, "ui.parser_get_token");
    const uint64_t scan_tok_addr = sym_addr_p4(bid, base, "ui.scanner_scan_token");
    if (get_tok_addr == 0) return;

    struct ParsePropCtx {
        nm_build_id_t bid;
        void*         parser;
        uint64_t      get_tok_addr;
        uint64_t      scan_tok_addr;
        bool          consumed = false;
        bool          truncated = false;
        std::string   key;
        std::string   val;
    } pctx{bid, parser, get_tok_addr, scan_tok_addr, false, false, {}, {}};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<ParsePropCtx*>(raw);
        const size_t t_off       = off_or_p4(c->bid, "ui.parser.current_token", 0x60u);
        const size_t la_off      = off_or_p4(c->bid, "ui.parser.lookahead_token", 0x68u);
        const size_t scanner_off = off_or_p4(c->bid, "ui.parser.scanner", 0x70u);
        const size_t kind_off    = off_or_p4(c->bid, "ui.parser_token.kind", 0x00u);
        const size_t val_off     = off_or_p4(c->bid, "ui.parser_token.val", 0x18u);
        const size_t next_off    = off_or_p4(c->bid, "ui.parser_token.next", 0x20u);

        void* la = nullptr;
        if (!read_mem_p4(c->parser, la_off, la) || !la) return 0;
        int32_t la_kind = 0;
        if (!read_mem_p4(la, kind_off, la_kind) || la_kind != 1) return 0; // 1 = ident

        // Peek next token; if next == nullptr, scan & link via Coco/R Scanner::ScanToken
        void* next_tok = nullptr;
        (void)read_mem_p4(la, next_off, next_tok);
        if (!next_tok && c->scan_tok_addr != 0) {
            void* scanner = nullptr;
            if (read_mem_p4(c->parser, scanner_off, scanner) && scanner) {
                using ScanFn = void*(NM_CALL*)(void*);
                next_tok = reinterpret_cast<ScanFn>(static_cast<uintptr_t>(c->scan_tok_addr))(scanner);
                if (next_tok && ptr_readable_p4(static_cast<uint8_t*>(la) + next_off, sizeof(void*))) {
                    std::memcpy(static_cast<uint8_t*>(la) + next_off, &next_tok, sizeof(void*));
                }
            }
        }
        if (!next_tok) return 0;
        int32_t next_kind = 0;
        if (!read_mem_p4(next_tok, kind_off, next_kind) || next_kind != 9) return 0; // 9 = '='

        using GetTokFn = void(NM_CALL*)(void*);
        auto get_tok = reinterpret_cast<GetTokFn>(static_cast<uintptr_t>(c->get_tok_addr));

        // Consume ident
        get_tok(c->parser);
        void* t = nullptr;
        if (read_mem_p4(c->parser, t_off, t) && t) {
            const wchar_t* wval = nullptr;
            if (read_mem_p4(t, val_off, wval) && wval) {
                c->key = read_c_wstr_p4(wval);
            }
        }
        // Consume '='
        get_tok(c->parser);

        // Consume value tokens until ';' (kind == 15) or EOF (kind == 0)
        int guard = 0;
        bool terminated = false;
        while (guard++ < 4096) {
            void* cur_la = nullptr;
            int32_t cur_kind = 0;
            if (!read_mem_p4(c->parser, la_off, cur_la) || !cur_la ||
                !read_mem_p4(cur_la, kind_off, cur_kind)) {
                terminated = true;
                break;
            }
            if (cur_kind == 0 || cur_kind == 15) {
                if (cur_kind == 15) get_tok(c->parser); // consume ';'
                terminated = true;
                break;
            }
            get_tok(c->parser);
            void* vt = nullptr;
            if (read_mem_p4(c->parser, t_off, vt) && vt) {
                const wchar_t* wv = nullptr;
                if (read_mem_p4(vt, val_off, wv) && wv) {
                    std::string seg = read_c_wstr_p4(wv);
                    if (seg.size() >= 2 && seg.front() == '"' && seg.back() == '"') {
                        seg = seg.substr(1, seg.size() - 2);
                    }
                    if (!c->val.empty()) c->val.push_back(' ');
                    c->val += seg;
                }
            }
        }
        if (!terminated) {
            c->truncated = true;
        }
        c->consumed = !c->key.empty();
        return 0;
    };

    nm_exception_info_t ex{};
    const nm_status_t parse_st = invoke_guarded(fn, &pctx, nullptr, &ex);
    if (pctx.truncated) {
        logger_logf("WARN", "[UI] Custom property '%s' value exceeded 4096 tokens; truncated.", pctx.key.c_str());
    }
    if (parse_st == NM_OK && pctx.consumed) {
        ctx->skip_original = 1;
        if (on_prop) {
            struct CbCtx {
                nm_custom_ui_property_cb_t cb;
                void*                      ctrl;
                const char*                key;
                const char*                val;
                void*                      ud;
            } cbctx{on_prop, ctrl, pctx.key.c_str(), pctx.val.c_str(), ud};
            auto cbfn = [](void* raw) -> int64_t {
                auto* c = static_cast<CbCtx*>(raw);
                c->cb(c->ctrl, c->key, c->val, c->ud);
                return 0;
            };
            (void)invoke_guarded(cbfn, &cbctx, nullptr, &ex);
        }
    }
}

void NM_CALL hook_control_release_or_destroy_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || g_live_custom_control_count.load(std::memory_order_acquire) == 0) return;
    void* ctrl = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!ctrl) return;
    (void)Phase4Services::simulate_custom_ui_destroyed(ctrl);
}

#endif // _WIN32

} // namespace

Phase4Services::~Phase4Services() = default;

bool Phase4Services::is_stock_ruleset_slot_occupied(uint32_t ruleset_id) noexcept {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) return true;
    return !is_3293d_free_ruleset_slot(ruleset_id);
}

void Phase4Services::apply_affinity_bitset_mask(uint8_t out7b[7], uint32_t stock_affinity_bitmask) noexcept {
    if (!out7b) return;
    const uint32_t clamped = stock_affinity_bitmask & 0x003FFFFFu; // bits 0..21 only
    out7b[0] |= static_cast<uint8_t>(clamped & 0xFFu);
    out7b[1] |= static_cast<uint8_t>((clamped >> 8) & 0xFFu);
    out7b[2] |= static_cast<uint8_t>((clamped >> 16) & 0x3Fu);
}

void Phase4Services::apply_affinity_targets(
    std::vector<nm_affinity_target_t>& targets,
    const nm_affinity_route_result_t&  res) {
    if (res.action == NM_AFFINITY_ACTION_STOCK) return;
    const uint32_t count = std::min<uint32_t>(res.target_count, NM_AFFINITY_MAX_TARGETS);
    if (res.action == NM_AFFINITY_ACTION_OVERRIDE) {
        targets.clear();
    }
    for (uint32_t i = 0; i < count; ++i) {
        targets.push_back(res.targets[i]);
    }
}

bool Phase4Services::rb_tree_unlink_node(MsvcRbTreeHeader* tree, MsvcRbNodeHeader* z) noexcept {
    if (!tree || !tree->head || !z || z->isnil != 0) return false;
    MsvcRbNodeHeader* head = tree->head;
    auto is_nil = [](const MsvcRbNodeHeader* n) noexcept -> bool { return !n || n->isnil != 0; };

    MsvcRbNodeHeader* y = z;
    MsvcRbNodeHeader* x = nullptr;
    MsvcRbNodeHeader* x_parent = nullptr;

    if (is_nil(z->left)) {
        x = z->right;
    } else if (is_nil(z->right)) {
        x = z->left;
    } else {
        y = z->right;
        while (!is_nil(y->left)) {
            y = y->left;
        }
        x = y->right;
    }

    if (y != z) {
        z->left->parent = y;
        y->left = z->left;
        if (y != z->right) {
            x_parent = y->parent;
            if (!is_nil(x)) x->parent = y->parent;
            y->parent->left = x;
            y->right = z->right;
            z->right->parent = y;
        } else {
            x_parent = y;
        }
        if (head->parent == z) {
            head->parent = y;
        } else if (z->parent->left == z) {
            z->parent->left = y;
        } else {
            z->parent->right = y;
        }
        y->parent = z->parent;
        std::swap(y->color, z->color);
        y = z; // y now points to node being unlinked
    } else {
        x_parent = y->parent;
        if (!is_nil(x)) x->parent = y->parent;
        if (head->parent == z) {
            head->parent = x;
        } else if (z->parent->left == z) {
            z->parent->left = x;
        } else {
            z->parent->right = x;
        }
        if (head->left == z) {
            if (is_nil(z->right)) {
                head->left = z->parent;
            } else {
                MsvcRbNodeHeader* m = x;
                while (!is_nil(m->left)) m = m->left;
                head->left = m;
            }
        }
        if (head->right == z) {
            if (is_nil(z->left)) {
                head->right = z->parent;
            } else {
                MsvcRbNodeHeader* m = x;
                while (!is_nil(m->right)) m = m->right;
                head->right = m;
            }
        }
    }

    auto rotate_left = [&](MsvcRbNodeHeader* w) noexcept {
        MsvcRbNodeHeader* r = w->right;
        w->right = r->left;
        if (!is_nil(r->left)) r->left->parent = w;
        r->parent = w->parent;
        if (w == head->parent) {
            head->parent = r;
        } else if (w == w->parent->left) {
            w->parent->left = r;
        } else {
            w->parent->right = r;
        }
        r->left = w;
        w->parent = r;
    };

    auto rotate_right = [&](MsvcRbNodeHeader* w) noexcept {
        MsvcRbNodeHeader* l = w->left;
        w->left = l->right;
        if (!is_nil(l->right)) l->right->parent = w;
        l->parent = w->parent;
        if (w == head->parent) {
            head->parent = l;
        } else if (w == w->parent->right) {
            w->parent->right = l;
        } else {
            w->parent->left = l;
        }
        l->right = w;
        w->parent = l;
    };

    // Rebalance if removed node y was black (color == 1).
    if (y->color == 1u) {
        while (x != head->parent && (is_nil(x) || x->color == 1u)) {
            if (x == x_parent->left) {
                MsvcRbNodeHeader* w = x_parent->right;
                if (w->color == 0u) {
                    w->color = 1u;
                    x_parent->color = 0u;
                    rotate_left(x_parent);
                    w = x_parent->right;
                }
                if ((is_nil(w->left) || w->left->color == 1u) &&
                    (is_nil(w->right) || w->right->color == 1u)) {
                    w->color = 0u;
                    x = x_parent;
                    x_parent = x_parent->parent;
                } else {
                    if (is_nil(w->right) || w->right->color == 1u) {
                        if (!is_nil(w->left)) w->left->color = 1u;
                        w->color = 0u;
                        rotate_right(w);
                        w = x_parent->right;
                    }
                    w->color = x_parent->color;
                    x_parent->color = 1u;
                    if (!is_nil(w->right)) w->right->color = 1u;
                    rotate_left(x_parent);
                    break;
                }
            } else {
                MsvcRbNodeHeader* w = x_parent->left;
                if (w->color == 0u) {
                    w->color = 1u;
                    x_parent->color = 0u;
                    rotate_right(x_parent);
                    w = x_parent->left;
                }
                if ((is_nil(w->right) || w->right->color == 1u) &&
                    (is_nil(w->left) || w->left->color == 1u)) {
                    w->color = 0u;
                    x = x_parent;
                    x_parent = x_parent->parent;
                } else {
                    if (is_nil(w->left) || w->left->color == 1u) {
                        if (!is_nil(w->right)) w->right->color = 1u;
                        w->color = 0u;
                        rotate_left(w);
                        w = x_parent->left;
                    }
                    w->color = x_parent->color;
                    x_parent->color = 1u;
                    if (!is_nil(w->left)) w->left->color = 1u;
                    rotate_right(x_parent);
                    break;
                }
            }
        }
        if (!is_nil(x)) x->color = 1u;
    }

    if (tree->size > 0) --tree->size;
    return true;
}

void Phase4Services::install_live_hooks(
    nm_build_id_t  build_id,
    uint64_t       image_base,
    HookEngine&    hooks,
    GameAllocator& allocator) {
    build_id_ = build_id;
    image_base_ = image_base;
    allocator_ = &allocator;
    g_p4_build_id.store(build_id, std::memory_order_release);
    g_p4_image_base.store(image_base, std::memory_order_release);

#if defined(_WIN32)
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

    auto arm_chain = [&](const char* sym_name, nm_hook_phase_t phase, nm_hook_chain_callback_t cb) -> bool {
        const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
        if (!sym || sym->rva == 0 || sym->status == NM_SYM_STATUS_UNVERIFIED) return false;
        const uint64_t addr = image_base + sym->rva;
        if (!ptr_readable_p4(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 24u)) return false;

        nm_hook_handle_t handle = NM_HOOK_INVALID;
        const nm_status_t st = hooks.install_inline_chain(addr, sym->expected_bytes_hex, phase, 0, cb, nullptr, &handle);
        if (st == NM_OK && handle != NM_HOOK_INVALID) {
            installed_handles_.push_back(handle);
            return true;
        }
        logger_logf("WARN", "[PHASE4] Failed to arm chain hook '%s' at 0x%llX (st=%d)",
                    sym_name, static_cast<unsigned long long>(addr), static_cast<int>(st));
        return false;
    };

    const bool ok_tab    = arm_chain("ui.tab_container_select",             NM_HOOK_PHASE_POST, &hook_tab_container_select_post);
    const bool ok_combo  = arm_chain("ui.combobox_on_selection_changed",    NM_HOOK_PHASE_POST, &hook_combobox_selection_changed_post);
    const bool ok_lb     = arm_chain("ui.control_listbox_set_selected_index", NM_HOOK_PHASE_POST, &hook_listbox_set_selected_post);
    const bool ok_tip    = arm_chain("ui.item_popup_rebuild",               NM_HOOK_PHASE_POST, &hook_item_popup_rebuild_post);
    const bool ok_affbit = arm_chain("items.compute_affinity_bitset",       NM_HOOK_PHASE_POST, &hook_compute_affinity_bitset_post);
    const bool ok_afftgt = arm_chain("ui.stash_get_affinity_targets",       NM_HOOK_PHASE_POST, &hook_stash_get_affinity_targets_post);
    const bool ok_prop   = arm_chain("ui.parser_parse_property",            NM_HOOK_PHASE_PRE,  &hook_parser_parse_property_pre);
    const bool ok_dest   = arm_chain("ui.control_release_or_destroy",       NM_HOOK_PHASE_PRE,  &hook_control_release_or_destroy_pre);

    logger_logf("INFO",
                "[PHASE4] Armed live hooks (tab=%s combo=%s listbox=%s tooltip=%s aff_bit=%s aff_tgt=%s ui_prop=%s ui_destroy=%s)",
                ok_tab ? "OK" : "SKIP",
                ok_combo ? "OK" : "SKIP",
                ok_lb ? "OK" : "SKIP",
                ok_tip ? "OK" : "SKIP",
                ok_affbit ? "OK" : "SKIP",
                ok_afftgt ? "OK" : "SKIP",
                ok_prop ? "OK" : "SKIP",
                ok_dest ? "OK" : "SKIP");
#else
    (void)hooks;
#endif
}

bool Phase4Services::reset(HookEngine* hooks) {
    bool ok = true;
    // Unregister all active native Extend registrations BEFORE clearing build_id_/image_base_
    // so live native tables (geal.builtin_factory_table, rulesets.creator_table, ui.control_factory_map_global)
    // are restored cleanly to stock state.
    {
        uint64_t handles[kMaxGealBuiltins]{};
        size_t count = 0;
        {
            std::lock_guard<std::mutex> lock(g_geal_mutex);
            for (const auto& s : g_geal_slots) {
                if (s.handle != 0 && count < kMaxGealBuiltins) handles[count++] = s.handle;
            }
        }
        for (size_t i = 0; i < count; ++i) {
            const nm_status_t st = geal_unregister_builtin(handles[i]);
            if (st != NM_OK && st != NM_ERR_NOT_FOUND) ok = false;
        }
    }
    {
        uint64_t handles[NM_RULESET_SLOT_COUNT]{};
        size_t count = 0;
        {
            std::lock_guard<std::mutex> lock(g_ruleset_mutex);
            for (const auto& s : g_ruleset_slots) {
                if (s.handle != 0 && count < NM_RULESET_SLOT_COUNT) handles[count++] = s.handle;
            }
        }
        for (size_t i = 0; i < count; ++i) {
            const nm_status_t st = ruleset_unregister_native(handles[i]);
            if (st != NM_OK && st != NM_ERR_NOT_FOUND) ok = false;
        }
    }
    {
        std::vector<uint64_t> handles;
        {
            std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
            for (const auto& s : g_custom_ui_slots) {
                if (s.handle != 0) handles.push_back(s.handle);
            }
        }
        for (uint64_t h : handles) {
            const nm_status_t st = ui_unregister_custom_control_kind(h);
            if (st != NM_OK && st != NM_ERR_NOT_FOUND) ok = false;
        }
    }

    if (hooks && !hooks->remove_registered(installed_handles_)) ok = false;
    if (!ok) return false;
    installed_handles_.clear();

    {
        std::lock_guard<std::mutex> lock(g_p4_cb_mutex);
        g_tooltip_cb = nullptr;
        g_tooltip_ud = nullptr;
        g_affinity_cb = nullptr;
        g_affinity_ud = nullptr;
    }
    g_has_tooltip_cb.store(false, std::memory_order_release);
    g_has_affinity_cb.store(false, std::memory_order_release);

    {
        std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
        g_ui_int_subs.clear();
        g_ui_int_sub_count.store(0, std::memory_order_release);
    }
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        g_live_custom_controls.clear();
        g_live_custom_control_count.store(0, std::memory_order_release);
    }

    build_id_ = NM_BUILD_UNKNOWN;
    image_base_ = 0;
    allocator_ = nullptr;
    g_p4_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_p4_image_base.store(0, std::memory_order_release);
    return true;
}

// ============================================================================
// Rich Dynamic UI Controls (0.5.0)
// ============================================================================

nm_status_t Phase4Services::ui_create_control(
    int32_t     kind,
    void*       parent_control,
    const char* id_utf8,
    void**      out_control) const {
    if (!out_control) return NM_ERR_INVALID_ARG;
    *out_control = nullptr;
    if (kind < NM_UI_CTRL_FRAME || kind > NM_UI_CTRL_LISTBOX) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        int32_t       kind;
        void*         parent;
        std::wstring  id_w;
        void*         created = nullptr;
    } ctx{
        build_id_,
        image_base_,
        kind,
        parent_control,
        id_utf8 ? utf8_to_wide_p4(id_utf8) : std::wstring{},
        nullptr,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        using Factory0Fn = void*(NM_CALL*)(void*);
        using PoolFn     = void*(NM_CALL*)();
        using Create1Fn  = void*(NM_CALL*)(void*);

        auto call_factory = [&](const char* sym_name) -> void* {
            const uint64_t addr = sym_addr_p4(c->bid, c->base, sym_name);
            if (addr == 0) return nullptr;
            return reinterpret_cast<Factory0Fn>(static_cast<uintptr_t>(addr))(nullptr);
        };

        auto call_map_factory = [&](const wchar_t* type_name) -> void* {
            return call_map_factory_unguarded(c->bid, c->base, type_name);
        };

        bool already_attached = false;
        void* ctrl = nullptr;
        switch (c->kind) {
            case NM_UI_CTRL_FRAME: {
                const uint64_t pool_addr = sym_addr_p4(c->bid, c->base, "ui.control_pool");
                const uint64_t fc_addr   = sym_addr_p4(c->bid, c->base, "ui.frame_create");
                if (pool_addr && fc_addr) {
                    void* pool = reinterpret_cast<PoolFn>(static_cast<uintptr_t>(pool_addr))();
                    if (pool) ctrl = reinterpret_cast<Create1Fn>(static_cast<uintptr_t>(fc_addr))(pool);
                }
                break;
            }
            case NM_UI_CTRL_LABEL:
                ctrl = call_factory("ui.label_factory");
                break;
            case NM_UI_CTRL_BUTTON:
                ctrl = call_factory("ui.button_factory");
                break;
            case NM_UI_CTRL_TEXTBOX:
                ctrl = call_map_factory(L"TextBox");
                break;
            case NM_UI_CTRL_CHECKBOX:
                if (c->parent) {
                    const uint64_t cb_addr = sym_addr_p4(c->bid, c->base, "ui.checkbox_create_child");
                    if (cb_addr != 0) {
                        const size_t ch_off = off_or_p4(c->bid, "ui.control.children_container", 0xB8u);
                        ctrl = reinterpret_cast<Create1Fn>(static_cast<uintptr_t>(cb_addr))(
                            static_cast<uint8_t*>(c->parent) + ch_off);
                        already_attached = (ctrl != nullptr);
                    }
                } else {
                    ctrl = call_map_factory(L"CheckBox");
                }
                break;
            case NM_UI_CTRL_PICTURE:
                ctrl = call_factory("ui.picture_factory");
                break;
            case NM_UI_CTRL_STACK_LAYOUT:
                ctrl = call_factory("ui.stack_layout_factory");
                break;
            case NM_UI_CTRL_SCROLLABLE_FRAME:
                ctrl = call_factory("ui.scrollable_frame_factory");
                break;
            case NM_UI_CTRL_TAB_CONTAINER:
                ctrl = call_factory("ui.tab_container_factory");
                break;
            case NM_UI_CTRL_COMBOBOX:
                ctrl = call_factory("ui.combobox_factory");
                break;
            case NM_UI_CTRL_LISTBOX:
                ctrl = call_factory("ui.control_listbox_factory");
                break;
            default:
                return -1;
        }
        if (!ctrl) return -2;
        init_dynamic_control_bounds_unguarded(ctrl);

        if (!c->id_w.empty()) {
            const size_t id_off = off_or_p4(c->bid, "ui.control.id", 0x1B8u);
            const uint64_t assign_addr = sym_addr_p4(c->bid, c->base, "runtime.wstring_assign");
            if (assign_addr != 0 && ptr_readable_p4(static_cast<uint8_t*>(ctrl) + id_off, sizeof(MsvcWString))) {
                using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
                reinterpret_cast<AssignFn>(static_cast<uintptr_t>(assign_addr))(
                    static_cast<uint8_t*>(ctrl) + id_off, c->id_w.c_str(), static_cast<uint64_t>(c->id_w.size()));
            }
        }

        if (c->parent && !already_attached) {
            attach_child_unguarded(c->bid, c->base, c->parent, ctrl);
        }
        init_dynamic_label_font_unguarded(c->bid, c->base, ctrl);

        c->created = ctrl;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0 || !ctx.created) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_control = ctx.created;
    return NM_OK;
#else
    (void)parent_control;
    (void)id_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// Plain export (no ABI table slot): create any stock or registered .ui control by its factory-map type name.
// Uses g_uiControlFactoryMap (ui.control_factory_map_get + ui.control_factory_map_index) and falls back to the
// dedicated CheckBox child constructor when the map has no CheckBox factory (ui_create_control's CheckBox path).
nm_status_t Phase4Services::ui_create_control_by_name(
    void*       parent_control,
    const char* type_name_utf8,
    const char* id_utf8,
    void**      out_control) const {
    if (out_control) *out_control = nullptr;
    if (!out_control || !parent_control || !type_name_utf8) return NM_ERR_INVALID_ARG;
    bool all_space = true;
    for (const char* p = type_name_utf8; *p != '\0'; ++p) {
        if (!std::isspace(static_cast<unsigned char>(*p))) {
            all_space = false;
            break;
        }
    }
    if (all_space) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    std::size_t t_first = 0;
    while (type_name_utf8[t_first] != '\0' &&
           std::isspace(static_cast<unsigned char>(type_name_utf8[t_first]))) {
        ++t_first;
    }
    std::size_t t_last = std::strlen(type_name_utf8);
    while (t_last > t_first &&
           std::isspace(static_cast<unsigned char>(type_name_utf8[t_last - 1]))) {
        --t_last;
    }
    const std::string type_utf8(type_name_utf8 + t_first, t_last - t_first);
    const std::size_t ns_pos = type_utf8.rfind("::");
    std::string short_lower = (ns_pos == std::string::npos) ? type_utf8 : type_utf8.substr(ns_pos + 2);
    for (char& ch : short_lower) {
        ch = static_cast<char>(std::tolower(static_cast<unsigned char>(ch)));
    }
    const bool is_checkbox = (short_lower == "checkbox");

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         parent;
        std::wstring  type_w;
        std::wstring  id_w;
        bool          is_checkbox;
        void*         created = nullptr;
        bool          not_found = false;
    } ctx{
        build_id_,
        image_base_,
        parent_control,
        utf8_to_wide_p4(type_utf8.c_str()),
        id_utf8 ? utf8_to_wide_p4(id_utf8) : std::wstring{},
        is_checkbox,
        nullptr,
        false,
    };
    if (ctx.type_w.empty()) return NM_ERR_INVALID_ARG;

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        using Create1Fn = void*(NM_CALL*)(void*);

        // The factory map may key stock controls by short name or namespace-qualified name
        // (Standard:: / Layout:: / SkillControls:: / InGame::); try the exact input first, then common aliases.
        std::vector<std::wstring> candidates;
        candidates.push_back(c->type_w);
        const std::size_t sep = c->type_w.rfind(L"::");
        if (sep == std::wstring::npos) {
            candidates.push_back(L"Standard::" + c->type_w);
            candidates.push_back(L"Layout::" + c->type_w);
            candidates.push_back(L"SkillControls::" + c->type_w);
            candidates.push_back(L"InGame::" + c->type_w);
        } else {
            candidates.push_back(c->type_w.substr(sep + 2));
        }

        bool already_attached = false;
        void* ctrl = nullptr;
        for (const std::wstring& candidate : candidates) {
            ctrl = call_map_factory_unguarded(c->bid, c->base, candidate.c_str());
            if (ctrl) break;
        }

        if (!ctrl && c->is_checkbox && c->parent) {
            const uint64_t cb_addr = sym_addr_p4(c->bid, c->base, "ui.checkbox_create_child");
            if (cb_addr != 0) {
                const size_t ch_off = off_or_p4(c->bid, "ui.control.children_container", 0xB8u);
                ctrl = reinterpret_cast<Create1Fn>(static_cast<uintptr_t>(cb_addr))(
                    static_cast<uint8_t*>(c->parent) + ch_off);
                already_attached = (ctrl != nullptr);
            }
        }
        if (!ctrl) {
            c->not_found = true;
            return -2;
        }
        init_dynamic_control_bounds_unguarded(ctrl);

        if (!c->id_w.empty()) {
            const size_t id_off = off_or_p4(c->bid, "ui.control.id", 0x1B8u);
            const uint64_t assign_addr = sym_addr_p4(c->bid, c->base, "runtime.wstring_assign");
            if (assign_addr != 0 && ptr_readable_p4(static_cast<uint8_t*>(ctrl) + id_off, sizeof(MsvcWString))) {
                using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
                reinterpret_cast<AssignFn>(static_cast<uintptr_t>(assign_addr))(
                    static_cast<uint8_t*>(ctrl) + id_off, c->id_w.c_str(), static_cast<uint64_t>(c->id_w.size()));
            }
        }

        if (!already_attached) {
            attach_child_unguarded(c->bid, c->base, c->parent, ctrl);
        }
        init_dynamic_label_font_unguarded(c->bid, c->base, ctrl);

        c->created = ctrl;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (ctx.not_found) return NM_ERR_NOT_FOUND;
    if (rc != 0 || !ctx.created) return NM_ERR_GAME_EXCEPTION;
    *out_control = ctx.created;
    return NM_OK;
#else
    (void)id_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_font(void* control, const char* font_id_utf8, uint32_t font_size) const {
    if (!control) return NM_ERR_INVALID_ARG;
    const bool has_font = font_id_utf8 != nullptr && font_id_utf8[0] != '\0';
    if (!has_font && font_size == 0u) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    if (!has_font) {
        const uint64_t set_size_addr = sym_addr_p4(build_id_, image_base_, "ui.control_set_font_size");
        if (set_size_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;
        struct SizeCtx { void* ctrl; uint64_t fn; uint16_t size; } sctx{
            control,
            set_size_addr,
            static_cast<uint16_t>(std::min<uint32_t>(font_size, 0xFFFFu)),
        };
        auto sfn = [](void* raw) -> int64_t {
            auto* c = static_cast<SizeCtx*>(raw);
            if (!ptr_readable_p4(c->ctrl, 0x280u)) return -1;
            using SetFontSizeFn = void(NM_CALL*)(void*, uint16_t);
            reinterpret_cast<SetFontSizeFn>(static_cast<uintptr_t>(c->fn))(c->ctrl, c->size);
            return 0;
        };
        int64_t rc = 0;
        nm_exception_info_t ex{};
        const nm_status_t st = invoke_guarded(sfn, &sctx, &rc, &ex);
        return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
    }

    const std::wstring raw_w = utf8_to_wide_p4(font_id_utf8);
    const UiFontNameParts parts = parse_font_name_p4(raw_w);
    if (!parts.valid) return NM_ERR_INVALID_ARG;

    struct FontCtx {
        nm_build_id_t   bid;
        uint64_t        base;
        void*           ctrl;
        UiFontNameParts parts;
        uint32_t        size;
        int             result = 0; // 0 ok, -1 not found, -2 exception
    } fctx{build_id_, image_base_, control, parts, font_size, 0};
    auto ffn = [](void* raw) -> int64_t {
        auto* c = static_cast<FontCtx*>(raw);
        c->result = apply_font_style_unguarded(c->bid, c->base, c->ctrl, c->parts, c->size) ? 0 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(ffn, &fctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || fctx.result != 0) return NM_ERR_NOT_FOUND;
    return NM_OK;
#else
    (void)font_size;
    (void)font_id_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_control_color(void* control, int32_t color_slot, uint32_t rgba) const {
    if (!control) return NM_ERR_INVALID_ARG;
    if (color_slot < NM_UI_COLOR_BACKGROUND || color_slot > NM_UI_COLOR_GLOW) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        int32_t       slot;
        uint32_t      rgba;
        int           result = 0;
    } ctx{build_id_, image_base_, control, color_slot, rgba, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_style_color_unguarded(c->bid, c->base, c->ctrl, c->slot, c->rgba) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    (void)rgba;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_measure_text(void* control, const char* text_utf8,
                                            float* out_width, float* out_height) const {
    if (!control || !text_utf8 || !out_width || !out_height) return NM_ERR_INVALID_ARG;
    *out_width = 0.0f;
    *out_height = 0.0f;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.label_factory") == 0 ||
        sym_addr_p4(build_id_, image_base_, "ui.control_set_style") == 0 ||
        sym_addr_p4(build_id_, image_base_, "ui.label_update_layout") == 0 ||
        sym_addr_p4(build_id_, image_base_, "ui.control_release_or_destroy") == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        std::wstring  text;
        float         width = 0.0f;
        float         height = 0.0f;
        int           result = 0;
    } ctx{build_id_, image_base_, control, utf8_to_wide_p4(text_utf8), 0.0f, 0.0f, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = measure_text_unguarded(c->bid, c->base, c->ctrl, c->text, c->width, c->height) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    *out_width = ctx.width;
    *out_height = ctx.height;
    return NM_OK;
#else
    (void)text_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_text_align(void* control, int32_t align) const {
    if (!control || align < 0 || align > 8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.label_set_text_align") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx { nm_build_id_t bid; uint64_t base; void* ctrl; int32_t align; int result = 0; }
        ctx{build_id_, image_base_, control, align, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_text_align_unguarded(c->bid, c->base, c->ctrl, c->align) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_button_state_image(void* control, int32_t state,
                                                      const char* texture_path_utf8) const {
    if (!control || !texture_path_utf8 || state < 0 || state > 2) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.button_style_set_image") == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        int32_t       state;
        std::wstring  path;
        int           result = 0;
    } ctx{build_id_, image_base_, control, state, utf8_to_wide_p4(texture_path_utf8), 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_button_state_image_unguarded(c->bid, c->base, c->ctrl, c->state, c->path) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    (void)texture_path_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_background_texture(void* control, const char* texture_path_utf8) const {
    if (!control || !texture_path_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.style_set_background_image") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        std::wstring  path;
        bool          clear;
        int           result = 0;
    } ctx{build_id_, image_base_, control, utf8_to_wide_p4(texture_path_utf8),
          texture_path_utf8[0] == '\0', 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_style_image_slot_unguarded(
            c->bid, c->base, c->ctrl, 0x58u, "ui.style_set_background_image", c->path, c->clear) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_border_sprites(void* control, const char* const* paths_utf8, uint32_t count) const {
    if (!control || count > 8u || (count > 0u && paths_utf8 == nullptr)) return NM_ERR_INVALID_ARG;
    if (count != 0u && count != 1u && count != 8u) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.style_set_border_images") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        nm_build_id_t        bid;
        uint64_t             base;
        void*                ctrl;
        std::vector<std::wstring> paths;
        bool                 clear;
        int                  result = 0;
    } ctx{build_id_, image_base_, control, {}, count == 0u, 0};
    for (uint32_t i = 0; i < count; ++i) {
        ctx.paths.emplace_back(paths_utf8[i] ? utf8_to_wide_p4(paths_utf8[i]) : std::wstring{});
    }
    bool all_empty = ctx.paths.empty();
    if (!all_empty) {
        all_empty = true;
        for (const auto& p : ctx.paths) {
            if (!p.empty()) { all_empty = false; break; }
        }
    }
    ctx.clear = all_empty;
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_border_sprites_unguarded(c->bid, c->base, c->ctrl, c->paths, c->clear) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_set_auto_size(void* control, int32_t auto_width, int32_t auto_height) const {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.layout_set_auto_size") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        bool          aw;
        bool          ah;
        int           result = 0;
    } ctx{build_id_, image_base_, control, auto_width != 0, auto_height != 0, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = set_auto_size_unguarded(c->bid, c->base, c->ctrl, c->aw, c->ah) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    (void)auto_width;
    (void)auto_height;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_textbox_set_empty_text(void* control, const char* text_utf8) const {
    if (!control || !text_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (sym_addr_p4(build_id_, image_base_, "ui.textbox_set_empty_text") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    if (sym_addr_p4(build_id_, image_base_, "runtime.wstring_assign") == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        std::wstring  text;
        int           result = 0;
    } ctx{build_id_, image_base_, control, utf8_to_wide_p4(text_utf8), 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->result = textbox_set_empty_text_unguarded(c->bid, c->base, c->ctrl, c->text) ? 1 : -1;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0 || ctx.result != 1) return NM_ERR_INVALID_ARG;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_picture_set_texture(void* picture_control, const char* texture_path_utf8) const {
    return ui_picture_set_texture_ex(picture_control, texture_path_utf8, 0);
}

nm_status_t Phase4Services::ui_picture_set_texture_ex(
    void*       picture_control,
    const char* texture_path_utf8,
    int32_t     resize_to_image) const {
    if (!picture_control || !texture_path_utf8 || texture_path_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t load_source_addr = sym_addr_p4(build_id_, image_base_, "ui.picture_load_source_image");
    const uint64_t from_path_addr = sym_addr_p4(build_id_, image_base_, "ui.image_handle_from_path");
    const uint64_t set_img_addr   = sym_addr_p4(build_id_, image_base_, "ui.picture_set_image");
    const uint64_t rel_addr       = sym_addr_p4(build_id_, image_base_, "ui.image_handle_release");
    const uint64_t img_vt         = sym_addr_p4(build_id_, image_base_, "ui.vtable_image_handle");
    if (from_path_addr == 0 || set_img_addr == 0 || img_vt == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const std::string path_utf8(texture_path_utf8);
    const bool has_dds_ext = path_utf8.size() >= 4u &&
        path_utf8[path_utf8.size() - 4u] == '.' &&
        std::tolower(static_cast<unsigned char>(path_utf8[path_utf8.size() - 3u])) == 'd' &&
        std::tolower(static_cast<unsigned char>(path_utf8[path_utf8.size() - 2u])) == 'd' &&
        std::tolower(static_cast<unsigned char>(path_utf8[path_utf8.size() - 1u])) == 's';

    struct Ctx {
        void*        pic;
        size_t       iface_off;
        uint64_t     load_source;
        uint64_t     from_path;
        uint64_t     set_img;
        uint64_t     rel_img;
        uint64_t     img_vt;
        std::wstring path_w;
        uint8_t      resize_flag;
        bool         use_source;
    } ctx{
        picture_control,
        off_or_p4(build_id_, "ui.picture.image_iface", 0x220u),
        load_source_addr,
        from_path_addr,
        set_img_addr,
        rel_addr,
        img_vt,
        utf8_to_wide_p4(texture_path_utf8),
        static_cast<uint8_t>(resize_to_image ? 1u : 0u),
        has_dds_ext && load_source_addr != 0,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(static_cast<const uint8_t*>(c->pic) + c->iface_off, sizeof(void*))) return -1;
        if (c->use_source) {
            struct WStringView16 { const wchar_t* ptr; size_t len; } view{c->path_w.c_str(), c->path_w.size()};
            using LoadSourceFn = void(NM_CALL*)(void*, const WStringView16*, uint8_t, uint8_t);
            reinterpret_cast<LoadSourceFn>(static_cast<uintptr_t>(c->load_source))(
                static_cast<uint8_t*>(c->pic) + c->iface_off, &view, c->resize_flag, 1u);
            return 0;
        }
        ImageHandle16 h{c->img_vt, nullptr};
        using FromPathFn = ImageHandle16*(NM_CALL*)(ImageHandle16*, const wchar_t*);
        using SetImgFn   = void(NM_CALL*)(void*, ImageHandle16*, uint8_t);
        using RelFn      = void(NM_CALL*)(void*);
        reinterpret_cast<FromPathFn>(static_cast<uintptr_t>(c->from_path))(&h, c->path_w.c_str());
        // NOTE #129: Picture::SetImage expects rcx = pic + 0x220 (image interface subobject), r8b = resize_to_image!
        reinterpret_cast<SetImgFn>(static_cast<uintptr_t>(c->set_img))(
            static_cast<uint8_t*>(c->pic) + c->iface_off, &h, c->resize_flag);
        if (h.img_obj != nullptr && c->rel_img != 0) {
            reinterpret_cast<RelFn>(static_cast<uintptr_t>(c->rel_img))(h.img_obj);
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)resize_to_image;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_scrollable_get_scroll(void* ctrl, float* out_offset, float* out_max) const {
    if (!ctrl || !out_offset || !out_max) return NM_ERR_INVALID_ARG;
    *out_offset = 0.0f;
    *out_max = 0.0f;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        float         offset = 0.0f;
        float         max_val = 0.0f;
    } ctx{build_id_, ctrl, 0.0f, 0.0f};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* v_sb = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.scrollable_frame.v_scrollbar", 0x2E8u), v_sb)) return -1;
        if (!v_sb) return 0;
        uint64_t val = 0;
        uint64_t mx = 0;
        (void)read_mem_p4(v_sb, off_or_p4(c->bid, "ui.scrollbar.value", 0x368u), val);
        (void)read_mem_p4(v_sb, off_or_p4(c->bid, "ui.scrollbar.max", 0x390u), mx);
        c->offset = static_cast<float>(val);
        c->max_val = static_cast<float>(mx);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_offset = ctx.offset;
    *out_max = ctx.max_val;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_scrollable_set_scroll(void* ctrl, float offset) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t set_val_addr = sym_addr_p4(build_id_, image_base_, "ui.scrollbar_set_value");
    const uint64_t upd_addr     = sym_addr_p4(build_id_, image_base_, "ui.scrollable_frame_update_layout");
    if (set_val_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint64_t      set_val;
        uint64_t      upd_layout;
        uint64_t      pos;
    } ctx{
        build_id_,
        ctrl,
        set_val_addr,
        upd_addr,
        (offset > 0.0f) ? static_cast<uint64_t>(offset) : 0ull,
    };
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* v_sb = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.scrollable_frame.v_scrollbar", 0x2E8u), v_sb)) return -1;
        if (v_sb) {
            using SetValFn = void(NM_CALL*)(void*, uint64_t);
            reinterpret_cast<SetValFn>(static_cast<uintptr_t>(c->set_val))(v_sb, c->pos);
        }
        if (c->upd_layout != 0) {
            using UpdFn = void(NM_CALL*)(void*);
            reinterpret_cast<UpdFn>(static_cast<uintptr_t>(c->upd_layout))(c->ctrl);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)offset;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_scrollable_get_content(void* ctrl, void** out_content) const {
    if (!ctrl || !out_content) return NM_ERR_INVALID_ARG;
    // Per #129: ScrollableFrame content children live directly in Control+0xb8 (skipping scrollbars).
    *out_content = ctrl;
    return NM_OK;
}

nm_status_t Phase4Services::ui_tab_container_get_count(void* ctrl, uint32_t* out_count) const {
    if (!ctrl || !out_count) return NM_ERR_INVALID_ARG;
    *out_count = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint32_t      count = 0;
    } ctx{build_id_, ctrl, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t* begin = nullptr;
        uint8_t* end = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.tabs_begin", 0x308u), begin) ||
            !read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.tabs_end", 0x310u), end)) {
            return -1;
        }
        if (!begin || !end || end < begin) return 0;
        const size_t n = static_cast<size_t>(end - begin) / kTabEntryStride;
        if (n > 1024u) return -2;
        c->count = static_cast<uint32_t>(n);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_count = ctx.count;
    return NM_OK;
    #else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    #endif
}

nm_status_t Phase4Services::ui_tab_container_set_colors(
    void*    ctrl,
    uint32_t index,
    uint32_t background_argb,
    uint32_t foreground_argb,
    uint32_t color_mask) const {
    constexpr uint32_t kMaskBackground = 1u;
    constexpr uint32_t kMaskForeground = 2u;
    if (!ctrl || (color_mask & ~(kMaskBackground | kMaskForeground)) != 0u || color_mask == 0u) {
        return NM_ERR_INVALID_ARG;
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint32_t      index;
        uint32_t      background;
        uint32_t      foreground;
        uint32_t      mask;
    } ctx{build_id_, ctrl, index, background_argb, foreground_argb, color_mask};
    // Every native read/write happens inside one guarded call: read/write helpers first validate the whole
    // TabContainer vector and all target addresses, so a stale control, malformed vector or changed build
    // layout cannot turn into a process-killing access violation on the game thread.
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t* begin = nullptr;
        uint8_t* end = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.tabs_begin", 0x308u), begin) ||
            !read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.tabs_end", 0x310u), end) ||
            !begin || !end || end < begin) {
            return -1;
        }
        const size_t stride = static_cast<size_t>(
            off_or_p4(c->bid, "ui.tab_container.tab_entry_stride", kTabEntryStride));
        if (stride < kTabEntryStride) return -2;
        const size_t bytes = static_cast<size_t>(end - begin);
        if ((bytes % stride) != 0u) return -3;
        const size_t count = bytes / stride;
        if (count > 1024u || static_cast<size_t>(c->index) >= count) return -4;

        uint8_t* entry = begin + static_cast<size_t>(c->index) * stride;
        if (!ptr_readable_p4(entry, stride)) return -5;
        const size_t entry_button_off = off_or_p4(c->bid, "ui.tab_container.tab_entry_button", 0x88u);
        const size_t entry_bg_off = off_or_p4(c->bid, "ui.tab_container.tab_entry_bg_color", 0x20u);
        const size_t entry_fg_off = off_or_p4(c->bid, "ui.tab_container.tab_entry_fg_color", 0x24u);
        if (entry_button_off > stride - sizeof(void*) ||
            entry_bg_off > stride - sizeof(uint32_t) ||
            entry_fg_off > stride - sizeof(uint32_t)) {
            return -5;
        }
        void* button = nullptr;
        if (!read_mem_p4(entry, entry_button_off, button) || !button) return -6;

        const size_t button_bg_off = off_or_p4(c->bid, "ui.tab_container.tab_button_bg_color", 0x330u);
        const size_t button_fg_off = off_or_p4(c->bid, "ui.tab_container.tab_button_fg_color", 0x334u);
        uint8_t* button_bytes = static_cast<uint8_t*>(button);

        // Validate every destination before the first mutation so the entry and button copies cannot diverge.
        if ((c->mask & kMaskBackground) != 0u &&
            (!ptr_writable(entry + entry_bg_off, sizeof(uint32_t)) ||
             !ptr_writable(button_bytes + button_bg_off, sizeof(uint32_t)))) {
            return -7;
        }
        if ((c->mask & kMaskForeground) != 0u &&
            (!ptr_writable(entry + entry_fg_off, sizeof(uint32_t)) ||
             !ptr_writable(button_bytes + button_fg_off, sizeof(uint32_t)))) {
            return -8;
        }
        if ((c->mask & kMaskBackground) != 0u) {
            std::memcpy(entry + entry_bg_off, &c->background, sizeof(uint32_t));
            std::memcpy(button_bytes + button_bg_off, &c->background, sizeof(uint32_t));
        }
        if ((c->mask & kMaskForeground) != 0u) {
            std::memcpy(entry + entry_fg_off, &c->foreground, sizeof(uint32_t));
            std::memcpy(button_bytes + button_fg_off, &c->foreground, sizeof(uint32_t));
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return (rc >= -4) ? NM_ERR_INVALID_ARG : NM_ERR_GAME_EXCEPTION;
    return NM_OK;
#else
    (void)index;
    (void)background_argb;
    (void)foreground_argb;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_tab_container_get_active(void* ctrl, int32_t* out_index) const {
    if (!ctrl || !out_index) return NM_ERR_INVALID_ARG;
    *out_index = -1;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        int32_t       active = -1;
    } ctx{build_id_, ctrl, -1};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t has_val = 0;
        uint64_t idx = 0;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.active_tab_has_value", 0x328u), has_val)) {
            return -1;
        }
        if (has_val != 0 && read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.tab_container.active_tab_index", 0x320u), idx)) {
            c->active = static_cast<int32_t>(idx);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_index = ctx.active;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_tab_container_select(void* ctrl, int32_t index) const {
    if (!ctrl || index < 0) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t sel_addr = sym_addr_p4(build_id_, image_base_, "ui.tab_container_select");
    if (sel_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        uint64_t fn_addr;
        uint64_t idx;
    } ctx{ctrl, sel_addr, static_cast<uint64_t>(index)};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x330u)) return -1;
        using SelFn = void(NM_CALL*)(void*, uint64_t);
        reinterpret_cast<SelFn>(static_cast<uintptr_t>(c->fn_addr))(c->ctrl, c->idx);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_tab_container_add_tab(
    void*       ctrl,
    const char* label_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page) const {
    return ui_tab_container_add_tab_ex(ctrl, label_utf8, nullptr, style, hidden, out_page);
}

nm_status_t Phase4Services::ui_tab_container_add_tab_ex(
    void*       ctrl,
    const char* label_utf8,
    const char* icon_path_utf8,
    uint32_t    style,
    int32_t     hidden,
    void**      out_page) const {
    if (!ctrl || !label_utf8 || !out_page) return NM_ERR_INVALID_ARG;
    *out_page = nullptr;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t add_addr       = sym_addr_p4(build_id_, image_base_, "ui.tab_container_add_tab");
    const uint64_t img_vt         = sym_addr_p4(build_id_, image_base_, "ui.vtable_image_handle");
    const uint64_t from_path_addr = sym_addr_p4(build_id_, image_base_, "ui.image_handle_from_path");
    if (add_addr == 0 || img_vt == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        uint64_t      add_addr;
        uint64_t      img_vt;
        uint64_t      from_path_addr;
        std::wstring  label_w;
        std::wstring  icon_w;
        uint32_t      style;
        uint8_t       hidden;
        void*         page = nullptr;
    } ctx{
        build_id_,
        image_base_,
        ctrl,
        add_addr,
        img_vt,
        from_path_addr,
        utf8_to_wide_p4(label_utf8),
        (icon_path_utf8 && icon_path_utf8[0] != '\0') ? utf8_to_wide_p4(icon_path_utf8) : std::wstring{},
        style,
        static_cast<uint8_t>(hidden ? 1 : 0),
        nullptr,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x330u)) return -1;

        alignas(16) MsvcWString label_ws{};
        init_msvc_ws_unguarded(c->bid, c->base, label_ws, c->label_w);

        // CRITICAL #131 6-arg Win64 ABI:
        //   rcx = tc, rdx = &label_ws (destroyed by callee!), r8d = style, r9 = 0 (unused),
        //   [rsp+0x20] = non-null 16B ImageHandle (released by callee at 0x18de7dc!), [rsp+0x28] = hidden
        ImageHandle16 opt_img{c->img_vt, nullptr};
        if (!c->icon_w.empty() && c->from_path_addr != 0) {
            using FromPathFn = ImageHandle16*(NM_CALL*)(ImageHandle16*, const wchar_t*);
            reinterpret_cast<FromPathFn>(static_cast<uintptr_t>(c->from_path_addr))(&opt_img, c->icon_w.c_str());
        }
        using AddTabFn = void*(NM_CALL*)(void*, MsvcWString*, uint32_t, uint64_t, ImageHandle16*, uint8_t);
        c->page = reinterpret_cast<AddTabFn>(static_cast<uintptr_t>(c->add_addr))(
            c->ctrl, &label_ws, c->style, 0ull, &opt_img, c->hidden);
        return c->page ? 0 : -2;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0 || !ctx.page) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_page = ctx.page;
    return NM_OK;
#else
    (void)icon_path_utf8;
    (void)style;
    (void)hidden;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_tab_container_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    if (!ctrl || !cb || !out_sub) return NM_ERR_INVALID_ARG;
    const uint64_t tok = kPhase4UiTokenTag | g_next_ui_int_token.fetch_add(1u, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
        g_ui_int_subs.push_back(UiIntSubEntry{tok, NM_UI_CTRL_TAB_CONTAINER, ctrl, cb, user_data});
        g_ui_int_sub_count.store(g_ui_int_subs.size(), std::memory_order_release);
    }
    *out_sub = tok;
    return NM_OK;
}

nm_status_t Phase4Services::ui_combobox_get_count(void* ctrl, uint32_t* out_count) const {
    if (!ctrl || !out_count) return NM_ERR_INVALID_ARG;
    *out_count = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint32_t      count = 0;
    } ctx{build_id_, ctrl, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t* begin = nullptr;
        uint8_t* end = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.combobox.items_begin", 0x658u), begin) ||
            !read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.combobox.items_end", 0x660u), end)) {
            return -1;
        }
        if (!begin || !end || end < begin) return 0;
        const size_t n = static_cast<size_t>(end - begin) / kComboBoxItemStride;
        if (n > 8192u) return -2;
        c->count = static_cast<uint32_t>(n);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_count = ctx.count;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_get_selected(void* ctrl, int32_t* out_index) const {
    if (!ctrl || !out_index) return NM_ERR_INVALID_ARG;
    *out_index = -1;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        int32_t       sel = -1;
    } ctx{build_id_, ctrl, -1};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t has_val = 0;
        uint64_t idx = 0;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.combobox.selected_has_value", 0x4F0u), has_val)) return -1;
        if (has_val != 0 && read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.combobox.selected_index", 0x4E8u), idx)) {
            c->sel = static_cast<int32_t>(idx);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_index = ctx.sel;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

#if defined(_WIN32)
namespace {
// True when ctrl is a ComboBox: its items interface (ctrl + iface_off) carries the ComboBox items vtable.
bool is_combobox_p4(void* ctrl, size_t iface_off, uint64_t iface_vtable) {
    void* vtable = nullptr;
    return read_mem_p4(ctrl, iface_off, vtable) &&
           reinterpret_cast<uint64_t>(vtable) == iface_vtable;
}
}  // namespace
#endif

nm_status_t Phase4Services::ui_combobox_is_open(void* ctrl, int32_t* out_open) const {
    if (!ctrl || !out_open) return NM_ERR_INVALID_ARG;
    *out_open = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t iface_vtable = sym_addr_p4(build_id_, image_base_, "ui.vtable_combobox_items_iface");
    if (iface_vtable == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        void*    ctrl;
        uint64_t iface_vtable;
        size_t   iface_off;
        size_t   open_off;
        uint8_t  open = 0;
    } ctx{
        ctrl,
        iface_vtable,
        off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u),
        off_or_p4(build_id_, "ui.combobox.is_open", 0x508u),
        0,
    };
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!is_combobox_p4(c->ctrl, c->iface_off, c->iface_vtable)) return -2;
        // 1 while the dropdown list is shown; the game clears it on a pick, a second click or a click elsewhere.
        return read_mem_p4(c->ctrl, c->open_off, c->open) ? 0 : -1;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return rc == -2 ? NM_ERR_INVALID_ARG : NM_ERR_GAME_EXCEPTION;
    *out_open = ctx.open != 0 ? 1 : 0;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_close_dropdown(void* ctrl, int32_t* out_closed) const {
    if (!ctrl || !out_closed) return NM_ERR_INVALID_ARG;
    *out_closed = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t set_focus = sym_addr_p4(build_id_, image_base_, "ui.mgr_set_focus");
    const uint64_t iface_vtable = sym_addr_p4(build_id_, image_base_, "ui.vtable_combobox_items_iface");
    if (set_focus == 0 || iface_vtable == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        void*    ctrl;
        uint64_t set_focus;
        uint64_t iface_vtable;
        size_t   iface_off;
        size_t   open_off;
        size_t   mgr_off;
        size_t   focused_off;
        size_t   parent_off;
        uint8_t  closed = 0;
    } ctx{
        ctrl,
        set_focus,
        iface_vtable,
        off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u),
        off_or_p4(build_id_, "ui.combobox.is_open", 0x508u),
        off_or_p4(build_id_, "ui.control.ui_manager", 0x148u),
        off_or_p4(build_id_, "ui.manager.focused", 0x208u),
        off_or_p4(build_id_, "ui.control.parent", 0x1e0u),
    };
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!is_combobox_p4(c->ctrl, c->iface_off, c->iface_vtable)) return -2;
        uint8_t open = 0;
        if (!read_mem_p4(c->ctrl, c->open_off, open)) return -1;
        if (open == 0) return 0;
        void* mgr = nullptr;
        void* focused = nullptr;
        if (!read_mem_p4(c->ctrl, c->mgr_off, mgr) || !mgr || !read_mem_p4(mgr, c->focused_off, focused)) return -1;
        // The game closes the list when the combo box loses focus (a click elsewhere), so do the same: clear the
        // focus if it is on the combo box or inside it. Calling the bare close routine leaves the focus there and
        // the game reopens the list. The game's focus-lost handler uses the same parent-chain test to keep the list
        // open while the focus is inside the combo box, so an open list always has the focus in this chain.
        bool inside = false;
        for (int depth = 0; focused && depth < 64; ++depth) {
            if (focused == c->ctrl) {
                inside = true;
                break;
            }
            if (!read_mem_p4(focused, c->parent_off, focused)) return -1;
        }
        if (!inside) return 0;
        using SetFocusFn = uint8_t(NM_CALL*)(void*, void*, uint8_t);
        reinterpret_cast<SetFocusFn>(static_cast<uintptr_t>(c->set_focus))(mgr, nullptr, 0);
        if (!read_mem_p4(c->ctrl, c->open_off, open)) return -1;
        c->closed = open == 0 ? 1 : 0;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return rc == -2 ? NM_ERR_INVALID_ARG : NM_ERR_GAME_EXCEPTION;
    *out_closed = ctx.closed;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_get_drop_height(void* ctrl, int32_t* out_height) const {
    if (!ctrl || !out_height) return NM_ERR_INVALID_ARG;
    *out_height = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t iface_vtable = sym_addr_p4(build_id_, image_base_, "ui.vtable_combobox_items_iface");
    if (iface_vtable == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        void*    ctrl;
        uint64_t iface_vtable;
        size_t   iface_off;
        size_t   off;
        int32_t  height = 0;
    } ctx{ctrl, iface_vtable, off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u),
          off_or_p4(build_id_, "ui.combobox.drop_height", 0x50cu), 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!is_combobox_p4(c->ctrl, c->iface_off, c->iface_vtable)) return -2;
        return read_mem_p4(c->ctrl, c->off, c->height) ? 0 : -1;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return rc == -2 ? NM_ERR_INVALID_ARG : NM_ERR_GAME_EXCEPTION;
    *out_height = ctx.height;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_set_drop_height(void* ctrl, int32_t height) const {
    if (!ctrl || height <= 0) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    // Only call through the items interface when it really is a ComboBox's (checked against the vtable address).
    const uint64_t iface_vtable = sym_addr_p4(build_id_, image_base_, "ui.vtable_combobox_items_iface");
    if (iface_vtable == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    const size_t iface_off = off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u);
    const size_t height_off = off_or_p4(build_id_, "ui.combobox.drop_height", 0x50cu);
    if (height_off <= iface_off) return NM_ERR_SYMBOL_NOT_FOUND;
    struct Ctx {
        void*    ctrl;
        size_t   iface_off;
        uint32_t store_disp;
        uint64_t iface_vtable;
        int32_t  height;
    } ctx{ctrl, iface_off, static_cast<uint32_t>(height_off - iface_off), iface_vtable, height};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        // The .ui parser sets `drop_height` through slot 1 of the items interface (cb + 0x418): it stores the
        // height and re-lays the combo box out.
        if (!is_combobox_p4(c->ctrl, c->iface_off, c->iface_vtable)) return -2;
        uint8_t* iface = static_cast<uint8_t*>(c->ctrl) + c->iface_off;
        void** vtable = nullptr;
        void* setter = nullptr;
        if (!read_mem_p4(iface, 0, vtable) || !read_mem_p4(vtable, sizeof(void*), setter) || !setter) return -1;
        // Slot 1 has no Address Library entry, so check its first instruction before calling it on any build:
        // `mov [rcx+disp32], edx` storing at the drop height (disp = drop_height - items_iface, 0xF4 on 3.29.3d).
        uint16_t opcode = 0;
        uint32_t disp = 0;
        if (!read_mem_p4(setter, 0, opcode) || !read_mem_p4(setter, 2, disp)) return -1;
        if (opcode != 0x9189u || disp != c->store_disp) return -3;
        using SetDropHeightFn = void(NM_CALL*)(void*, int32_t);
        reinterpret_cast<SetDropHeightFn>(setter)(iface, c->height);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == 0) return NM_OK;
    if (rc == -2) return NM_ERR_INVALID_ARG;
    return rc == -3 ? NM_ERR_SYMBOL_UNVERIFIED : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_set_selected(void* ctrl, int32_t index) const {
    if (!ctrl || index < 0) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_addr = sym_addr_p4(build_id_, image_base_, "ui.combobox_set_selected_index");
    if (fn_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        uint64_t fn_addr;
        uint64_t idx;
    } ctx{ctrl, fn_addr, static_cast<uint64_t>(index)};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x510u)) return -1;
        using SetSelFn = uint8_t(NM_CALL*)(void*, uint64_t);
        reinterpret_cast<SetSelFn>(static_cast<uintptr_t>(c->fn_addr))(c->ctrl, c->idx);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_add_item(
    void*       ctrl,
    const char* text_utf8,
    int32_t     enabled,
    uint32_t    tag,
    uint32_t*   out_index) const {
    if (!ctrl || !text_utf8) return NM_ERR_INVALID_ARG;
    if (out_index) *out_index = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t add_addr = sym_addr_p4(build_id_, image_base_, "ui.combobox_add_item");
    if (add_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        size_t        iface_off;
        uint64_t      add_addr;
        std::wstring  text_w;
        uint8_t       enabled;
        uint32_t      tag;
        uint32_t      out_idx = 0;
    } ctx{
        build_id_,
        image_base_,
        ctrl,
        off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u),
        add_addr,
        utf8_to_wide_p4(text_utf8),
        static_cast<uint8_t>(enabled ? 1 : 0),
        tag,
        0,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(static_cast<const uint8_t*>(c->ctrl) + c->iface_off, sizeof(void*))) return -1;
        alignas(16) MsvcWString ws{};
        init_msvc_ws_unguarded(c->bid, c->base, ws, c->text_w);
        alignas(16) MsvcStdFunc64 empty_cb{};
        std::memset(&empty_cb, 0, sizeof(empty_cb));
        // NOTE #129: ComboBox::AddItem takes rcx = cb + 0x418!
        using AddItemFn = uint64_t(NM_CALL*)(void*, const MsvcWString*, const MsvcStdFunc64*, uint8_t, uint32_t);
        const uint64_t idx = reinterpret_cast<AddItemFn>(static_cast<uintptr_t>(c->add_addr))(
            static_cast<uint8_t*>(c->ctrl) + c->iface_off, &ws, &empty_cb, c->enabled, c->tag);
        destroy_msvc_ws_unguarded(c->bid, c->base, ws);
        c->out_idx = static_cast<uint32_t>(idx);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    if (out_index) *out_index = ctx.out_idx;
    return NM_OK;
#else
    (void)enabled;
    (void)tag;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_clear(void* ctrl) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t clr_addr = sym_addr_p4(build_id_, image_base_, "ui.combobox_clear_items");
    if (clr_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        size_t   iface_off;
        uint64_t clr_addr;
    } ctx{ctrl, off_or_p4(build_id_, "ui.combobox.items_iface", 0x418u), clr_addr};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(static_cast<const uint8_t*>(c->ctrl) + c->iface_off, sizeof(void*))) return -1;
        // NOTE #129: ComboBox::ClearItems takes rcx = cb + 0x418!
        using ClrFn = void(NM_CALL*)(void*);
        reinterpret_cast<ClrFn>(static_cast<uintptr_t>(c->clr_addr))(static_cast<uint8_t*>(c->ctrl) + c->iface_off);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_combobox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    if (!ctrl || !cb || !out_sub) return NM_ERR_INVALID_ARG;
    const uint64_t tok = kPhase4UiTokenTag | g_next_ui_int_token.fetch_add(1u, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
        g_ui_int_subs.push_back(UiIntSubEntry{tok, NM_UI_CTRL_COMBOBOX, ctrl, cb, user_data});
        g_ui_int_sub_count.store(g_ui_int_subs.size(), std::memory_order_release);
    }
    *out_sub = tok;
    return NM_OK;
}

nm_status_t Phase4Services::ui_listbox_get_count(void* ctrl, uint32_t* out_count) const {
    if (!ctrl || !out_count) return NM_ERR_INVALID_ARG;
    *out_count = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint32_t      count = 0;
    } ctx{build_id_, ctrl, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t* begin = nullptr;
        uint8_t* end = nullptr;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.control_listbox.items_begin", 0x4A8u), begin) ||
            !read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.control_listbox.items_end", 0x4B0u), end)) {
            return -1;
        }
        if (!begin || !end || end < begin) return 0;
        const size_t n = static_cast<size_t>(end - begin) / kListBoxItemStride;
        if (n > 8192u) return -2;
        c->count = static_cast<uint32_t>(n);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_count = ctx.count;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_listbox_get_selected(void* ctrl, int32_t* out_index) const {
    if (!ctrl || !out_index) return NM_ERR_INVALID_ARG;
    *out_index = -1;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        int32_t       sel = -1;
    } ctx{build_id_, ctrl, -1};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint8_t has_val = 0;
        uint64_t idx = 0;
        if (!read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.control_listbox.selected_has_value", 0x498u), has_val)) {
            return -1;
        }
        if (has_val != 0 && read_mem_p4(c->ctrl, off_or_p4(c->bid, "ui.control_listbox.selected_index", 0x490u), idx)) {
            c->sel = static_cast<int32_t>(idx);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_index = ctx.sel;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_listbox_set_selected(void* ctrl, int32_t index) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t set_addr = sym_addr_p4(build_id_, image_base_, "ui.control_listbox_set_selected_index");
    const uint64_t clr_addr = sym_addr_p4(build_id_, image_base_, "ui.control_listbox_clear_selection");
    if (index < 0 && clr_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    if (index >= 0 && set_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        uint64_t set_addr;
        uint64_t clr_addr;
        int32_t  index;
    } ctx{ctrl, set_addr, clr_addr, index};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x4B8u)) return -1;
        if (c->index < 0) {
            using ClrFn = void(NM_CALL*)(void*);
            reinterpret_cast<ClrFn>(static_cast<uintptr_t>(c->clr_addr))(c->ctrl);
        } else {
            using SetFn = uint8_t(NM_CALL*)(void*, uint64_t);
            reinterpret_cast<SetFn>(static_cast<uintptr_t>(c->set_addr))(c->ctrl, static_cast<uint64_t>(c->index));
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)index;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_listbox_insert_item(
    void*    ctrl,
    uint32_t index,
    void*    child_control,
    uint64_t item_user_data) const {
    if (!ctrl || !child_control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t ins_addr = sym_addr_p4(build_id_, image_base_, "ui.control_listbox_insert_item");
    if (ins_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        uint64_t ins_addr;
        uint64_t index;
        void*    child;
        uint64_t user_data;
    } ctx{ctrl, ins_addr, static_cast<uint64_t>(index), child_control, item_user_data};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x4B8u)) return -1;
        // CRITICAL #131 4-arg Win64 ABI: (lb, index, child, userData)
        using InsFn = uint8_t(NM_CALL*)(void*, uint64_t, void*, uint64_t);
        reinterpret_cast<InsFn>(static_cast<uintptr_t>(c->ins_addr))(c->ctrl, c->index, c->child, c->user_data);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)index;
    (void)item_user_data;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_listbox_clear(void* ctrl) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t clr_addr = sym_addr_p4(build_id_, image_base_, "ui.control_listbox_clear_items");
    if (clr_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        void*    ctrl;
        uint64_t clr_addr;
    } ctx{ctrl, clr_addr};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p4(c->ctrl, 0x4B8u)) return -1;
        using ClrFn = void(NM_CALL*)(void*);
        reinterpret_cast<ClrFn>(static_cast<uintptr_t>(c->clr_addr))(c->ctrl);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::ui_listbox_subscribe_changed(
    void*                      ctrl,
    nm_ui_int_event_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_sub) {
    if (!ctrl || !cb || !out_sub) return NM_ERR_INVALID_ARG;
    const uint64_t tok = kPhase4UiTokenTag | g_next_ui_int_token.fetch_add(1u, std::memory_order_relaxed);
    {
        std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
        g_ui_int_subs.push_back(UiIntSubEntry{tok, NM_UI_CTRL_LISTBOX, ctrl, cb, user_data});
        g_ui_int_sub_count.store(g_ui_int_subs.size(), std::memory_order_release);
    }
    *out_sub = tok;
    return NM_OK;
}

bool Phase4Services::try_ui_unsubscribe(uint64_t token) {
    if ((token & kPhase4UiTokenTag) == 0) return false;
    std::lock_guard<std::mutex> lock(g_ui_int_sub_mutex);
    const auto it = std::remove_if(g_ui_int_subs.begin(), g_ui_int_subs.end(),
                                   [token](const UiIntSubEntry& e) { return e.token == token; });
    if (it == g_ui_int_subs.end()) return false;
    g_ui_int_subs.erase(it, g_ui_int_subs.end());
    g_ui_int_sub_count.store(g_ui_int_subs.size(), std::memory_order_release);
    return true;
}

// ============================================================================
// Stock Item Tooltip Augmentation (0.5.0)
// ============================================================================

nm_status_t Phase4Services::tooltip_set_item_augment_callback(nm_tooltip_augment_callback_t cb, void* user_data) {
    std::lock_guard<std::mutex> lock(g_p4_cb_mutex);
    g_tooltip_cb = cb;
    g_tooltip_ud = cb ? user_data : nullptr;
    g_has_tooltip_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase4Services::tooltip_add_item_section(
    void*       popup_control,
    const char* text_utf8,
    uint32_t    rgba,
    int32_t     add_separator) const {
    if (!popup_control || !text_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t lbl_fac  = sym_addr_p4(build_id_, image_base_, "ui.label_factory");
    const uint64_t sep_fn   = sym_addr_p4(build_id_, image_base_, "ui.item_popup_create_separator");
    const uint64_t layout_fn = sym_addr_p4(build_id_, image_base_, "ui.layout_update");
    if (lbl_fac == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const std::string colored_utf8 = format_label_rich_text_color(text_utf8, rgba);
    uint32_t frame_style = 0u;
    uint8_t is_compact = 0u;
    if (g_active_tooltip_rebuild.popup == popup_control) {
        frame_style = g_active_tooltip_rebuild.frame_style;
        is_compact = g_active_tooltip_rebuild.is_compact;
    }

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         popup;
        uint64_t      lbl_fac;
        uint64_t      sep_fn;
        uint64_t      layout_fn;
        std::wstring  text_w;
        int32_t       add_sep;
        uint32_t      frame_style;
        uint8_t       is_compact;
    } ctx{
        build_id_,
        image_base_,
        popup_control,
        lbl_fac,
        sep_fn,
        layout_fn,
        utf8_to_wide_p4(colored_utf8.c_str()),
        add_separator,
        frame_style,
        is_compact,
    };

    auto fn = [](void* raw) -> int64_t {
        constexpr uint16_t kTagItemPopupSeparator = 0x3621u;
        auto* c = static_cast<Ctx*>(raw);
        void* body = nullptr;
        if (!read_mem_p4(c->popup, off_or_p4(c->bid, "ui.item_popup.body_container", 0x3E8u), body) || !body) {
            body = c->popup;
        }

        // Inspect existing visible children in body_container so we:
        //   1. Never emit an orphan top separator on an empty-body Normal item tooltip, nor consecutive separators.
        //   2. Restore standard 10px body padding when appending the first visible child to an empty body_container
        //      (ItemPopup::Rebuild sets padding to {0,0,0,0} when body_container has 0 visible children).
        const size_t begin_off = off_or_p4(c->bid, "ui.control.children_begin", 0xC0u);
        const size_t end_off   = off_or_p4(c->bid, "ui.control.children_end", 0xC8u);
        const size_t flags_off = off_or_p4(c->bid, "ui.control.flags", 0x1E8u);
        const size_t tag_off   = off_or_p4(c->bid, "ui.control.tag", 0x1D8u);

        size_t visible_child_count = 0;
        bool has_visible_non_sep = false;
        bool last_visible_is_sep = false;
        uint8_t* ch_begin = nullptr;
        uint8_t* ch_end = nullptr;
        if (read_mem_p4(body, begin_off, ch_begin) && read_mem_p4(body, end_off, ch_end) &&
            ch_begin && ch_end && ch_end >= ch_begin) {
            const size_t count = std::min<size_t>(static_cast<size_t>(ch_end - ch_begin) / sizeof(void*), 512u);
            for (size_t i = 0; i < count; ++i) {
                void* ch = nullptr;
                if (!read_mem_p4(ch_begin, i * sizeof(void*), ch) || !ch) continue;
                uint32_t flags = 0;
                if (!read_mem_p4(ch, flags_off, flags)) continue;
                if (((flags >> 11u) & 1u) == 0u) continue;
                ++visible_child_count;
                uint16_t tag = 0;
                (void)read_mem_p4(ch, tag_off, tag);
                const bool is_sep = (tag == kTagItemPopupSeparator);
                if (!is_sep) has_visible_non_sep = true;
                last_visible_is_sep = is_sep;
            }
        }

        if (c->add_sep != 0 && c->sep_fn != 0 && has_visible_non_sep && !last_visible_is_sep) {
            using CreateSepFn = void*(NM_CALL*)(uint32_t, uint8_t);
            void* sep = reinterpret_cast<CreateSepFn>(static_cast<uintptr_t>(c->sep_fn))(c->frame_style, c->is_compact);
            if (sep) attach_child_unguarded(c->bid, c->base, body, sep);
        }
        using Factory0Fn = void*(NM_CALL*)(void*);
        void* lbl = reinterpret_cast<Factory0Fn>(static_cast<uintptr_t>(c->lbl_fac))(nullptr);
        if (!lbl) return -2;

        // Label text interface at +0x298 (vtbl[2](sub, &ws), destroys ws internally).
        // Color is applied via PoE native rich-text <rgb(r,g,b)>{text} markup when rgba != 0.
        const size_t text_iface_off = off_or_p4(c->bid, "ui.label.text_interface", 0x298u);
        void* sub = static_cast<uint8_t*>(lbl) + text_iface_off;
        void** svt = nullptr;
        if (read_mem_p4(sub, 0, svt) && svt && ptr_readable_p4(svt, 3 * sizeof(void*)) && svt[2]) {
            alignas(16) MsvcWString ws{};
            init_msvc_ws_unguarded(c->bid, c->base, ws, c->text_w);
            using SetTextFn = void(NM_CALL*)(void*, const void*);
            reinterpret_cast<SetTextFn>(svt[2])(sub, &ws);
        }
        attach_child_unguarded(c->bid, c->base, body, lbl);

        const size_t layout_off = off_or_p4(c->bid, "ui.control.layout", 0x220u);
        if (visible_child_count == 0 && body != c->popup) {
            void* body_layout = static_cast<uint8_t*>(body) + layout_off;
            void** lvt = nullptr;
            if (read_mem_p4(body_layout, 0, lvt) && lvt && ptr_readable_p4(lvt, 12 * sizeof(void*)) && lvt[11]) {
                alignas(16) const float pad10[4] = {10.0f, 10.0f, 10.0f, 10.0f};
                using SetPaddingFn = void(NM_CALL*)(void*, const float*);
                reinterpret_cast<SetPaddingFn>(lvt[11])(body_layout, pad10);
            }
        }

        if (c->layout_fn != 0) {
            using LayoutUpdFn = void(NM_CALL*)(void*);
            auto layout_upd = reinterpret_cast<LayoutUpdFn>(static_cast<uintptr_t>(c->layout_fn));
            layout_upd(static_cast<uint8_t*>(body) + layout_off);
            if (body != c->popup) {
                layout_upd(static_cast<uint8_t*>(c->popup) + layout_off);
            }
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)rgba;
    (void)add_separator;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase4Services::tooltip_invalidate_hovered(uint32_t* out_invalidated_count) const {
    if (out_invalidated_count) *out_invalidated_count = 0u;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t vt_item_popup = sym_addr_p4(build_id_, image_base_, "ui.vtable_item_popup");
    if (vt_item_popup == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      vt_item_popup;
        uint32_t      invalidated;
    } ctx{build_id_, image_base_, vt_item_popup, 0u};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* ui_mgr = Phase1Services::get_active_ui_manager_unguarded(c->bid, c->base);
        if (!ui_mgr) return 0;

        const TooltipInvalidateLayout lay{
            off_or_p4(c->bid, "ui.manager.hovered",                     0x230u),
            off_or_p4(c->bid, "ui.manager.active_tooltip_owner",        0x270u),
            off_or_p4(c->bid, "ui.control.children_begin",              0xC0u),
            off_or_p4(c->bid, "ui.control.children_end",                0xC8u),
            off_or_p4(c->bid, "ui.control.tag",                         0x1D8u),
            off_or_p4(c->bid, "ui.control.parent",                      0x1E0u),
            off_or_p4(c->bid, "ui.control.tooltips_begin",              0x1F8u),
            off_or_p4(c->bid, "ui.control.tooltips_end",                0x200u),
            off_or_p4(c->bid, "items.item_view.hover_container",        0x4F8u),
            off_or_p4(c->bid, "ui.item_hover_container.primary_popup",  0x2B8u),
            off_or_p4(c->bid, "ui.item_hover.is_dirty",                 0x384u),
            off_or_p4(c->bid, "ui.item_hover.copy_text",                0x398u),
            off_or_p4(c->bid, "ui.item_hover.copy_text_valid",          0x3C0u),
            c->vt_item_popup,
            sym_addr_p4(c->bid, c->base, "items.vtable_inv_item_view"),
        };

        uint64_t ws_dtor = sym_addr_p4(c->bid, c->base, "runtime.wstring_destroy");
        WStringDestroyCallback destroy_cb = [](void* ws_ptr, void* ud) {
            const uint64_t dtor = *static_cast<const uint64_t*>(ud);
            if (dtor != 0 && ws_ptr != nullptr) {
                using DtorFn = void(NM_CALL*)(void*);
                reinterpret_cast<DtorFn>(static_cast<uintptr_t>(dtor))(ws_ptr);
            }
        };

        c->invalidated = Phase4Services::collect_and_invalidate_item_popups_raw(
            ui_mgr, lay, (ws_dtor != 0) ? +destroy_cb : nullptr, &ws_dtor);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (out_invalidated_count) *out_invalidated_count = ctx.invalidated;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Custom Stash Affinity Router (0.5.0)
// ============================================================================

nm_status_t Phase4Services::affinity_set_router_callback(nm_affinity_route_callback_t cb, void* user_data) {
    std::lock_guard<std::mutex> lock(g_p4_cb_mutex);
    g_affinity_cb = cb;
    g_affinity_ud = cb ? user_data : nullptr;
    g_has_affinity_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

// ============================================================================
// Native Extend Registries (0.5.0)
// ============================================================================

nm_status_t Phase4Services::geal_register_builtin(
    const char*                name_utf8,
    uint32_t                   min_args,
    uint32_t                   max_args,
    int32_t                    has_return,
    nm_geal_builtin_callback_t cb,
    void*                      user_data,
    uint64_t*                  out_handle) {
    if (!name_utf8 || name_utf8[0] == '\0' || !cb || !out_handle || min_args > max_args) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const std::string name_str(name_utf8);
    const std::wstring name_w = utf8_to_wide_p4(name_utf8);
    size_t chosen_idx = kMaxGealBuiltins;
    uint64_t handle = 0;

    bool queue_full = false;
    {
        std::lock_guard<std::mutex> lock(g_geal_mutex);
        for (size_t i = 0; i < kMaxGealBuiltins; ++i) {
            if (g_geal_slots[i].handle != 0 && ascii_iequals(g_geal_slots[i].name_utf8, name_str)) {
                return NM_ERR_ALREADY_EXISTS;
            }
            if (g_geal_slots[i].handle == 0 && chosen_idx == kMaxGealBuiltins) {
                chosen_idx = i;
            }
        }
        if (chosen_idx == kMaxGealBuiltins) {
            queue_full = true;
        } else {
            handle = g_next_geal_handle.fetch_add(1u, std::memory_order_relaxed);
            auto& slot = g_geal_slots[chosen_idx];
            slot.generation.fetch_add(1u, std::memory_order_acq_rel);
            slot.handle = handle;
            slot.installed_in_live_table = false;
            slot.name_utf8 = name_str;
            slot.name_w = name_w;
            slot.min_args = min_args;
            slot.max_args = max_args;
            slot.has_return = (has_return != 0);
            slot.cb = cb;
            slot.user_data = user_data;
        }
    }
    if (queue_full) {
        logger_logf("WARN", "[GEAL] Builtin registry full (%zu/%zu); cannot register '%s'.",
                    kMaxGealBuiltins, kMaxGealBuiltins, name_str.c_str());
        return NM_ERR_QUEUE_FULL;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_SYNTHETIC && build_id_ != NM_BUILD_UNKNOWN && image_base_ != 0) {
        const uint64_t reg_addr = sym_addr_p4(build_id_, image_base_, "geal.builtin_register_entry");
        if (reg_addr != 0) {
            GealRegisterCtx rctx{
                GealBuiltinEntry{
                    g_geal_slots[chosen_idx].name_w.c_str(),
                    reinterpret_cast<void*>(kGealFactoryThunks[chosen_idx]),
                },
                reg_addr,
            };
            auto fn = [](void* raw) -> int64_t {
                auto* c = static_cast<GealRegisterCtx*>(raw);
                using RegFn = void(NM_CALL*)(const GealBuiltinEntry*, const GealBuiltinEntry*);
                reinterpret_cast<RegFn>(static_cast<uintptr_t>(c->reg_addr))(&c->entry, &c->entry + 1);
                return 0;
            };
            nm_exception_info_t ex{};
            if (invoke_guarded(fn, &rctx, nullptr, &ex) != NM_OK) {
                std::lock_guard<std::mutex> lock(g_geal_mutex);
                auto& slot = g_geal_slots[chosen_idx];
                slot.generation.fetch_add(1u, std::memory_order_acq_rel);
                slot.handle = 0;
                slot.cb = nullptr;
                slot.user_data = nullptr;
                return NM_ERR_GAME_EXCEPTION;
            }
            std::lock_guard<std::mutex> lock(g_geal_mutex);
            g_geal_slots[chosen_idx].installed_in_live_table = true;
        }
    }
#endif

    *out_handle = handle;
    return NM_OK;
}

nm_status_t Phase4Services::geal_unregister_builtin(uint64_t handle) {
    if (handle == 0) return NM_ERR_INVALID_ARG;

    std::lock_guard<std::mutex> lock(g_geal_mutex);
    for (size_t i = 0; i < kMaxGealBuiltins; ++i) {
        auto& slot = g_geal_slots[i];
        if (slot.handle != handle) continue;

        // The caller can release user_data on return. Disable dispatch now, but
        // reserve this slot and its name until the native entry is gone.
        slot.generation.fetch_add(1u, std::memory_order_acq_rel);
        slot.cb = nullptr;
        slot.user_data = nullptr;
#if defined(_WIN32)
        if (slot.installed_in_live_table) {
            const uint64_t table_addr = sym_addr_p4(build_id_, image_base_, "geal.builtin_factory_table");
            if (!table_addr || slot.name_w.empty()) return NM_ERR_SYMBOL_NOT_FOUND;
            struct EraseCtx {
                uint64_t       table_addr;
                const wchar_t* name_w;
                void*          factory;
            } ectx{table_addr, slot.name_w.c_str(), reinterpret_cast<void*>(kGealFactoryThunks[i])};
            auto fn = [](void* raw) -> int64_t {
                auto* c = static_cast<EraseCtx*>(raw);
                auto* vec = reinterpret_cast<MsvcVectorRaw*>(static_cast<uintptr_t>(c->table_addr));
                if (!ptr_readable_p4(vec, sizeof(MsvcVectorRaw))) return -1;
                if (vec->begin == vec->end) return 0;
                if (!vec->begin || !vec->end || vec->end < vec->begin ||
                    (vec->end - vec->begin) % sizeof(GealBuiltinEntry) != 0) return -1;
                struct GealBuiltinEntryRaw {
                    const wchar_t* name;
                    void*          factory;
                };
                static_assert(sizeof(GealBuiltinEntryRaw) == sizeof(GealBuiltinEntry),
                              "GealBuiltinEntryRaw size mismatch");
                auto* entries = reinterpret_cast<GealBuiltinEntryRaw*>(vec->begin);
                const size_t n = static_cast<size_t>(vec->end - vec->begin) / sizeof(GealBuiltinEntryRaw);
                size_t lo = 0;
                size_t hi = n;
                while (lo < hi) {
                    const size_t mid = lo + (hi - lo) / 2u;
                    if (!entries[mid].name) return -1;
                    const int cmp = std::wcscmp(entries[mid].name, c->name_w);
                    if (cmp < 0) lo = mid + 1u;
                    else hi = mid;
                }
                if (lo < n && entries[lo].factory == c->factory && std::wcscmp(entries[lo].name, c->name_w) == 0) {
                    // Do not shift entries if the new end cannot be published.
                    if (!ptr_writable(&vec->end, sizeof(vec->end))) return -1;
                    const size_t tail = n - lo - 1u;
                    if (tail > 0) {
                        std::memmove(&entries[lo], &entries[lo + 1u], tail * sizeof(GealBuiltinEntryRaw));
                    }
                    vec->end -= sizeof(GealBuiltinEntryRaw);
                }
                return 0;
            };
            int64_t rc = 0;
            const auto st = invoke_guarded(fn, &ectx, &rc, nullptr);
            if (st != NM_OK || rc != 0) return NM_ERR_GAME_EXCEPTION;
        }
#endif
        slot.installed_in_live_table = false;
        slot.handle = 0;
        return NM_OK;
    }
    return NM_ERR_NOT_FOUND;
}

nm_status_t Phase4Services::geal_invoke_function(
    uint32_t    entity_id,
    const char* script_or_fn_utf8,
    const char* args_json_utf8,
    char*       out_result_utf8,
    size_t      capacity,
    size_t*     out_len) const {
    if (!script_or_fn_utf8 || script_or_fn_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
    if (out_len) *out_len = 0;

    // 1. Check registered custom GEAL builtins first (works identically on Linux/synthetic and Win64!).
    size_t matched_slot = kMaxGealBuiltins;
    uint64_t matched_gen = 0;
    {
        const std::string target(script_or_fn_utf8);
        std::lock_guard<std::mutex> lock(g_geal_mutex);
        for (size_t i = 0; i < kMaxGealBuiltins; ++i) {
            if (g_geal_slots[i].handle != 0 && ascii_iequals(g_geal_slots[i].name_utf8, target)) {
                matched_slot = i;
                matched_gen = g_geal_slots[i].generation.load(std::memory_order_acquire);
                break;
            }
        }
    }
    if (matched_slot < kMaxGealBuiltins) {
        std::string res;
        const nm_status_t st = invoke_geal_slot_guarded(matched_slot, matched_gen, entity_id, args_json_utf8, res);
        if (st != NM_OK) return st;
        if (out_len) *out_len = res.size();
        if (!out_result_utf8 && capacity == 0) return NM_OK;
        if (!out_result_utf8 || capacity < res.size() + 1u) return NM_ERR_BUFFER_TOO_SMALL;
        if (!res.empty()) std::memcpy(out_result_utf8, res.data(), res.size());
        out_result_utf8[res.size()] = '\0';
        return NM_OK;
    }

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || build_id_ == NM_BUILD_UNKNOWN || image_base_ == 0) {
        return NM_ERR_NOT_FOUND;
    }
    // 2. Live entity Functions { name = { ... } } lookup & invocation (#128).
    const uint64_t get_ic_addr   = sym_addr_p4(build_id_, image_base_, "world.get_instance_client");
    const uint64_t find_ent_addr = sym_addr_p4(build_id_, image_base_, "world.entity_mgr_find_by_id");
    const uint64_t get_ot_addr   = sym_addr_p4(build_id_, image_base_, "items.entity_get_object_type");
    const uint64_t fn_find_addr  = sym_addr_p4(build_id_, image_base_, "geal.functions_find_by_name");
    if (get_ic_addr == 0 || find_ent_addr == 0 || get_ot_addr == 0 || fn_find_addr == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    std::vector<std::string> parsed_args;
    split_json_array_elements(args_json_utf8, parsed_args);

    struct InvokeCtx {
        nm_build_id_t            bid;
        uint64_t                 base;
        uint32_t                 entity_id;
        std::string              fn_name;
        std::vector<std::string> args;
        uint64_t                 get_ic_addr;
        uint64_t                 find_ent_addr;
        uint64_t                 get_ot_addr;
        uint64_t                 fn_find_addr;
        uint64_t                 vt_call_frame;
        uint64_t                 vt_call_locals;
        uint64_t                 arg_hashes;
        uint64_t                 locals_set_var;
        uint64_t                 locals_clear;
        uint64_t                 locals_free;
        uint64_t                 vec_dtor;
        uint64_t                 val_dtor;
        std::string              result_json;
    } ictx{
        build_id_, image_base_, entity_id, std::string(script_or_fn_utf8), std::move(parsed_args),
        get_ic_addr, find_ent_addr, get_ot_addr, fn_find_addr,
        sym_addr_p4(build_id_, image_base_, "geal.vtable_call_frame"),
        sym_addr_p4(build_id_, image_base_, "geal.vtable_call_locals"),
        sym_addr_p4(build_id_, image_base_, "geal.arg_name_hash_table"),
        sym_addr_p4(build_id_, image_base_, "geal.locals_set_var"),
        sym_addr_p4(build_id_, image_base_, "geal.locals_clear"),
        sym_addr_p4(build_id_, image_base_, "geal.locals_free"),
        sym_addr_p4(build_id_, image_base_, "geal.value_vec_dtor"),
        sym_addr_p4(build_id_, image_base_, "geal.value_dtor"),
        "null",
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<InvokeCtx*>(raw);
        using GetIcFn = void*(NM_CALL*)();
        void* ic = reinterpret_cast<GetIcFn>(static_cast<uintptr_t>(c->get_ic_addr))();
        if (!ic) return -1;

        void* world = nullptr;
        if (!read_mem_p4(ic, off_or_p4(c->bid, "network.instance_client.world", 0xC278u), world) || !world) {
            return -1;
        }
        const size_t em_off = off_or_p4(c->bid, "world.client_world.entity_manager", 0xA18u);
        using FindEntFn = void*(NM_CALL*)(void*, uint32_t);
        void* ent = reinterpret_cast<FindEntFn>(static_cast<uintptr_t>(c->find_ent_addr))(
            static_cast<uint8_t*>(world) + em_off, c->entity_id);
        if (!ent) return -2;

        using GetOtFn = void*(NM_CALL*)(void*);
        void* obj_type = reinterpret_cast<GetOtFn>(static_cast<uintptr_t>(c->get_ot_addr))(
            static_cast<uint8_t*>(ent) + 0x08u);
        if (!obj_type) return -3;

        // Scan flat 16-byte ComponentMap array at [obj_type+0x28]..[obj_type+0x30] by strcmp
        // (components.map_lookup hashes const char* pointer identity against Game.exe .rdata!).
        const void* comp_tbl_begin = nullptr;
        const void* comp_tbl_end = nullptr;
        if (!read_mem_p4(obj_type, 0x28u, comp_tbl_begin) || !read_mem_p4(obj_type, 0x30u, comp_tbl_end)) {
            return -4;
        }
        const int32_t comp_idx =
            Phase6Services::find_component_index_in_flat_table(comp_tbl_begin, comp_tbl_end, "Functions");
        if (comp_idx < 0) return -4;

        void** comp_arr = nullptr;
        if (!read_mem_p4(ent, 0x10u, comp_arr) || !comp_arr ||
            !ptr_readable_p4(comp_arr + comp_idx, sizeof(void*))) {
            return -4;
        }
        void* fn_comp_base = comp_arr[comp_idx];
        if (!fn_comp_base) return -4;
        void* fn_comp = static_cast<uint8_t*>(fn_comp_base) + 0x18u;

        void* fn_table_obj = nullptr;
        if (!read_mem_p4(fn_comp, 0x08u, fn_table_obj) || !fn_table_obj) return -5;

        // Lookup named function entry
        alignas(16) MsvcStdString fn_key{};
        std::memset(&fn_key, 0, sizeof(fn_key));
        if (c->fn_name.size() < 16u) {
            std::memcpy(fn_key.buf, c->fn_name.data(), c->fn_name.size());
            fn_key.size = c->fn_name.size();
            fn_key.cap = 15u;
        } else {
            fn_key.ptr = const_cast<char*>(c->fn_name.c_str());
            fn_key.size = c->fn_name.size();
            fn_key.cap = c->fn_name.size();
        }
        void* fn_it = nullptr;
        void* fn_head = nullptr;
        using FnFindFn = void**(NM_CALL*)(void*, void**, const void*);
        reinterpret_cast<FnFindFn>(static_cast<uintptr_t>(c->fn_find_addr))(
            static_cast<uint8_t*>(fn_table_obj) + 0x10u, &fn_it, &fn_key);
        if (!fn_it || !read_mem_p4(static_cast<uint8_t*>(fn_table_obj) + 0x10u, 0, fn_head) || fn_it == fn_head) {
            return -6;
        }

        void** vtbl = nullptr;
        if (!read_mem_p4(fn_comp, 0, vtbl) || !vtbl || !ptr_readable_p4(vtbl, sizeof(void*)) || !vtbl[0]) {
            return -7;
        }
        using FnInvokeFn = void(NM_CALL*)(void*, void*, void*);

        // Build full GEAL call frame matching geal.functions_call_invoke (0x2086c90) when all
        // call-frame symbols are present so arg1..arg8 bindings & return values work cleanly.
        const bool can_bind_frame =
            c->vt_call_frame != 0 && c->vt_call_locals != 0 && c->arg_hashes != 0 &&
            c->locals_set_var != 0 && c->locals_clear != 0 && c->locals_free != 0 &&
            c->vec_dtor != 0 && c->val_dtor != 0;

        if (can_bind_frame) {
            struct alignas(16) GealCallFrameRaw {
                uint64_t           frame_vtable;        // +0x00 (geal.vtable_call_frame)
                uint8_t            outer_locals[0x28];  // +0x08..+0x2f
                GealValueRaw       scratch_val;         // +0x30..+0x57
                uint8_t            tls_state[0x18];     // +0x58..+0x6f
                GealValueVectorRaw return_vec;          // +0x70..+0xaf
                uint64_t           pad_b0;              // +0xb0
                uint64_t           locals_vtable;       // +0xb8 (geal.vtable_call_locals)
                uint8_t            inner_locals[0x28];  // +0xc0..+0xe7
            };
            static_assert(offsetof(GealCallFrameRaw, scratch_val) == 0x30u, "scratch_val at +0x30");
            static_assert(offsetof(GealCallFrameRaw, return_vec) == 0x70u, "return_vec at +0x70");
            static_assert(offsetof(GealCallFrameRaw, locals_vtable) == 0xB8u, "locals_vtable at +0xb8");
            static_assert(offsetof(GealCallFrameRaw, inner_locals) == 0xC0u, "inner_locals at +0xc0");

            GealCallFrameRaw frame{};
            std::memset(&frame, 0, sizeof(frame));
            frame.frame_vtable = c->vt_call_frame;
            frame.locals_vtable = c->vt_call_locals;
            frame.return_vec.begin = &frame.return_vec.inline0;
            frame.return_vec.end   = &frame.return_vec.inline0;
            frame.return_vec.cap   = &frame.return_vec.inline0 + 1;
            frame.return_vec.inline0.tag = -1;

            using SetVarFn = void(NM_CALL*)(void*, uint32_t, const GealValueVectorRaw*, uint32_t);
            using ClearLocFn = void(NM_CALL*)(void*);
            using FreeLocFn  = void(NM_CALL*)(void*);
            using VecDtorFn  = void(NM_CALL*)(void*);
            using ValDtorFn  = void(NM_CALL*)(void*);

            const size_t arg_count = std::min<size_t>(c->args.size(), 8u);
            const auto* hash_tbl = reinterpret_cast<const uint32_t*>(static_cast<uintptr_t>(c->arg_hashes));
            if (arg_count > 0 && ptr_readable_p4(hash_tbl, arg_count * sizeof(uint32_t))) {
                auto set_var = reinterpret_cast<SetVarFn>(static_cast<uintptr_t>(c->locals_set_var));
                auto vec_dtor = reinterpret_cast<VecDtorFn>(static_cast<uintptr_t>(c->vec_dtor));
                for (size_t i = 0; i < arg_count; ++i) {
                    alignas(16) GealValueVectorRaw arg_vec{};
                    write_json_to_geal_vec_unguarded(c->bid, c->base, c->args[i], &arg_vec);
                    set_var(&frame.locals_vtable, hash_tbl[i], &arg_vec, 0u);
                    vec_dtor(&arg_vec);
                }
            }

            reinterpret_cast<FnInvokeFn>(vtbl[0])(fn_comp, static_cast<uint8_t*>(fn_it) + 0x20u, &frame);

            if (frame.return_vec.begin && frame.return_vec.end && frame.return_vec.end > frame.return_vec.begin &&
                ptr_readable_p4(frame.return_vec.begin, sizeof(GealValueRaw))) {
                c->result_json = encode_geal_value_json(*frame.return_vec.begin);
            } else {
                c->result_json = "true";
            }

            auto clear_loc = reinterpret_cast<ClearLocFn>(static_cast<uintptr_t>(c->locals_clear));
            auto free_loc  = reinterpret_cast<FreeLocFn>(static_cast<uintptr_t>(c->locals_free));
            auto vec_dtor  = reinterpret_cast<VecDtorFn>(static_cast<uintptr_t>(c->vec_dtor));
            auto val_dtor  = reinterpret_cast<ValDtorFn>(static_cast<uintptr_t>(c->val_dtor));
            clear_loc(&frame.inner_locals);
            free_loc(&frame.inner_locals);
            vec_dtor(&frame.return_vec);
            val_dtor(&frame.scratch_val);
            clear_loc(&frame.outer_locals);
            free_loc(&frame.outer_locals);
        } else {
            reinterpret_cast<FnInvokeFn>(vtbl[0])(fn_comp, static_cast<uint8_t*>(fn_it) + 0x20u, nullptr);
            c->result_json = "true";
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ictx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return NM_ERR_NOT_FOUND;

    if (out_len) *out_len = ictx.result_json.size();
    if (!out_result_utf8 && capacity == 0) return NM_OK;
    if (!out_result_utf8 || capacity < ictx.result_json.size() + 1u) return NM_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out_result_utf8, ictx.result_json.data(), ictx.result_json.size());
    out_result_utf8[ictx.result_json.size()] = '\0';
    return NM_OK;
#else
    return NM_ERR_NOT_FOUND;
#endif
}

nm_status_t Phase4Services::ruleset_register_native(
    uint32_t                             ruleset_id,
    const nm_native_ruleset_callbacks_t* callbacks,
    void*                                user_data,
    uint64_t*                            out_handle) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT || !callbacks || !out_handle) return NM_ERR_INVALID_ARG;
    if (callbacks->struct_size != 0 && callbacks->struct_size != sizeof(nm_native_ruleset_callbacks_t)) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    // CRITICAL #128/#132: Reject occupied stock slots (including 0xA0!) with NM_ERR_ALREADY_EXISTS!
    if (is_stock_ruleset_slot_occupied(ruleset_id)) {
        return NM_ERR_ALREADY_EXISTS;
    }

    uint64_t handle = 0;
    {
        std::lock_guard<std::mutex> lock(g_ruleset_mutex);
        auto& slot = g_ruleset_slots[ruleset_id];
        if (slot.handle != 0) {
            return NM_ERR_ALREADY_EXISTS;
        }

#if defined(_WIN32)
        // On live Win64 builds, ALSO verify live rulesets.creator_table[ruleset_id] == nullptr!
        if (build_id_ != NM_BUILD_SYNTHETIC && build_id_ != NM_BUILD_UNKNOWN && image_base_ != 0) {
            const uint64_t tbl_addr = sym_addr_p4(build_id_, image_base_, "rulesets.creator_table");
            if (tbl_addr != 0) {
                auto* entry_ptr = reinterpret_cast<void**>(
                    static_cast<uintptr_t>(tbl_addr + static_cast<uint64_t>(ruleset_id) * sizeof(void*)));
                void* existing = nullptr;
                if (!guarded_access([&] { existing = *entry_ptr; })) return NM_ERR_GAME_EXCEPTION;
                if (existing != nullptr) {
                    return NM_ERR_ALREADY_EXISTS;
                }
                slot.generation.fetch_add(1u, std::memory_order_acq_rel);
                slot.callbacks = *callbacks;
                slot.user_data = user_data;
                handle = g_next_ruleset_handle.fetch_add(1u, std::memory_order_relaxed);
                slot.handle = handle;
                if (!guarded_access([&] { *entry_ptr = reinterpret_cast<void*>(kRulesetCreatorThunks[ruleset_id]); })) {
                    slot.handle = 0;
                    slot.callbacks = {};
                    slot.user_data = nullptr;
                    return NM_ERR_GAME_EXCEPTION;
                }
                slot.installed_in_live_table = true;
                *out_handle = handle;
                return NM_OK;
            }
        }
#endif
        slot.generation.fetch_add(1u, std::memory_order_acq_rel);
        slot.callbacks = *callbacks;
        slot.user_data = user_data;
        handle = g_next_ruleset_handle.fetch_add(1u, std::memory_order_relaxed);
        slot.handle = handle;
        slot.installed_in_live_table = false;
    }

    *out_handle = handle;
    return NM_OK;
}

nm_status_t Phase4Services::ruleset_unregister_native(uint64_t handle) {
    if (handle == 0) return NM_ERR_INVALID_ARG;

    std::lock_guard<std::mutex> lock(g_ruleset_mutex);
    for (uint32_t id = 0; id < NM_RULESET_SLOT_COUNT; ++id) {
        auto& slot = g_ruleset_slots[id];
        if (slot.handle == handle) {
            slot.generation.fetch_add(1u, std::memory_order_acq_rel);
            slot.callbacks = {};
            slot.user_data = nullptr;
#if defined(_WIN32)
            if (slot.installed_in_live_table) {
                const uint64_t table = sym_addr_p4(build_id_, image_base_, "rulesets.creator_table");
                if (!table) return NM_ERR_SYMBOL_NOT_FOUND;
                auto* entry = reinterpret_cast<void**>(static_cast<uintptr_t>(table)) + id;
                void* creator = reinterpret_cast<void*>(kRulesetCreatorThunks[id]);
                if (!guarded_access([&] { if (*entry == creator) *entry = nullptr; })) {
                    return NM_ERR_GAME_EXCEPTION;
                }
            }
#endif
            slot.handle = 0;
            slot.installed_in_live_table = false;
            return NM_OK;
        }
    }
    return NM_ERR_NOT_FOUND;
}

nm_status_t Phase4Services::ui_register_custom_control_kind(
    const char*                             kind_name_utf8,
    const nm_custom_ui_control_callbacks_t* callbacks,
    void*                                   user_data,
    uint64_t*                               out_handle) {
    if (!kind_name_utf8 || kind_name_utf8[0] == '\0' || !callbacks || !out_handle) return NM_ERR_INVALID_ARG;
    if (callbacks->struct_size != 0 && callbacks->struct_size != sizeof(nm_custom_ui_control_callbacks_t)) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const std::string kind_str(kind_name_utf8);
    const std::wstring kind_w = utf8_to_wide_p4(kind_name_utf8);
    size_t chosen_idx = kMaxCustomUiKinds;
    uint64_t handle = 0;
    uint64_t gen = 0;

    bool queue_full = false;
    size_t full_size = 0;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        for (size_t i = 0; i < g_custom_ui_slots.size(); ++i) {
            if (g_custom_ui_slots[i].handle != 0 && ascii_iequals(g_custom_ui_slots[i].kind_utf8, kind_str)) {
                return NM_ERR_ALREADY_EXISTS;
            }
            if (g_custom_ui_slots[i].handle == 0 && chosen_idx == kMaxCustomUiKinds) {
                chosen_idx = i;
            }
        }
        if (chosen_idx == kMaxCustomUiKinds) {
            if (g_custom_ui_slots.size() >= kMaxCustomUiKinds) {
                queue_full = true;
                full_size = g_custom_ui_slots.size();
            } else {
                chosen_idx = g_custom_ui_slots.size();
                g_custom_ui_slots.emplace_back();
            }
        }
        if (!queue_full) {
            auto& slot = g_custom_ui_slots[chosen_idx];
            gen = slot.generation.fetch_add(1u, std::memory_order_acq_rel) + 1u;
            handle = g_next_custom_ui_handle.fetch_add(1u, std::memory_order_relaxed);
            slot.handle = handle;
            slot.kind_utf8 = kind_str;
            slot.kind_w = kind_w;
            slot.callbacks = *callbacks;
            slot.user_data = user_data;
            slot.installed_in_live_map = false;
        }
    }
    if (queue_full) {
        logger_logf("WARN", "[UI] Custom UI kind registry full (%zu/%zu); cannot register '%s'.",
                    full_size, kMaxCustomUiKinds, kind_str.c_str());
        return NM_ERR_QUEUE_FULL;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_SYNTHETIC && build_id_ != NM_BUILD_UNKNOWN && image_base_ != 0) {
        const uint64_t get_map = sym_addr_p4(build_id_, image_base_, "ui.control_factory_map_get");
        const uint64_t idx_fn  = sym_addr_p4(build_id_, image_base_, "ui.control_factory_map_index");
        if (get_map != 0 && idx_fn != 0) {
            struct RegUiCtx {
                nm_build_id_t bid;
                uint64_t      base;
                uint64_t      get_map;
                uint64_t      idx_fn;
                std::wstring  kind_w;
                size_t        slot_idx;
                uint64_t      gen;
                int32_t       conflict = 0;
                size_t        node_alignment = 0;
            } rctx{build_id_, image_base_, get_map, idx_fn, kind_w, chosen_idx, gen, 0};

            auto fn = [](void* raw) -> int64_t {
                auto* c = static_cast<RegUiCtx*>(raw);
                using GetMapFn = void*(NM_CALL*)();
                using MapIdxFn = MsvcStdFunc64*(NM_CALL*)(void*, const void*);
                void* map = reinterpret_cast<GetMapFn>(static_cast<uintptr_t>(c->get_map))();
                if (!map) return -1;

                alignas(16) MsvcWString key{};
                init_msvc_ws_unguarded(c->bid, c->base, key, c->kind_w);
                MsvcStdFunc64* fn_slot = reinterpret_cast<MapIdxFn>(static_cast<uintptr_t>(c->idx_fn))(map, &key);
                destroy_msvc_ws_unguarded(c->bid, c->base, key);
                if (!fn_slot || !ptr_readable_p4(fn_slot, sizeof(MsvcStdFunc64))) return -2;

                // Refuse to clobber a stock control factory (47 built-ins)!
                if (fn_slot->impl != nullptr) {
                    void** existing_vt = nullptr;
                    if (!read_mem_p4(fn_slot->impl, 0, existing_vt) || existing_vt != g_custom_ui_impl_vtable) {
                        c->conflict = 1;
                        return -3;
                    }
                }
                // Save the allocation's alignment while publishing the factory. The
                // allocator rechecks it at release, even if the header later changes.
                const auto* node = reinterpret_cast<const uint8_t*>(fn_slot) - 0x40u;
                const auto* hdr = reinterpret_cast<const nm_game_alloc_header_t*>(node) - 1;
                const uint8_t shift = hdr->log2_align;
                if (shift < 4 || shift > 12) return -2;
                c->node_alignment = size_t{1} << shift;
                if (reinterpret_cast<uintptr_t>(node) % c->node_alignment != 0) return -2;
                auto* impl = reinterpret_cast<CustomUiFuncImpl*>(fn_slot->storage);
                impl->vtable = g_custom_ui_impl_vtable;
                impl->slot_index = static_cast<uint64_t>(c->slot_idx);
                impl->expected_gen = c->gen;
                fn_slot->impl = impl;
                return 0;
            };

            int64_t rc = 0;
            nm_exception_info_t ex{};
            const nm_status_t st = invoke_guarded(fn, &rctx, &rc, &ex);
            if (st != NM_OK || rc != 0) {
                std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
                auto& slot = g_custom_ui_slots[chosen_idx];
                slot.generation.fetch_add(1u, std::memory_order_acq_rel);
                slot.handle = 0;
                std::memset(&slot.callbacks, 0, sizeof(slot.callbacks));
                slot.user_data = nullptr;
                return rctx.conflict ? NM_ERR_ALREADY_EXISTS : NM_ERR_GAME_EXCEPTION;
            }
            std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
            g_custom_ui_slots[chosen_idx].node_alignment = rctx.node_alignment;
            g_custom_ui_slots[chosen_idx].installed_in_live_map = true;
        }
    }
#else
    (void)gen;
#endif

    *out_handle = handle;
    return NM_OK;
}

nm_status_t Phase4Services::ui_unregister_custom_control_kind(uint64_t handle) {
    if (handle == 0) return NM_ERR_INVALID_ARG;

    std::unique_lock lock(g_custom_ui_mutex);
    for (size_t i = 0; i < g_custom_ui_slots.size(); ++i) {
        auto& slot = g_custom_ui_slots[i];
        if (slot.handle != handle) continue;
        if (slot.unlinking) return NM_ERR_ALLOC_FAILED;
        slot.generation.fetch_add(1u, std::memory_order_acq_rel);
        slot.callbacks = {};
        slot.user_data = nullptr;
        std::erase_if(g_live_custom_controls, [i](const auto& entry) { return entry.second.slot_idx == i; });
        g_live_custom_control_count.store(g_live_custom_controls.size(), std::memory_order_release);

#if defined(_WIN32)
        if (slot.installed_in_live_map) {
            const uint64_t get_map = sym_addr_p4(build_id_, image_base_, "ui.control_factory_map_get");
            if (!slot.detached_node && (!get_map || slot.kind_w.empty())) return NM_ERR_SYMBOL_NOT_FOUND;
            struct UnlinkCtx {
                nm_build_id_t  bid;
                uint64_t       base;
                uint64_t       get_map;
                const wchar_t* kind_w;
                GameAllocator* alloc;
                size_t         slot_idx;
                size_t         alignment;
                void*          detached;
                bool           key_pending;
            } uctx{build_id_, image_base_, get_map, slot.kind_w.c_str(), allocator_, i,
                   slot.node_alignment, slot.detached_node, slot.key_pending};

            auto fn = [](void* raw) -> int64_t {
                auto* c = static_cast<UnlinkCtx*>(raw);
                // The detached node owns its key until destruction returns. A later
                // allocation failure must retry only the free, never a replacement key.
                auto release = [c]() -> int64_t {
                    if (c->key_pending) {
                        auto* key = reinterpret_cast<MsvcWString*>(static_cast<uint8_t*>(c->detached) + 0x20u);
                        if (!destroy_msvc_ws_unguarded(c->bid, c->base, *key)) return -1;
                        c->key_pending = false;
                    }
                    if (!c->alloc || c->alloc->free(c->detached, c->alignment) != NM_OK) return -1;
                    c->detached = nullptr;
                    return 0;
                };
                if (c->detached) return release();
                using GetMapFn = MsvcRbTreeHeader*(NM_CALL*)();
                MsvcRbTreeHeader* tree = reinterpret_cast<GetMapFn>(static_cast<uintptr_t>(c->get_map))();
                if (!tree || !ptr_readable_p4(tree, sizeof(MsvcRbTreeHeader)) || !tree->head) return -1;

                // BST find node matching kind_w (key MsvcWString sits at node + 0x20)
                MsvcRbNodeHeader* cur = tree->head->parent;
                MsvcRbNodeHeader* found = nullptr;
                int guard = 0;
                while (cur && cur->isnil == 0 && guard++ < 256) {
                    const auto* key = reinterpret_cast<const MsvcWString*>(reinterpret_cast<const uint8_t*>(cur) + 0x20u);
                    const wchar_t* chars = (key->cap >= 8u) ? key->ptr : key->buf;
                    if (!chars) return -1;
                    const int cmp = std::wcscmp(c->kind_w, chars);
                    if (cmp == 0) {
                        found = cur;
                        break;
                    }
                    cur = (cmp < 0) ? cur->left : cur->right;
                }
                if (!found) return cur == tree->head ? 0 : -1;

                // A replacement factory with the same name belongs to its new owner.
                auto* factory = reinterpret_cast<MsvcStdFunc64*>(reinterpret_cast<uint8_t*>(found) + 0x40u);
                auto* impl = static_cast<CustomUiFuncImpl*>(factory->impl);
                if (!impl || impl->vtable != g_custom_ui_impl_vtable || impl->slot_index != c->slot_idx) return 0;
                if (!Phase4Services::rb_tree_unlink_node(tree, found)) return -1;
                c->detached = found;
                c->key_pending = true;
                return release();
            };
            // The map getter and allocator may reenter. The handle keeps kind_w
            // stable and prevents slot reuse until the unlink has completed.
            slot.unlinking = true;
            lock.unlock();
            int64_t rc = 0;
            const auto st = invoke_guarded(fn, &uctx, &rc, nullptr);
            lock.lock();
            slot.unlinking = false;
            slot.detached_node = uctx.detached;
            slot.key_pending = uctx.key_pending;
            if (st != NM_OK || rc != 0) return NM_ERR_GAME_EXCEPTION;
        }
#endif
        slot.installed_in_live_map = false;
        slot.handle = 0;
        return NM_OK;
    }
    return NM_ERR_NOT_FOUND;
}

// ============================================================================
// Deterministic Dispatch & White-Box Unit-Test Helpers
// ============================================================================

void Phase4Services::dispatch_tooltip_augment(void* popup_control, const nm_item_snapshot_t* item, int32_t alt_held) {
    fire_tooltip_augment_guarded(popup_control, item, alt_held);
}

int32_t Phase4Services::dispatch_affinity_route(
    const nm_item_snapshot_t*   item,
    int32_t                     stash_kind,
    nm_affinity_route_result_t* out_result) {
    return fire_affinity_route_guarded(item, stash_kind, out_result);
}

void Phase4Services::dispatch_ui_int_event(int32_t ctrl_kind, void* control, int32_t value) {
    fire_ui_int_event_guarded(ctrl_kind, control, value);
}

bool Phase4Services::get_geal_builtin_slot_for_handle(uint64_t handle, size_t& out_slot, uint64_t& out_gen) noexcept {
    if (handle == 0) return false;
    std::lock_guard<std::mutex> lock(g_geal_mutex);
    for (size_t i = 0; i < kMaxGealBuiltins; ++i) {
        if (g_geal_slots[i].handle == handle) {
            out_slot = i;
            out_gen = g_geal_slots[i].generation.load(std::memory_order_acquire);
            return true;
        }
    }
    return false;
}

nm_status_t Phase4Services::invoke_geal_indirection_slot(
    size_t       slot_idx,
    uint64_t     expected_gen,
    uint32_t     entity_id,
    const char*  args_json_utf8,
    std::string& out_result) {
    return invoke_geal_slot_guarded(slot_idx, expected_gen, entity_id, args_json_utf8, out_result);
}

void* Phase4Services::create_ruleset_proxy_for_slot(uint32_t ruleset_id, void* instance_client) {
    return allocate_ruleset_proxy(ruleset_id, instance_client);
}

void Phase4Services::simulate_custom_ui_created(const char* kind_name_utf8, void* control) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!kind_name_utf8 || !control) return;
    const std::string target(kind_name_utf8);
    nm_custom_ui_created_cb_t on_created = nullptr;
    void* ud = nullptr;
    std::string canonical;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        for (size_t i = 0; i < g_custom_ui_slots.size(); ++i) {
            if (g_custom_ui_slots[i].handle != 0 && ascii_iequals(g_custom_ui_slots[i].kind_utf8, target)) {
                const uint64_t gen = g_custom_ui_slots[i].generation.load(std::memory_order_acquire);
                g_live_custom_controls[control] = LiveCustomControlRecord{i, gen};
                g_live_custom_control_count.store(g_live_custom_controls.size(), std::memory_order_release);
                canonical = g_custom_ui_slots[i].kind_utf8;
                on_created = g_custom_ui_slots[i].callbacks.on_created;
                ud = g_custom_ui_slots[i].user_data;
                break;
            }
        }
    }
    if (on_created) {
        on_created(canonical.c_str(), control, ud);
    }
}

bool Phase4Services::simulate_custom_ui_property(void* control, const char* key_utf8, const char* value_utf8) {
    ActiveWork work;
    if (!work.admitted()) return false;
    if (!control || !key_utf8 || !value_utf8) return false;
    nm_custom_ui_property_cb_t on_prop = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        auto it = g_live_custom_controls.find(control);
        if (it == g_live_custom_controls.end() || it->second.slot_idx >= g_custom_ui_slots.size()) return false;
        auto& slot = g_custom_ui_slots[it->second.slot_idx];
        if (slot.handle == 0 || slot.generation.load(std::memory_order_acquire) != it->second.generation) return false;
        on_prop = slot.callbacks.on_property;
        ud = slot.user_data;
    }
    if (on_prop) {
        on_prop(control, key_utf8, value_utf8, ud);
    }
    return true;
}

bool Phase4Services::simulate_custom_ui_destroyed(void* control) {
    ActiveWork work;
    if (!work.admitted()) return false;
    if (!control) return false;
    nm_custom_ui_destroyed_cb_t on_destroyed = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_custom_ui_mutex);
        auto it = g_live_custom_controls.find(control);
        if (it == g_live_custom_controls.end() || it->second.slot_idx >= g_custom_ui_slots.size()) return false;
        auto& slot = g_custom_ui_slots[it->second.slot_idx];
        if (slot.handle != 0 && slot.generation.load(std::memory_order_acquire) == it->second.generation) {
            on_destroyed = slot.callbacks.on_destroyed;
            ud = slot.user_data;
        }
        g_live_custom_controls.erase(it);
        g_live_custom_control_count.store(g_live_custom_controls.size(), std::memory_order_release);
    }
    if (on_destroyed) {
        struct Ctx {
            nm_custom_ui_destroyed_cb_t cb;
            void*                       ctrl;
            void*                       ud;
        } ctx{on_destroyed, control, ud};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->ctrl, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
    return true;
}

std::string Phase4Services::format_label_rich_text_color(const char* text_utf8, uint32_t rgba) {
    if (!text_utf8 || text_utf8[0] == '\0') return {};
    if (rgba == 0u || text_utf8[0] == '<') {
        return std::string(text_utf8);
    }
    const uint32_t r = (rgba >> 24) & 0xFFu;
    const uint32_t g = (rgba >> 16) & 0xFFu;
    const uint32_t b = (rgba >> 8)  & 0xFFu;
    std::string body(text_utf8);
    for (char& ch : body) {
        if (ch == '{') ch = '(';
        else if (ch == '}') ch = ')';
    }
    char prefix[32];
    std::snprintf(prefix, sizeof(prefix), "<rgb(%u, %u, %u)>{", r, g, b);
    std::string out(prefix);
    out += body;
    out.push_back('}');
    return out;
}

void Phase4Services::split_json_array_elements(const char* args_json_utf8, std::vector<std::string>& out_elements) {
    out_elements.clear();
    if (!args_json_utf8) return;
    std::string s(args_json_utf8);
    size_t a = 0;
    size_t b = s.size();
    while (a < b && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    while (b > a && std::isspace(static_cast<unsigned char>(s[b - 1]))) --b;
    if (a >= b) return;
    if (s[a] == '[' && s[b - 1] == ']') {
        ++a;
        --b;
    } else {
        out_elements.push_back(s.substr(a, b - a));
        return;
    }
    while (a < b && std::isspace(static_cast<unsigned char>(s[a]))) ++a;
    if (a >= b) return;

    bool in_str = false;
    bool esc = false;
    int depth = 0;
    size_t elem_start = a;
    for (size_t i = a; i < b; ++i) {
        const char ch = s[i];
        if (in_str) {
            if (esc) {
                esc = false;
            } else if (ch == '\\') {
                esc = true;
            } else if (ch == '"') {
                in_str = false;
            }
            continue;
        }
        if (ch == '"') {
            in_str = true;
        } else if (ch == '[' || ch == '{') {
            ++depth;
        } else if (ch == ']' || ch == '}') {
            if (depth > 0) --depth;
        } else if (ch == ',' && depth == 0) {
            size_t ea = elem_start;
            size_t eb = i;
            while (ea < eb && std::isspace(static_cast<unsigned char>(s[ea]))) ++ea;
            while (eb > ea && std::isspace(static_cast<unsigned char>(s[eb - 1]))) --eb;
            if (ea < eb) out_elements.push_back(s.substr(ea, eb - ea));
            elem_start = i + 1;
        }
    }
    size_t ea = elem_start;
    size_t eb = b;
    while (ea < eb && std::isspace(static_cast<unsigned char>(s[ea]))) ++ea;
    while (eb > ea && std::isspace(static_cast<unsigned char>(s[eb - 1]))) --eb;
    if (ea < eb) out_elements.push_back(s.substr(ea, eb - ea));
}

void Phase4Services::resolve_item_inventory_identity_raw(
    void*                         item_entity,
    void*                         hint_inventory,
    void*                         instance_client,
    void*                         ui_manager,
    const TooltipInventoryLayout& layout,
    nm_item_snapshot_t&           out) noexcept {
    out.grid_x = -1;
    out.grid_y = -1;
    if (!item_entity) return;

    constexpr size_t kInvMgrEntryStride = 24u; // { uint32_t inv_id (+0x00), uint32_t pad (+0x04), Inventory* (+0x08), void* ctrl (+0x10) }
    constexpr size_t kMaxInvMgrEntries  = 4096u;
    constexpr size_t kMaxSlotMapNodes   = 32768u;

    auto find_entity_in_inventory = [&](const void* inv, uint32_t& out_item_id, int32_t& out_gx, int32_t& out_gy) -> bool {
        if (!inv) return false;
        void* head = nullptr;
        uint64_t map_size = 0;
        if (!read_mem_p4(inv, layout.inv_slot_map_off, head) ||
            !read_mem_p4(inv, layout.inv_slot_map_off + 0x08u, map_size) ||
            !head || map_size == 0 || map_size > kMaxSlotMapNodes) {
            return false;
        }
        void* root = nullptr;
        if (!read_mem_p4(head, 0x08u, root) || !root || root == head) return false;

        void* stack[64];
        size_t top = 0;
        void* cur = root;
        size_t visited = 0;
        while ((cur != nullptr && cur != head) || top > 0) {
            while (cur != nullptr && cur != head && top < 64u) {
                uint8_t is_nil = 1;
                if (!read_mem_p4(cur, 0x19u, is_nil) || is_nil != 0) break;
                stack[top++] = cur;
                void* left = nullptr;
                if (!read_mem_p4(cur, 0x00u, left)) break;
                cur = left;
            }
            if (top == 0 || ++visited > kMaxSlotMapNodes) break;
            void* node = stack[--top];
            uint32_t key_item_id = 0;
            void* slot = nullptr;
            if (read_mem_p4(node, 0x20u, key_item_id) && read_mem_p4(node, 0x28u, slot) && slot) {
                void* slot_ent = nullptr;
                if (read_mem_p4(slot, 0x00u, slot_ent) && slot_ent == item_entity) {
                    int32_t gx = -1;
                    int32_t gy = -1;
                    (void)read_mem_p4(slot, 0x08u, gx);
                    (void)read_mem_p4(slot, 0x0Cu, gy);
                    out_item_id = key_item_id;
                    out_gx = gx;
                    out_gy = gy;
                    return true;
                }
            }
            void* right = nullptr;
            cur = read_mem_p4(node, 0x10u, right) ? right : nullptr;
        }
        return false;
    };

    const size_t mgr_offsets[3] = {
        layout.inv_mgr_personal_off,
        layout.inv_mgr_guild_off,
        layout.inv_mgr_trade_off,
    };

    auto find_inv_id_for_ptr = [&](const void* target_inv, uint32_t& out_inv_id) -> bool {
        if (!instance_client || !target_inv) return false;
        for (size_t m = 0; m < 3u; ++m) {
            const auto* mgr = static_cast<const uint8_t*>(instance_client) + mgr_offsets[m];
            uint8_t* begin = nullptr;
            uint8_t* end = nullptr;
            if (!read_mem_p4(mgr, layout.inv_mgr_entries_begin, begin) ||
                !read_mem_p4(mgr, layout.inv_mgr_entries_end, end) ||
                !begin || !end || end < begin) {
                continue;
            }
            const size_t count = std::min<size_t>(
                static_cast<size_t>(end - begin) / kInvMgrEntryStride, kMaxInvMgrEntries);
            for (size_t i = 0; i < count; ++i) {
                const uint8_t* entry = begin + i * kInvMgrEntryStride;
                void* inv_ptr = nullptr;
                if (read_mem_p4(entry, 0x08u, inv_ptr) && inv_ptr == target_inv) {
                    uint32_t inv_id = 0;
                    if (read_mem_p4(entry, 0x00u, inv_id) && inv_id != 0) {
                        out_inv_id = inv_id;
                        return true;
                    }
                }
            }
        }
        return false;
    };

    // Pass 1 (Fast path): ItemPopup's HoverOptions+0x18 Inventory* directly + InventoryManager reverse lookup.
    if (hint_inventory) {
        uint32_t item_id = 0;
        int32_t gx = -1;
        int32_t gy = -1;
        if (find_entity_in_inventory(hint_inventory, item_id, gx, gy)) {
            out.item_id = item_id;
            out.grid_x = gx;
            out.grid_y = gy;
        }
        uint32_t inv_id = 0;
        if (find_inv_id_for_ptr(hint_inventory, inv_id)) {
            out.inventory_id = inv_id;
        }
    }

    // Pass 2 (Full InventoryManager scan fallback across personal, guild, and trade inventories).
    if ((out.item_id == 0 || out.inventory_id == 0) && instance_client) {
        bool resolved = false;
        for (size_t m = 0; m < 3u && !resolved; ++m) {
            const auto* mgr = static_cast<const uint8_t*>(instance_client) + mgr_offsets[m];
            uint8_t* begin = nullptr;
            uint8_t* end = nullptr;
            if (!read_mem_p4(mgr, layout.inv_mgr_entries_begin, begin) ||
                !read_mem_p4(mgr, layout.inv_mgr_entries_end, end) ||
                !begin || !end || end < begin) {
                continue;
            }
            const size_t count = std::min<size_t>(
                static_cast<size_t>(end - begin) / kInvMgrEntryStride, kMaxInvMgrEntries);
            for (size_t i = 0; i < count; ++i) {
                const uint8_t* entry = begin + i * kInvMgrEntryStride;
                void* inv_ptr = nullptr;
                uint32_t inv_id = 0;
                if (!read_mem_p4(entry, 0x08u, inv_ptr) || !inv_ptr) continue;
                if (!read_mem_p4(entry, 0x00u, inv_id)) continue;
                if (inv_ptr == hint_inventory && out.item_id != 0) {
                    if (out.inventory_id == 0 && inv_id != 0) out.inventory_id = inv_id;
                    continue;
                }
                uint32_t found_item_id = 0;
                int32_t gx = -1;
                int32_t gy = -1;
                if (find_entity_in_inventory(inv_ptr, found_item_id, gx, gy)) {
                    if (inv_id != 0) out.inventory_id = inv_id;
                    out.item_id = found_item_id;
                    out.grid_x = gx;
                    out.grid_y = gy;
                    resolved = true;
                    break;
                }
            }
        }
    }

    // Pass 3 (InventoryItemView enrichment & final fallback via UIManager active_tooltip_owner / hovered).
    if (ui_manager) {
        void* starts[2] = {nullptr, nullptr};
        (void)read_mem_p4(ui_manager, layout.uimgr_tooltip_owner_off, starts[0]);
        (void)read_mem_p4(ui_manager, layout.uimgr_hovered_off, starts[1]);

        for (size_t s = 0; s < 2u; ++s) {
            void* cur = starts[s];
            if (!cur || (s == 1u && cur == starts[0])) continue;
            for (int hop = 0; hop < 16 && cur != nullptr; ++hop) {
                uint16_t tag = 0;
                uint64_t vt = 0;
                const bool is_view =
                    (read_mem_p4(cur, layout.ctrl_tag_off, tag) && tag == NM_TAG_INV_ITEM_VIEW) ||
                    (layout.vt_inv_item_view != 0 && read_mem_p4(cur, 0, vt) && vt == layout.vt_inv_item_view);
                if (is_view) {
                    void* view_ent = nullptr;
                    if (read_mem_p4(cur, layout.item_view_entity_off, view_ent) && view_ent == item_entity) {
                        out.item_view = cur;
                        if (out.item_id == 0) {
                            uint32_t vid = 0;
                            if (read_mem_p4(cur, layout.item_view_item_id_off, vid) && vid != 0) {
                                out.item_id = vid;
                            }
                        }
                        if (out.inventory_id == 0) {
                            void* grid = nullptr;
                            uint32_t gid = 0;
                            if (read_mem_p4(cur, layout.ctrl_parent_off, grid) && grid &&
                                read_mem_p4(grid, layout.inv_grid_inv_id_off, gid) && gid != 0) {
                                out.inventory_id = gid;
                            }
                        }
                        if (out.grid_x < 0 && out.grid_y < 0 && layout.item_view_inventory_off != 0) {
                            void* view_inv = nullptr;
                            if (read_mem_p4(cur, layout.item_view_inventory_off, view_inv) &&
                                view_inv && view_inv != hint_inventory) {
                                uint32_t found_id = 0;
                                int32_t gx = -1;
                                int32_t gy = -1;
                                if (find_entity_in_inventory(view_inv, found_id, gx, gy)) {
                                    if (out.item_id == 0) out.item_id = found_id;
                                    out.grid_x = gx;
                                    out.grid_y = gy;
                                }
                            }
                        }
                        return;
                    }
                }
                void* next = nullptr;
                if (!read_mem_p4(cur, layout.ctrl_parent_off, next)) break;
                cur = next;
            }
        }
    }
}

uint32_t Phase4Services::collect_and_invalidate_item_popups_raw(
    void*                          ui_manager,
    const TooltipInvalidateLayout& layout,
    WStringDestroyCallback         destroy_ws_cb,
    void*                          destroy_ws_ud) noexcept {
    if (!ui_manager || layout.vt_item_popup == 0) return 0u;

    constexpr size_t   kMaxPopups             = 64u;
    constexpr size_t   kMaxVisited            = 256u;
    constexpr uint8_t  kMaxSubtreeDepth       = 16u;
    constexpr size_t   kTooltipEntryStride    = 24u;
    constexpr uint16_t kTagItemHoverContainer = 0x44DFu;

    void* popups[kMaxPopups] = {};
    size_t popup_count = 0;

    void* visited[kMaxVisited] = {};
    size_t visited_count = 0;

    auto was_visited = [&](void* p) -> bool {
        for (size_t i = 0; i < visited_count; ++i) {
            if (visited[i] == p) return true;
        }
        return false;
    };

    auto add_popup_if_match = [&](void* ctrl) {
        if (!ctrl || popup_count >= kMaxPopups) return;
        uint64_t vt = 0;
        if (!read_mem_p4(ctrl, 0, vt) || vt != layout.vt_item_popup) return;
        for (size_t i = 0; i < popup_count; ++i) {
            if (popups[i] == ctrl) return;
        }
        popups[popup_count++] = ctrl;
    };

    auto scan_subtree = [&](void* root) {
        if (!root) return;
        struct Frame {
            void*   node;
            uint8_t depth;
        };
        Frame stk[kMaxVisited];
        size_t sp = 0;
        stk[sp++] = Frame{root, 0u};

        while (sp > 0) {
            const Frame f = stk[--sp];
            void* node = f.node;
            if (!node || was_visited(node)) continue;
            if (visited_count >= kMaxVisited) break;
            visited[visited_count++] = node;

            add_popup_if_match(node);

            uint16_t tag = 0;
            if (read_mem_p4(node, layout.ctrl_tag_off, tag) && tag == kTagItemHoverContainer) {
                void* primary = nullptr;
                if (read_mem_p4(node, layout.hover_cont_primary_off, primary) && primary && sp < kMaxVisited) {
                    stk[sp++] = Frame{primary, static_cast<uint8_t>(f.depth + 1u)};
                }
            }

            if (f.depth >= kMaxSubtreeDepth) continue;
            uint8_t* ch_begin = nullptr;
            uint8_t* ch_end = nullptr;
            if (read_mem_p4(node, layout.ctrl_children_begin_off, ch_begin) &&
                read_mem_p4(node, layout.ctrl_children_end_off, ch_end) &&
                ch_begin && ch_end && ch_end >= ch_begin) {
                const size_t count = std::min<size_t>(
                    static_cast<size_t>(ch_end - ch_begin) / sizeof(void*), 128u);
                for (size_t i = 0; i < count && sp < kMaxVisited; ++i) {
                    void* child = nullptr;
                    if (read_mem_p4(ch_begin, i * sizeof(void*), child) && child) {
                        stk[sp++] = Frame{child, static_cast<uint8_t>(f.depth + 1u)};
                    }
                }
            }
        }
    };

    auto scan_hover_container = [&](void* hc) {
        if (!hc) return;
        void* primary = nullptr;
        if (read_mem_p4(hc, layout.hover_cont_primary_off, primary) && primary) {
            scan_subtree(primary);
        }
        scan_subtree(hc);
    };

    auto scan_control_tooltips = [&](void* owner) {
        if (!owner) return;
        uint8_t* begin = nullptr;
        uint8_t* end = nullptr;
        if (!read_mem_p4(owner, layout.ctrl_tooltips_begin_off, begin) ||
            !read_mem_p4(owner, layout.ctrl_tooltips_end_off, end) ||
            !begin || !end || end < begin) {
            return;
        }
        const size_t count = std::min<size_t>(
            static_cast<size_t>(end - begin) / kTooltipEntryStride, 64u);
        for (size_t i = 0; i < count; ++i) {
            void* tip = nullptr;
            if (read_mem_p4(begin, i * kTooltipEntryStride, tip) && tip) {
                scan_subtree(tip);
            }
        }
    };

    auto is_inv_item_view = [&](void* ctrl) -> bool {
        if (!ctrl) return false;
        uint16_t tag = 0;
        if (read_mem_p4(ctrl, layout.ctrl_tag_off, tag) && tag == NM_TAG_INV_ITEM_VIEW) return true;
        if (layout.vt_inv_item_view != 0) {
            uint64_t vt = 0;
            if (read_mem_p4(ctrl, 0, vt) && vt == layout.vt_inv_item_view) return true;
        }
        return false;
    };

    // Source 1: UIManager+0x270 active_tooltip_owner (covers inventory, map device, ground, chat, trade, comparison).
    void* active_owner = nullptr;
    if (read_mem_p4(ui_manager, layout.uimgr_tooltip_owner_off, active_owner) && active_owner) {
        scan_control_tooltips(active_owner);
        scan_subtree(active_owner);
        if (is_inv_item_view(active_owner)) {
            void* hc = nullptr;
            if (read_mem_p4(active_owner, layout.item_view_hover_cont_off, hc) && hc) {
                scan_hover_container(hc);
            }
        }
    }

    // Source 2: UIManager+0x230 hovered ancestor chain (covers InventoryItemView+0x4f8 hover_container & attached tooltips).
    void* cur = nullptr;
    if (read_mem_p4(ui_manager, layout.uimgr_hovered_off, cur) && cur) {
        for (int hop = 0; hop < 16 && cur != nullptr; ++hop) {
            scan_control_tooltips(cur);
            if (is_inv_item_view(cur)) {
                void* hc = nullptr;
                if (read_mem_p4(cur, layout.item_view_hover_cont_off, hc) && hc) {
                    scan_hover_container(hc);
                }
            }
            void* next = nullptr;
            if (!read_mem_p4(cur, layout.ctrl_parent_off, next)) break;
            cur = next;
        }
    }

    uint32_t invalidated = 0u;
    for (size_t i = 0; i < popup_count; ++i) {
        auto* popup_bytes = static_cast<uint8_t*>(popups[i]);
        if (!ptr_readable_p4(popup_bytes + layout.hover_is_dirty_off, 1u)) continue;
        popup_bytes[layout.hover_is_dirty_off] = 1u;

        uint8_t copy_valid = 0u;
        if (read_mem_p4(popup_bytes, layout.hover_copy_valid_off, copy_valid) && copy_valid != 0u) {
            if (destroy_ws_cb != nullptr) {
                destroy_ws_cb(popup_bytes + layout.hover_copy_text_off, destroy_ws_ud);
            }
            if (ptr_readable_p4(popup_bytes + layout.hover_copy_valid_off, 1u)) {
                popup_bytes[layout.hover_copy_valid_off] = 0u;
            }
        }
        ++invalidated;
    }
    return invalidated;
}

} // namespace nativemods
