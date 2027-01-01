#include "readable_cache.hpp"
#include "phase2_services.hpp"

#include "address_table.hpp"
#include "atlas_cluster_jewels.hpp"
#include "exception_wall.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "phase1_services.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <cwchar>
#include <mutex>
#include <string>
#include <unordered_set>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

// --- ABI 0.4.0 prefix layout static_asserts (zero hidden padding, exact C# LayoutKind.Sequential parity) ---
static_assert(NM_ABI_VERSION >= 0x00000400u, "NM_ABI_VERSION must be >= 0.4.0");
static_assert(sizeof(nm_abi_table_t) >= 864u, "nm_abi_table_t must preserve 0.4.0 prefix (8 + 107*8)");
static_assert(offsetof(nm_abi_table_t, pregame_set_callbacks) == 8u + 88u * 8u, "ABI 0.3.0 prefix preserved");
static_assert(offsetof(nm_abi_table_t, world_get_local_player) == 8u + 89u * 8u, "ABI 0.4.0 starts at slot 89");
static_assert(offsetof(nm_abi_table_t, camera_set_zoom_override) == 8u + 106u * 8u, "ABI 0.4.0 ends at slot 106");
static_assert(sizeof(nm_world_entity_query_t) == 160u, "nm_world_entity_query_t must be 160 bytes");
static_assert(sizeof(nm_world_entity_snapshot_t) == 760u, "nm_world_entity_snapshot_t must be 760 bytes");
static_assert(offsetof(nm_world_entity_snapshot_t, entity_ptr) == 8u, "entity_ptr at +8");
static_assert(offsetof(nm_world_entity_snapshot_t, metadata_path) == 56u, "metadata_path at +56");
static_assert(offsetof(nm_world_entity_snapshot_t, world_item) == 312u, "world_item at +312");
static_assert(sizeof(nm_stat_entry_t) == 8u, "nm_stat_entry_t must be 8 bytes");
static_assert(sizeof(nm_area_info_t) == 352u, "nm_area_info_t must be 352 bytes");
static_assert(offsetof(nm_area_info_t, ruleset_ids) == 32u, "ruleset_ids at +32");
static_assert(offsetof(nm_area_info_t, area_id) == 96u, "area_id at +96");
static_assert(offsetof(nm_area_info_t, area_name) == 224u, "area_name at +224");
static_assert(sizeof(nm_item_filter_state_t) == 784u, "nm_item_filter_state_t must be 784 bytes");
static_assert(offsetof(nm_item_filter_state_t, filter_name) == 16u, "filter_name at +16");
static_assert(offsetof(nm_item_filter_state_t, filter_folder) == 144u, "filter_folder at +144");
static_assert(offsetof(nm_item_filter_state_t, filter_path) == 400u, "filter_path at +400");
static_assert(sizeof(nm_item_filter_result_t) == 72u, "nm_item_filter_result_t must be 72 bytes");
static_assert(offsetof(nm_item_filter_result_t, label_x) == 52u, "label_x at +52");
static_assert(sizeof(nm_camera_state_t) == 120u, "nm_camera_state_t must be 120 bytes");
static_assert(offsetof(nm_camera_state_t, view_proj) == 56u, "view_proj at +56");

// --- ABI 0.7.0 prefix layout static_asserts (zero hidden padding, exact C# LayoutKind.Sequential parity) ---
static_assert(NM_ABI_VERSION >= 0x00000800u, "NM_ABI_VERSION must be >= 0.8.0");
static_assert(sizeof(nm_abi_table_t) >= 1304u, "nm_abi_table_t must preserve 0.8.0 prefix (8 + 162*8)");
static_assert(offsetof(nm_abi_table_t, world_create_client_object_ex) == 8u + 144u * 8u, "ABI 0.6.0 prefix preserved");
static_assert(offsetof(nm_abi_table_t, world_get_player_allocation_key) == 8u + 145u * 8u, "ABI 0.7.0 starts at slot 145");
static_assert(offsetof(nm_abi_table_t, world_get_world_item_allocation) == 8u + 146u * 8u, "Slot 146 world item allocation");
static_assert(offsetof(nm_abi_table_t, world_get_entity_life_pools) == 8u + 147u * 8u, "Slot 147 entity life pools");
static_assert(offsetof(nm_abi_table_t, world_has_player_quest_flag) == 8u + 148u * 8u, "Slot 148 has player quest flag");
static_assert(offsetof(nm_abi_table_t, world_list_player_quest_flags) == 8u + 149u * 8u, "ABI 0.7.0 ends at slot 149");
static_assert(offsetof(nm_area_info_t, transition_type) == 0x16u, "nm_area_info_t.transition_type at +0x16");
static_assert(offsetof(nm_area_info_t, reserved) == 0x17u, "nm_area_info_t.reserved at +0x17");
static_assert(sizeof(nm_world_item_allocation_t) == 32u, "nm_world_item_allocation_t must be 32 bytes");
static_assert(offsetof(nm_world_item_allocation_t, entity_id) == 0x00u, "alloc.entity_id at +0x00");
static_assert(offsetof(nm_world_item_allocation_t, owner_allocation_key) == 0x04u, "alloc.owner_allocation_key at +0x04");
static_assert(offsetof(nm_world_item_allocation_t, local_player_allocation_key) == 0x08u, "alloc.local_player_allocation_key at +0x08");
static_assert(offsetof(nm_world_item_allocation_t, duration_ms) == 0x0Cu, "alloc.duration_ms at +0x0c");
static_assert(offsetof(nm_world_item_allocation_t, expire_tick_ms) == 0x10u, "alloc.expire_tick_ms at +0x10");
static_assert(offsetof(nm_world_item_allocation_t, remaining_ms) == 0x14u, "alloc.remaining_ms at +0x14");
static_assert(offsetof(nm_world_item_allocation_t, is_permanently_allocated) == 0x18u, "alloc.is_permanently_allocated at +0x18");
static_assert(offsetof(nm_world_item_allocation_t, is_allocated_to_other) == 0x19u, "alloc.is_allocated_to_other at +0x19");
static_assert(offsetof(nm_world_item_allocation_t, is_allocated_to_local) == 0x1Au, "alloc.is_allocated_to_local at +0x1a");
static_assert(offsetof(nm_world_item_allocation_t, is_dropped_fresh) == 0x1Bu, "alloc.is_dropped_fresh at +0x1b");
static_assert(offsetof(nm_world_item_allocation_t, reserved) == 0x1Cu, "alloc.reserved at +0x1c");
static_assert(sizeof(nm_life_pool_t) == 28u, "nm_life_pool_t must be 28 bytes");
static_assert(offsetof(nm_life_pool_t, current) == 0x00u, "pool.current at +0x00");
static_assert(offsetof(nm_life_pool_t, maximum) == 0x04u, "pool.maximum at +0x04");
static_assert(offsetof(nm_life_pool_t, flat_reserved) == 0x08u, "pool.flat_reserved at +0x08");
static_assert(offsetof(nm_life_pool_t, reserved_permyriad) == 0x0Cu, "pool.reserved_permyriad at +0x0c");
static_assert(offsetof(nm_life_pool_t, total_reserved) == 0x10u, "pool.total_reserved at +0x10");
static_assert(offsetof(nm_life_pool_t, unreserved_max) == 0x14u, "pool.unreserved_max at +0x14");
static_assert(offsetof(nm_life_pool_t, recharge_delay_sec) == 0x18u, "pool.recharge_delay_sec at +0x18");
static_assert(sizeof(nm_life_pools_t) == 96u, "nm_life_pools_t must be 96 bytes");
static_assert(offsetof(nm_life_pools_t, entity_id) == 0x00u, "pools.entity_id at +0x00");
static_assert(offsetof(nm_life_pools_t, corpse_usable) == 0x04u, "pools.corpse_usable at +0x04");
static_assert(offsetof(nm_life_pools_t, prevent_corpse_sinking) == 0x05u, "pools.prevent_corpse_sinking at +0x05");
static_assert(offsetof(nm_life_pools_t, reserved) == 0x06u, "pools.reserved at +0x06");
static_assert(offsetof(nm_life_pools_t, life) == 0x08u, "pools.life at +0x08");
static_assert(offsetof(nm_life_pools_t, mana) == 0x24u, "pools.mana at +0x24");
static_assert(offsetof(nm_life_pools_t, energy_shield) == 0x40u, "pools.energy_shield at +0x40");
static_assert(offsetof(nm_life_pools_t, reserved2) == 0x5Cu, "pools.reserved2 at +0x5c");

namespace {

std::mutex                  g_p2_cb_mutex;
nm_area_event_callback_t    g_area_cb = nullptr;
void*                       g_area_ud = nullptr;
nm_filter_reload_callback_t g_filter_reload_cb = nullptr;
void*                       g_filter_reload_ud = nullptr;

std::atomic<bool>           g_has_area_cb{false};
std::atomic<bool>           g_has_filter_reload_cb{false};
std::atomic<nm_build_id_t>  g_p2_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>       g_p2_image_base{0};

// Track pending area entry between ClientWorld::InitArea and AreaLoadingState::Leave so
// we emit NM_AREA_EVT_ENTERED cleanly once gameplay/entities/rulesets are active.
std::atomic<bool>           g_area_enter_pending{false};

void copy_utf8_fixed(char* dst, size_t cap, const std::string& src) noexcept {
    if (!dst || cap == 0) return;
    const size_t n = std::min(src.size(), cap - 1);
    if (n > 0) {
        std::memcpy(dst, src.data(), n);
    }
    dst[n] = '\0';
}

void fire_area_event_guarded(int32_t event_kind, const nm_area_info_t* area_info) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!area_info || !g_has_area_cb.load(std::memory_order_acquire)) return;
    nm_area_event_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p2_cb_mutex);
        cb = g_area_cb;
        ud = g_area_ud;
    }
    if (!cb) return;

    struct Ctx {
        nm_area_event_callback_t cb;
        int32_t                  kind;
        const nm_area_info_t*    info;
        void*                    ud;
    } ctx{cb, event_kind, area_info, ud};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->kind, c->info, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void fire_filter_reloaded_guarded(int32_t succeeded, const nm_item_filter_state_t* filter_state) {
    ActiveWork work;
    if (!work.admitted()) return;
    if (!filter_state || !g_has_filter_reload_cb.load(std::memory_order_acquire)) return;
    nm_filter_reload_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p2_cb_mutex);
        cb = g_filter_reload_cb;
        ud = g_filter_reload_ud;
    }
    if (!cb) return;

    struct Ctx {
        nm_filter_reload_callback_t   cb;
        int32_t                       ok;
        const nm_item_filter_state_t* state;
        void*                         ud;
    } ctx{cb, succeeded, filter_state, ud};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->ok, c->state, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

bool ptr_readable_safe(const void* p, size_t len) noexcept {
    return nativemods::ptr_readable_cached(p, len);
}

template <typename T>
bool read_mem(const void* base, size_t offset, T& out) noexcept {
    if (!base) return false;
    const auto* addr = static_cast<const uint8_t*>(base) + offset;
    if (!ptr_readable_safe(addr, sizeof(T))) return false;
    std::memcpy(&out, addr, sizeof(T));
    return true;
}

std::string wide_chars_to_utf8(const wchar_t* ptr, size_t len) {
    if (!ptr || len == 0 || len > 8192) return {};
#if defined(_WIN32)
    const int needed = WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
#else
    std::string out;
    out.reserve(len);
    for (size_t i = 0; i < len; ++i) {
        const uint32_t cp = static_cast<uint32_t>(ptr[i]);
        if (cp < 0x80u) {
            out.push_back(static_cast<char>(cp));
        } else if (cp < 0x800u) {
            out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        } else {
            out.push_back(static_cast<char>(0xE0u | ((cp >> 12) & 0x0Fu)));
            out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        }
    }
    return out;
#endif
}

std::string read_c_wstr_safe(const wchar_t* ptr) {
    if (!ptr || !ptr_readable_safe(ptr, sizeof(wchar_t))) return {};
    size_t len = 0;
    while (len < 512u && ptr_readable_safe(ptr + len, sizeof(wchar_t)) && ptr[len] != L'\0') {
        ++len;
    }
    return wide_chars_to_utf8(ptr, len);
}

uint32_t pack_rgba_u32(const uint8_t rgba[4]) noexcept {
    return (static_cast<uint32_t>(rgba[0]) << 24) |
           (static_cast<uint32_t>(rgba[1]) << 16) |
           (static_cast<uint32_t>(rgba[2]) << 8)  |
           static_cast<uint32_t>(rgba[3]);
}

#if defined(_WIN32)

struct WStringView {
    const wchar_t* ptr;
    uint64_t       len;
};

struct MsvcWString {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcWString) == 32u, "MSVC std::wstring must be 32 bytes");

struct alignas(8) RawItemFilterStyle {
    uint8_t bytes[0x40];
};
static_assert(sizeof(RawItemFilterStyle) == 0x40u, "ItemFilterStyle must be 0x40 bytes");

struct HighlightState {
    uint32_t local_player_alloc_id;
    uint8_t  always_highlight;
    uint8_t  highlight_key_held;
    uint8_t  key_pickup_enabled;
    uint8_t  key_pickup_held;
    uint32_t pad;
};
static_assert(sizeof(HighlightState) == 12u, "HighlightState must be 12 bytes");

size_t off_or(nm_build_id_t bid, std::string_view name, size_t fallback) noexcept {
    if (bid != NM_BUILD_UNKNOWN && bid != NM_BUILD_SYNTHETIC) {
        if (const EmbeddedOffset* o = find_offset(bid, name)) {
            return o->offset;
        }
    }
    return fallback;
}

uint64_t sym_addr(nm_build_id_t bid, uint64_t base, std::string_view name) noexcept {
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return 0;
    const EmbeddedSymbol* s = find_symbol(bid, name);
    if (!s || s->rva == 0 || s->status == NM_SYM_STATUS_UNVERIFIED) return 0;
    return base + s->rva;
}

std::wstring utf8_to_wide_p2(const char* s) {
    if (!s || s[0] == '\0') return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, w.data(), n);
    return w;
}

std::string read_msvc_ws_safe(const void* addr) {
    if (!ptr_readable_safe(addr, sizeof(MsvcWString))) return {};
    const auto* ws = static_cast<const MsvcWString*>(addr);
    if (ws->size == 0 || ws->size > 4096) return {};
    const wchar_t* chars = (ws->cap >= 8) ? ws->ptr : ws->buf;
    if (!chars || !ptr_readable_safe(chars, static_cast<size_t>(ws->size) * sizeof(wchar_t))) return {};
    return wide_chars_to_utf8(chars, static_cast<size_t>(ws->size));
}

void destroy_msvc_ws_unguarded(nm_build_id_t bid, uint64_t base, MsvcWString& ws) {
    const uint64_t dtor = sym_addr(bid, base, "runtime.wstring_destroy");
    if (dtor != 0) {
        using DtorFn = void(NM_CALL*)(void*);
        reinterpret_cast<DtorFn>(static_cast<uintptr_t>(dtor))(&ws);
    }
}

struct LiveInGamePointers {
    void* ingame_state = nullptr;
    void* client_world = nullptr;
    void* instance_client = nullptr;
    void* ingame_ui = nullptr;
    void* camera_ctrl = nullptr;
};

LiveInGamePointers resolve_ingame_pointers_unguarded(nm_build_id_t bid, uint64_t base) {
    LiveInGamePointers out{};

    const uint64_t ss_global = sym_addr(bid, base, "frame.state_stack_global");
    if (ss_global != 0) {
        void* ss = nullptr;
        if (read_mem(reinterpret_cast<const void*>(static_cast<uintptr_t>(ss_global)), 0, ss) && ss) {
            const uint64_t vt_ingame = sym_addr(bid, base, "frame.vtable_ingame_state");
            const size_t begin_off = off_or(bid, "frame.state_stack.active_begin", 0x08u);
            const size_t end_off   = off_or(bid, "frame.state_stack.active_end", 0x10u);
            const size_t sid_off   = off_or(bid, "frame.state.state_id", 0x209u);

            uint8_t* vec_begin = nullptr;
            uint8_t* vec_end = nullptr;
            if (read_mem(ss, begin_off, vec_begin) && read_mem(ss, end_off, vec_end) &&
                vec_begin && vec_end && vec_end >= vec_begin) {
                const size_t count = static_cast<size_t>(vec_end - vec_begin) / 0x10u;
                if (count > 0 && count <= 64 && ptr_readable_safe(vec_begin, count * 0x10u)) {
                    for (size_t i = count; i > 0; --i) {
                        void* st = nullptr;
                        if (!read_mem(vec_begin + (i - 1) * 0x10u, 0, st) || !st) continue;
                        uint64_t vt = 0;
                        uint8_t sid = 0xFFu;
                        (void)read_mem(st, 0, vt);
                        (void)read_mem(st, sid_off, sid);
                        if ((vt_ingame != 0 && vt == vt_ingame) || sid == 4u) {
                            out.ingame_state = st;
                            break;
                        }
                    }
                }
            }
        }
    }

    if (out.ingame_state) {
        (void)read_mem(out.ingame_state, off_or(bid, "frame.ingame_state.world", 0x218u), out.client_world);
        (void)read_mem(out.ingame_state, off_or(bid, "frame.ingame_state.ingame_ui", 0x978u), out.ingame_ui);
        (void)read_mem(out.ingame_state, off_or(bid, "frame.ingame_state.camera_ctrl", 0x270u), out.camera_ctrl);
    }

    if (out.client_world) {
        (void)read_mem(out.client_world, off_or(bid, "world.client_world.instance_client", 0x968u), out.instance_client);
    }

    if (!out.instance_client) {
        const uint64_t fn_ic = sym_addr(bid, base, "world.get_instance_client");
        if (fn_ic != 0) {
            using GetIcFn = void*(NM_CALL*)();
            out.instance_client = reinterpret_cast<GetIcFn>(static_cast<uintptr_t>(fn_ic))();
        }
    }

    if (!out.client_world && out.instance_client) {
        (void)read_mem(out.instance_client, off_or(bid, "network.instance_client.world", 0xC278u), out.client_world);
    }

    return out;
}

void* resolve_entity_by_id_unguarded(nm_build_id_t bid, void* client_world, uint32_t entity_id) {
    if (!client_world) return nullptr;
    if (entity_id == 0u) {
        void* lp = nullptr;
        (void)read_mem(client_world, off_or(bid, "world.client_world.local_player", 0x970u), lp);
        return lp;
    }
    const size_t em_off = off_or(bid, "world.client_world.entity_manager", 0xA18u);
    const auto* em = static_cast<const uint8_t*>(client_world) + em_off;
    const size_t awake_off  = off_or(bid, "world.entity_mgr.awake_map", 0x10u);
    const size_t asleep_off = off_or(bid, "world.entity_mgr.asleep_map", 0x20u);

    void* awake_head = nullptr;
    if (read_mem(em, awake_off, awake_head) && awake_head) {
        if (void* ent = Phase2Services::find_entity_in_rb_tree(awake_head, entity_id)) {
            return ent;
        }
    }
    void* asleep_head = nullptr;
    if (read_mem(em, asleep_off, asleep_head) && asleep_head) {
        if (void* ent = Phase2Services::find_entity_in_rb_tree(asleep_head, entity_id)) {
            return ent;
        }
    }
    return nullptr;
}

void* call_get_component_unguarded(nm_build_id_t bid, uint64_t base, const char* sym_name, void* entity) {
    if (!entity) return nullptr;
    const uint64_t fn_addr = sym_addr(bid, base, sym_name);
    if (fn_addr == 0) return nullptr;
    using GetCompFn = void*(NM_CALL*)(void*);
    return reinterpret_cast<GetCompFn>(static_cast<uintptr_t>(fn_addr))(entity);
}

void populate_entity_snapshot_unguarded(
    nm_build_id_t               bid,
    uint64_t                    base,
    void*                       entity,
    void*                       local_player,
    bool                        include_world_item,
    nm_world_entity_snapshot_t& out) {
    std::memset(&out, 0, sizeof(out));
    out.struct_size = sizeof(out);
    out.world_item.grid_x = -1;
    out.world_item.grid_y = -1;
    if (!entity || !ptr_readable_safe(entity, 0xA0)) return;

    out.entity_ptr = entity;
    (void)read_mem(entity, off_or(bid, "world.entity.id", 0x88u), out.entity_id);

    // Metadata path from ObjectTypeSlot (+0x08) -> std::wstring at +0x08
    void* ot_slot = nullptr;
    if (read_mem(entity, off_or(bid, "world.entity.object_type_slot", 0x08u), ot_slot) && ot_slot) {
        const std::string meta = read_msvc_ws_safe(static_cast<const uint8_t*>(ot_slot) + 0x08u);
        copy_utf8_fixed(out.metadata_path, sizeof(out.metadata_path), meta);
    }

    // Positioned component (cached fast path at Entity+0x98, fallback components.get_positioned)
    void* pos = nullptr;
    (void)read_mem(entity, off_or(bid, "world.entity.positioned", 0x98u), pos);
    if (!pos) {
        pos = call_get_component_unguarded(bid, base, "components.get_positioned", entity);
    }
    if (pos && ptr_readable_safe(pos, 0x2C0u)) {
        (void)read_mem(pos, off_or(bid, "components.positioned.grid_x", 0x294u), out.grid_x);
        (void)read_mem(pos, off_or(bid, "components.positioned.grid_y", 0x298u), out.grid_y);
        (void)read_mem(pos, off_or(bid, "components.positioned.world_x", 0x2B8u), out.world_x);
        (void)read_mem(pos, off_or(bid, "components.positioned.world_y", 0x2BCu), out.world_y);
        int32_t grid_z = 0x7FFFFFFF;
        (void)read_mem(pos, off_or(bid, "components.positioned.grid_z", 0x290u), grid_z);
        if (grid_z != 0x7FFFFFFF) {
            (void)read_mem(pos, off_or(bid, "components.positioned.world_z", 0x2B4u), out.world_z);
        } else {
            const uint64_t fn_z = sym_addr(bid, base, "world.positioned_get_world_z");
            if (fn_z != 0) {
                using GetZFn = float(NM_CALL*)(void*);
                out.world_z = reinterpret_cast<GetZFn>(static_cast<uintptr_t>(fn_z))(pos);
            } else {
                (void)read_mem(pos, off_or(bid, "components.positioned.world_z", 0x2B4u), out.world_z);
            }
        }
    }

    uint32_t kinds = NM_ENTITY_KIND_NONE;
    if (entity == local_player && local_player != nullptr) {
        kinds |= NM_ENTITY_KIND_LOCAL_PLAYER | NM_ENTITY_KIND_PLAYER;
    }

    if (call_get_component_unguarded(bid, base, "components.get_player", entity) != nullptr) {
        kinds |= NM_ENTITY_KIND_PLAYER;
    }
    if (void* wi = call_get_component_unguarded(bid, base, "components.get_world_item", entity)) {
        kinds |= NM_ENTITY_KIND_WORLD_ITEM;
        const uint64_t fn_vis = sym_addr(bid, base, "items.world_item_is_visible");
        if (fn_vis != 0) {
            using IsVisFn = uint8_t(NM_CALL*)(void*);
            out.filter_visible = reinterpret_cast<IsVisFn>(static_cast<uintptr_t>(fn_vis))(wi) ? 1u : 0u;
        } else {
            uint8_t style_valid = 0;
            uint8_t flags0 = 0;
            if (read_mem(wi, off_or(bid, "items.world_item.filter_style_valid", 0xB0u), style_valid) && style_valid != 0 &&
                read_mem(wi, off_or(bid, "items.world_item.filter_style", 0x70u), flags0)) {
                out.filter_visible = ((flags0 & 0x01u) == 0u) ? 1u : 0u;
            } else {
                out.filter_visible = 1u;
            }
        }
        if (include_world_item) {
            void* inner_item = nullptr;
            if (read_mem(wi, off_or(bid, "items.world_item.item_entity", 0x28u), inner_item) && inner_item) {
                Phase1Services::populate_item_snapshot_unguarded(bid, base, inner_item, out.world_item);
            }
        }
    }
    if (void* chest = call_get_component_unguarded(bid, base, "components.get_chest", entity)) {
        kinds |= NM_ENTITY_KIND_CHEST;
        uint8_t opened = 0;
        if (read_mem(chest, off_or(bid, "components.chest.is_opened", 0x168u), opened) && opened != 0) {
            out.is_opened = 1u;
            kinds |= NM_ENTITY_KIND_OPENED;
        }
    }
    if (call_get_component_unguarded(bid, base, "components.get_npc", entity) != nullptr) {
        kinds |= NM_ENTITY_KIND_NPC;
    }
    if (call_get_component_unguarded(bid, base, "components.get_portal", entity) != nullptr) {
        kinds |= NM_ENTITY_KIND_PORTAL;
    }
    if (call_get_component_unguarded(bid, base, "components.get_area_transition", entity) != nullptr) {
        kinds |= NM_ENTITY_KIND_AREA_TRANSITION;
    }
    if (call_get_component_unguarded(bid, base, "components.get_minimap_icon", entity) != nullptr) {
        kinds |= NM_ENTITY_KIND_MINIMAP_ICON;
    }
    if (void* targ = call_get_component_unguarded(bid, base, "components.get_targetable", entity)) {
        uint8_t is_t = 0;
        uint8_t hidden = 0;
        (void)read_mem(targ, off_or(bid, "components.targetable.is_targetable", 0x50u), is_t);
        (void)read_mem(targ, off_or(bid, "components.targetable.hidden_from_player", 0x5Au), hidden);
        if (is_t != 0 && hidden == 0) {
            out.is_targetable = 1u;
            kinds |= NM_ENTITY_KIND_TARGETABLE;
        }
    }
    if (void* life = call_get_component_unguarded(bid, base, "components.get_life", entity)) {
        (void)read_mem(life, off_or(bid, "components.life.max_hp", 0x1A4u), out.max_hp);
        (void)read_mem(life, off_or(bid, "components.life.cur_hp", 0x1A8u), out.hp);
        if (out.hp > 0) {
            out.is_alive = 1u;
            kinds |= NM_ENTITY_KIND_ALIVE;
        }
        const bool non_monster_kind =
            (kinds & (NM_ENTITY_KIND_PLAYER | NM_ENTITY_KIND_NPC | NM_ENTITY_KIND_WORLD_ITEM |
                      NM_ENTITY_KIND_CHEST | NM_ENTITY_KIND_PORTAL | NM_ENTITY_KIND_AREA_TRANSITION)) != 0u;
        if (!non_monster_kind) {
            kinds |= NM_ENTITY_KIND_MONSTER;
        }
    } else if (std::strstr(out.metadata_path, "Metadata/Monsters/") != nullptr) {
        kinds |= NM_ENTITY_KIND_MONSTER;
    }
    if (void* omp = call_get_component_unguarded(bid, base, "components.get_magic_properties", entity)) {
        int32_t rar = 0;
        if (read_mem(omp, off_or(bid, "components.magic_props.rarity", 0x144u), rar) && rar >= 0) {
            out.rarity = static_cast<uint32_t>(rar);
        }
    }

    out.kind_flags = kinds;
}

void* resolve_options_singleton_unguarded(nm_build_id_t bid, uint64_t base) {
    const uint64_t fn_opt = sym_addr(bid, base, "items.options_singleton_get");
    if (fn_opt != 0) {
        using OptFn = void*(NM_CALL*)();
        return reinterpret_cast<OptFn>(static_cast<uintptr_t>(fn_opt))();
    }
    const uint64_t g_opt = sym_addr(bid, base, "items.options_singleton_global");
    return (g_opt != 0) ? reinterpret_cast<void*>(static_cast<uintptr_t>(g_opt)) : nullptr;
}

void populate_filter_state_unguarded(nm_build_id_t bid, uint64_t base, nm_item_filter_state_t& out) {
    std::memset(&out, 0, sizeof(out));
    out.struct_size = sizeof(out);

    void* opt = resolve_options_singleton_unguarded(bid, base);
    if (!opt || !ptr_readable_safe(opt, 0x560u)) return;

    uint32_t filter_kind = 0;
    void* filter_ptr = nullptr;
    uint8_t filter_valid = 0;
    (void)read_mem(opt, off_or(bid, "items.options.filter_kind", 0x510u), filter_kind);
    (void)read_mem(opt, off_or(bid, "items.options.active_filter_ptr", 0x518u), filter_ptr);
    (void)read_mem(opt, off_or(bid, "items.options.filter_valid", 0x545u), filter_valid);

    out.filter_kind = filter_kind;
    out.loaded = (filter_valid != 0 && filter_kind != 0 && filter_ptr != nullptr) ? 1u : 0u;

    if (out.loaded && ptr_readable_safe(filter_ptr, 0x40u)) {
        uint8_t* r_begin = nullptr;
        uint8_t* r_end = nullptr;
        if (read_mem(filter_ptr, off_or(bid, "items.filter.rules_begin", 0x08u), r_begin) &&
            read_mem(filter_ptr, off_or(bid, "items.filter.rules_end", 0x10u), r_end) &&
            r_begin && r_end && r_end >= r_begin) {
            out.rule_count = static_cast<uint32_t>(static_cast<size_t>(r_end - r_begin) / 0x58u);
        }
        const std::string src = read_msvc_ws_safe(
            static_cast<const uint8_t*>(filter_ptr) + off_or(bid, "items.filter.source_name", 0x20u));
        copy_utf8_fixed(out.filter_path, sizeof(out.filter_path), src);
    }

    const uint64_t fn_hide = sym_addr(bid, base, "items.filter_get_hide_filtered");
    if (fn_hide != 0) {
        using HideFn = uint8_t(NM_CALL*)(void*);
        out.hide_filtered_ground_items = reinterpret_cast<HideFn>(static_cast<uintptr_t>(fn_hide))(opt) ? 1u : 0u;
    }

    const uint64_t fn_folder = sym_addr(bid, base, "items.filter_get_folder");
    if (fn_folder != 0) {
        MsvcWString ws{};
        using FolderFn = MsvcWString*(NM_CALL*)(MsvcWString*);
        reinterpret_cast<FolderFn>(static_cast<uintptr_t>(fn_folder))(&ws);
        copy_utf8_fixed(out.filter_folder, sizeof(out.filter_folder), read_msvc_ws_safe(&ws));
        destroy_msvc_ws_unguarded(bid, base, ws);
    }

    const uint64_t fn_name = sym_addr(bid, base, "items.filter_get_setting_name");
    if (fn_name != 0) {
        MsvcWString ws{};
        using NameFn = MsvcWString*(NM_CALL*)(void*, MsvcWString*, uint8_t);
        reinterpret_cast<NameFn>(static_cast<uintptr_t>(fn_name))(opt, &ws, (filter_kind == 2u) ? 1u : 0u);
        copy_utf8_fixed(out.filter_name, sizeof(out.filter_name), read_msvc_ws_safe(&ws));
        destroy_msvc_ws_unguarded(bid, base, ws);
    }

    if (out.filter_path[0] == '\0' && out.filter_folder[0] != '\0' && out.filter_name[0] != '\0') {
        const std::string joined = std::string(out.filter_folder) + "\\" + std::string(out.filter_name);
        copy_utf8_fixed(out.filter_path, sizeof(out.filter_path), joined);
    }

    // Query Alt-highlight state via WorldLabelManager::GetHighlightState
    LiveInGamePointers ig = resolve_ingame_pointers_unguarded(bid, base);
    if (ig.ingame_ui) {
        void* wlm = nullptr;
        if (read_mem(ig.ingame_ui, off_or(bid, "ui.ingame_ui.world_label_mgr", 0x6E8u), wlm) && wlm) {
            const uint64_t fn_hl = sym_addr(bid, base, "ui.world_label_mgr_highlight");
            if (fn_hl != 0) {
                HighlightState hs{};
                using HlFn = HighlightState*(NM_CALL*)(void*, HighlightState*);
                reinterpret_cast<HlFn>(static_cast<uintptr_t>(fn_hl))(wlm, &hs);
                out.alt_highlight_active = (hs.highlight_key_held != 0 || hs.always_highlight != 0) ? 1u : 0u;
            }
        }
    }
}

bool find_ground_label_rect_unguarded(
    nm_build_id_t bid,
    uint64_t      base,
    void*         ingame_ui,
    void*         target_entity,
    float&        out_x,
    float&        out_y,
    float&        out_w,
    float&        out_h) {
    if (!ingame_ui || !target_entity) return false;
    void* wlm = nullptr;
    if (!read_mem(ingame_ui, off_or(bid, "ui.ingame_ui.world_label_mgr", 0x6E8u), wlm) || !wlm) return false;

    const size_t map_off = off_or(bid, "ui.world_label_mgr.entity_to_label_map", 0x520u);
    void* sentinel = nullptr;
    uint64_t map_size = 0;
    if (!read_mem(wlm, map_off + 0x08u, sentinel) || !sentinel) return false;
    if (!read_mem(wlm, map_off + 0x10u, map_size) || map_size == 0 || map_size > 65536u) return false;

    // Doubly-linked list node: { +0x00 next, +0x08 prev, +0x10 key Entity*, +0x18 val Control* }
    void* cur = nullptr;
    if (!read_mem(sentinel, 0x00u, cur) || !cur) return false;
    for (uint64_t step = 0; step < map_size && cur && cur != sentinel; ++step) {
        void* ent = nullptr;
        void* label = nullptr;
        if (!read_mem(cur, 0x10u, ent) || !read_mem(cur, 0x18u, label)) break;
        if (ent == target_entity && label && ptr_readable_safe(label, 0x270u)) {
            float pos[2] = {0.0f, 0.0f};
            const uint64_t fn_pos = sym_addr(bid, base, "ui.control_get_abs_pos");
            if (fn_pos != 0) {
                using AbsPosFn = void*(NM_CALL*)(void*, float*);
                reinterpret_cast<AbsPosFn>(static_cast<uintptr_t>(fn_pos))(label, pos);
            }
            float w = 0.0f;
            float h = 0.0f;
            (void)read_mem(label, 0x268u, w);
            (void)read_mem(label, 0x26Cu, h);
            out_x = pos[0];
            out_y = pos[1];
            out_w = w;
            out_h = h;
            return true;
        }
        void* next = nullptr;
        if (!read_mem(cur, 0x00u, next)) break;
        cur = next;
    }
    return false;
}

// --- Live HookEngine Detour & Chain Callbacks ---

// ClientWorld::InitArea takes 10 Win64 arguments (rcx, rdx, r8, r9 + 6 stack args a4..a9),
// which exceeds HookEngine's generic 8-arg chain dispatcher. Use a typed raw inline detour
// so all 10 arguments and the 64-bit return value are forwarded verbatim to the trampoline.
using ClientWorldInitAreaFn = uint64_t(NM_CALL*)(
    uint64_t a0, uint64_t a1, uint64_t a2, uint64_t a3,
    uint64_t a4, uint64_t a5, uint64_t a6, uint64_t a7,
    uint64_t a8, uint64_t a9);

HookOriginal<ClientWorldInitAreaFn> g_orig_client_world_init_area;
thread_local bool                  t_in_init_area_hook = false;

uint64_t NM_CALL detour_client_world_init_area(
    uint64_t a0, uint64_t a1, uint64_t a2, uint64_t a3,
    uint64_t a4, uint64_t a5, uint64_t a6, uint64_t a7,
    uint64_t a8, uint64_t a9) {
    ActiveWork work;
    const auto orig = g_orig_client_world_init_area.load();
    const uint64_t ret = orig ? orig(a0, a1, a2, a3, a4, a5, a6, a7, a8, a9) : 0ull;

    if (work.admitted() && !t_in_init_area_hook) {
        struct ScopedInitAreaGuard {
            ScopedInitAreaGuard() noexcept { t_in_init_area_hook = true; }
            ~ScopedInitAreaGuard() noexcept { t_in_init_area_hook = false; }
        } guard;

        auto post_fn = [](void*) -> int64_t {
            g_area_enter_pending.store(true, std::memory_order_release);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(post_fn, nullptr, nullptr, &ex);
    }

    return ret;
}

void NM_CALL hook_area_loading_leave_post(nm_hook_context_t* /*ctx*/, void* /*ud*/) {
    g_area_enter_pending.store(false, std::memory_order_release);
    if (!g_has_area_cb.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p2_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p2_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return;

    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        nm_area_info_t info{};
    } c{bid, base, {}};
    c.info.struct_size = sizeof(c.info);

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(p->bid, p->base);
        (void)Phase2Services::read_area_info_from_structs(ig.client_world, ig.instance_client, p->info);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &c, nullptr, &ex) == NM_OK && c.info.in_game != 0) {
        fire_area_event_guarded(NM_AREA_EVT_ENTERED, &c.info);
    }
}

void NM_CALL hook_ingame_state_leave_pre_area(nm_hook_context_t* ctx, void* /*ud*/) {
    g_area_enter_pending.store(false, std::memory_order_release);
    if (!ctx || !g_has_area_cb.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p2_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p2_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return;

    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        void*          igs;
        nm_area_info_t info{};
    } c{bid, base, reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0])), {}};
    c.info.struct_size = sizeof(c.info);

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        void* world = nullptr;
        void* ic = nullptr;
        if (p->igs) {
            (void)read_mem(p->igs, off_or(p->bid, "frame.ingame_state.world", 0x218u), world);
        }
        if (world) {
            (void)read_mem(world, off_or(p->bid, "world.client_world.instance_client", 0x968u), ic);
        }
        (void)Phase2Services::read_area_info_from_structs(world, ic, p->info);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &c, nullptr, &ex) == NM_OK) {
        fire_area_event_guarded(NM_AREA_EVT_LEFT, &c.info);
    }
}

void NM_CALL hook_filter_notify_loaded_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_filter_reload_cb.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p2_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p2_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return;

    const int32_t ok = ((ctx->args[3] & 0xFFu) != 0u) ? 1 : 0;

    struct Ctx {
        nm_build_id_t          bid;
        uint64_t               base;
        nm_item_filter_state_t state{};
    } c{bid, base, {}};
    c.state.struct_size = sizeof(c.state);

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        populate_filter_state_unguarded(p->bid, p->base, p->state);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &c, nullptr, &ex);
    fire_filter_reloaded_guarded(ok, &c.state);
}

#endif // _WIN32

} // namespace

Phase2Services::~Phase2Services() = default;

void Phase2Services::install_live_hooks(
    nm_build_id_t  build_id,
    uint64_t       image_base,
    HookEngine&    hooks,
    GameAllocator& allocator) {
    build_id_ = build_id;
    image_base_ = image_base;
    allocator_ = &allocator;
    g_p2_build_id.store(build_id, std::memory_order_release);
    g_p2_image_base.store(image_base, std::memory_order_release);

#if defined(_WIN32)
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

    auto arm_inline_detour = [&](const char* sym_name, void* detour, void** orig_slot, void** out_tramp,
                                 nm_hook_handle_t* out_handle) -> bool {
        const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
        if (!sym || sym->rva == 0 || sym->status == NM_SYM_STATUS_UNVERIFIED) return false;
        const uint64_t addr = image_base + sym->rva;
        if (!ptr_readable_safe(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 24)) return false;

        nm_hook_handle_t handle = NM_HOOK_INVALID;
        // The detours read orig_slot; the engine stores the trampoline there before the hook goes live.
        const nm_status_t st = hooks.install_inline(addr, sym->expected_bytes_hex, detour, orig_slot, &handle,
                                                    nullptr, HookEngine::ContinuationLifetime::UntilUnload);
        void* tramp = std::atomic_ref<void*>(*orig_slot).load(std::memory_order_acquire);
        if (st == NM_OK && tramp != nullptr && handle != NM_HOOK_INVALID) {
            if (out_tramp) *out_tramp = tramp;
            if (out_handle) *out_handle = handle;
            return true;
        }
        logger_logf("WARN", "[PHASE2] Failed to arm inline detour '%s' at 0x%llX (st=%d)",
                    sym_name, static_cast<unsigned long long>(addr), static_cast<int>(st));
        return false;
    };

    auto arm_chain = [&](const char* sym_name, nm_hook_phase_t phase, nm_hook_chain_callback_t cb) -> bool {
        const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
        if (!sym || sym->rva == 0 || sym->status == NM_SYM_STATUS_UNVERIFIED) return false;
        const uint64_t addr = image_base + sym->rva;
        if (!ptr_readable_safe(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 24)) return false;

        nm_hook_handle_t handle = NM_HOOK_INVALID;
        const nm_status_t st = hooks.install_inline_chain(addr, sym->expected_bytes_hex, phase, 0, cb, nullptr, &handle);
        if (st == NM_OK && handle != NM_HOOK_INVALID) {
            installed_handles_.push_back(handle);
            return true;
        }
        logger_logf("WARN", "[PHASE2] Failed to arm chain hook '%s' at 0x%llX (st=%d)",
                    sym_name, static_cast<unsigned long long>(addr), static_cast<int>(st));
        return false;
    };

    const bool ok_init_area = arm_inline_detour(
        "world.client_world_init_area",
        reinterpret_cast<void*>(&detour_client_world_init_area),
        g_orig_client_world_init_area.slot(),
        &init_area_trampoline_,
        &init_area_hook_handle_);
    const bool ok_load_en   = arm_chain("frame.area_loading_enter",     NM_HOOK_PHASE_PRE,
        +[](nm_hook_context_t*, void*) { atlas_cluster_on_area_loading_enter(); });
    const bool ok_load_lv   = arm_chain("frame.area_loading_leave",     NM_HOOK_PHASE_POST, &hook_area_loading_leave_post);
    const bool ok_ig_leave  = arm_chain("frame.ingame_state_leave",     NM_HOOK_PHASE_PRE,  &hook_ingame_state_leave_pre_area);
    const bool ok_flt_load  = arm_chain("items.filter_notify_loaded",   NM_HOOK_PHASE_POST, &hook_filter_notify_loaded_post);

    logger_logf("INFO",
                "[PHASE2] Armed live hooks (init_area=%s area_load_en=%s area_load_leave=%s ig_leave=%s filter_loaded=%s)",
                ok_init_area ? "OK" : "SKIP",
                ok_load_en   ? "OK" : "SKIP",
                ok_load_lv   ? "OK" : "SKIP",
                ok_ig_leave  ? "OK" : "SKIP",
                ok_flt_load  ? "OK" : "SKIP");
#else
    (void)hooks;
#endif
}

bool Phase2Services::reset(HookEngine* hooks) {
    // Restore stock camera zoom override (-1.0f) if modified during this session.
    if (zoom_override_modified_) {
        (void)camera_set_zoom_override(-1.0f);
        zoom_override_modified_ = false;
    }

    bool ok = true;
    if (hooks) {
        if (init_area_hook_handle_ != NM_HOOK_INVALID) {
            const nm_status_t st = hooks->remove(init_area_hook_handle_);
            if (st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND) {
                init_area_hook_handle_ = NM_HOOK_INVALID;
            } else {
                ok = false;
            }
        }
        if (!hooks->remove_registered(installed_handles_)) ok = false;
    } else {
        init_area_hook_handle_ = NM_HOOK_INVALID;
        installed_handles_.clear();
    }
    if (!ok) return false;
    init_area_trampoline_ = nullptr;
    // A delayed raw call still needs its retained original after reset.
    build_id_ = NM_BUILD_UNKNOWN;
    image_base_ = 0;
    allocator_ = nullptr;
    g_p2_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_p2_image_base.store(0, std::memory_order_release);
    g_area_enter_pending.store(false, std::memory_order_release);

    {
        std::lock_guard<std::mutex> lock(g_p2_cb_mutex);
        g_area_cb = nullptr;
        g_area_ud = nullptr;
        g_filter_reload_cb = nullptr;
        g_filter_reload_ud = nullptr;
    }
    g_has_area_cb.store(false, std::memory_order_release);
    g_has_filter_reload_cb.store(false, std::memory_order_release);
    return true;
}

// --- World (0.4.0) ---

nm_status_t Phase2Services::world_get_local_player(nm_world_entity_snapshot_t* out_entity) const {
    if (!out_entity) return NM_ERR_INVALID_ARG;
    std::memset(out_entity, 0, sizeof(*out_entity));
    out_entity->struct_size = sizeof(*out_entity);
    out_entity->world_item.grid_x = -1;
    out_entity->world_item.grid_y = -1;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t               bid;
        uint64_t                    base;
        nm_world_entity_snapshot_t* out;
    } ctx{build_id_, image_base_, out_entity};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* lp = resolve_entity_by_id_unguarded(c->bid, ig.client_world, 0u);
        if (!lp) return -1;
        populate_entity_snapshot_unguarded(c->bid, c->base, lp, lp, false, *c->out);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_INITIALIZED;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_get_entity(uint32_t entity_id, nm_world_entity_snapshot_t* out_entity) const {
    if (!out_entity) return NM_ERR_INVALID_ARG;
    std::memset(out_entity, 0, sizeof(*out_entity));
    out_entity->struct_size = sizeof(*out_entity);
    out_entity->world_item.grid_x = -1;
    out_entity->world_item.grid_y = -1;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t               bid;
        uint64_t                    base;
        uint32_t                    id;
        nm_world_entity_snapshot_t* out;
    } ctx{build_id_, image_base_, entity_id, out_entity};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* lp = resolve_entity_by_id_unguarded(c->bid, ig.client_world, 0u);
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->id);
        if (!ent) return -2;
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            return -2;
        }
        populate_entity_snapshot_unguarded(c->bid, c->base, ent, lp, true, *c->out);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_SYMBOL_NOT_FOUND;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_list_entities(
    const nm_world_entity_query_t* query,
    nm_world_entity_snapshot_t*    out_buf,
    uint32_t                       capacity,
    uint32_t*                      out_count,
    uint32_t*                      out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    nm_world_entity_query_t q{};
    if (query) {
        q = *query;
        q.metadata_prefix[sizeof(q.metadata_prefix) - 1] = '\0';
    } else {
        q.struct_size = sizeof(q);
        q.include_world_item = 1;
    }

    struct Ctx {
        nm_build_id_t               bid;
        uint64_t                    base;
        nm_world_entity_query_t     q;
        nm_world_entity_snapshot_t* out_buf;
        uint32_t                    capacity;
        uint32_t                    count = 0;
        uint32_t                    total = 0;
    } ctx{build_id_, image_base_, q, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;

        void* lp = resolve_entity_by_id_unguarded(c->bid, ig.client_world, 0u);
        float ref_x = c->q.origin_x;
        float ref_y = c->q.origin_y;
        bool has_origin = (c->q.use_origin != 0);
        if (!has_origin && c->q.max_distance > 0.0f && lp) {
            void* lp_pos = nullptr;
            (void)read_mem(lp, off_or(c->bid, "world.entity.positioned", 0x98u), lp_pos);
            if (lp_pos) {
                (void)read_mem(lp_pos, off_or(c->bid, "components.positioned.world_x", 0x2B8u), ref_x);
                (void)read_mem(lp_pos, off_or(c->bid, "components.positioned.world_y", 0x2BCu), ref_y);
                has_origin = true;
            }
        }
        const float max_dist_sq = (c->q.max_distance > 0.0f) ? (c->q.max_distance * c->q.max_distance) : 0.0f;
        const size_t prefix_len = std::strlen(c->q.metadata_prefix);

        const size_t em_off     = off_or(c->bid, "world.client_world.entity_manager", 0xA18u);
        const auto* em          = static_cast<const uint8_t*>(ig.client_world) + em_off;
        const size_t awake_off  = off_or(c->bid, "world.entity_mgr.awake_map", 0x10u);
        const size_t asleep_off = off_or(c->bid, "world.entity_mgr.asleep_map", 0x20u);

        std::vector<void*> raw_entities;
        raw_entities.reserve(256u);
        void* awake_head = nullptr;
        if (read_mem(em, awake_off, awake_head) && awake_head) {
            (void)Phase2Services::traverse_rb_tree_entities(awake_head, raw_entities);
        }
        void* asleep_head = nullptr;
        if (read_mem(em, asleep_off, asleep_head) && asleep_head) {
            (void)Phase2Services::traverse_rb_tree_entities(asleep_head, raw_entities);
        }

        const size_t flags_off = off_or(c->bid, "world.entity.flags", 0x8Cu);
        std::unordered_set<void*> seen;
        seen.reserve(raw_entities.size());

        const uint32_t limit = (c->q.max_results > 0u && c->q.max_results < c->capacity)
                                   ? c->q.max_results
                                   : c->capacity;

        for (void* ent : raw_entities) {
            if (!ent || !seen.insert(ent).second) continue;
            uint8_t flags = 0;
            if (read_mem(ent, flags_off, flags) && (flags & 0x03u) != 0u) continue;

            nm_world_entity_snapshot_t snap{};
            populate_entity_snapshot_unguarded(
                c->bid, c->base, ent, lp, c->q.include_world_item != 0, snap);

            if ((snap.kind_flags & c->q.required_kinds) != c->q.required_kinds) continue;
            if ((snap.kind_flags & c->q.excluded_kinds) != 0u) continue;
            if (c->q.filter_visible_only != 0 &&
                (snap.kind_flags & NM_ENTITY_KIND_WORLD_ITEM) != 0u &&
                snap.filter_visible == 0) {
                continue;
            }
            if (prefix_len > 0 && std::strncmp(snap.metadata_path, c->q.metadata_prefix, prefix_len) != 0) {
                continue;
            }
            if (max_dist_sq > 0.0f && has_origin) {
                const float dx = snap.world_x - ref_x;
                const float dy = snap.world_y - ref_y;
                if ((dx * dx + dy * dy) > max_dist_sq) continue;
            }

            ++c->total;
            if (c->out_buf && c->count < limit) {
                c->out_buf[c->count++] = snap;
            }
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return NM_ERR_NOT_INITIALIZED;
    *out_count = ctx.count;
    *out_total = ctx.total;
    return NM_OK;
#else
    (void)query;
    (void)out_buf;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_create_client_object(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    uint64_t*   out_handle) {
    if (!metadata_utf8 || metadata_utf8[0] == '\0' || !out_handle) return NM_ERR_INVALID_ARG;
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z)) return NM_ERR_INVALID_ARG;
    *out_handle = 0;

    std::string canonical_key;
    std::string ot_file_path;
    if (!canonicalize_object_type_path(metadata_utf8, canonical_key, ot_file_path)) {
        return NM_ERR_INVALID_ARG;
    }

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || build_id_ == NM_BUILD_UNKNOWN || image_base_ == 0 || !allocator_) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    const std::wstring meta_w = utf8_to_wide_p2(canonical_key.c_str());
    const std::wstring ot_file_w = utf8_to_wide_p2(ot_file_path.c_str());
    if (meta_w.empty() || ot_file_w.empty()) return NM_ERR_INVALID_ARG;

    // Pre-check virtual FileOverlay outside invoke_guarded (avoids C++ mutex inside VEH/SEH frame).
    const bool in_overlay = (nm_has_file_overlay(ot_file_path.c_str(), nullptr) == NM_OK);

    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        const wchar_t* meta_ptr;
        uint64_t       meta_len;
        const wchar_t* ot_file_ptr;
        uint64_t       ot_file_len;
        bool           in_overlay;
        float          x;
        float          y;
        float          z;
        void*          created = nullptr;
        nm_status_t    status = NM_ERR_GAME_EXCEPTION;
    } ctx{
        build_id_, image_base_,
        meta_w.c_str(), static_cast<uint64_t>(meta_w.size()),
        ot_file_w.c_str(), static_cast<uint64_t>(ot_file_w.size()),
        in_overlay,
        x, y, z, nullptr, NM_ERR_GAME_EXCEPTION,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) {
            c->status = NM_ERR_NOT_INITIALIZED;
            return -1;
        }

        const uint64_t fn_rm_inst   = sym_addr(c->bid, c->base, "world.resource_mgr_instance");
        const uint64_t fn_rm_get    = sym_addr(c->bid, c->base, "world.resource_mgr_get_ot");
        const uint64_t fn_ctor      = sym_addr(c->bid, c->base, "world.create_client_object");
        const uint64_t fn_alloc     = sym_addr(c->bid, c->base, "allocator.alloc");
        const uint64_t fn_free      = sym_addr(c->bid, c->base, "allocator.free");
        const uint64_t fn_fs_holder = sym_addr(c->bid, c->base, "files.filesystem_holder_get");
        const uint64_t fn_fs_exists = sym_addr(c->bid, c->base, "files.exists_query");
        if (fn_rm_inst == 0 || fn_rm_get == 0 || fn_ctor == 0 || fn_alloc == 0) {
            c->status = NM_ERR_SYMBOL_NOT_FOUND;
            return -2;
        }

        // Verify "<canonical>.ot" exists BEFORE touching ResourceManager::GetObjectType so a missing
        // metadata file never allocates an empty 0-component ObjectTypeSlot or poisons EntityManager.
        if (!c->in_overlay) {
            if (fn_fs_holder == 0 || fn_fs_exists == 0) {
                c->status = NM_ERR_SYMBOL_NOT_FOUND;
                return -2;
            }
            using HolderGetFn = void*(NM_CALL*)();
            void* holder = reinterpret_cast<HolderGetFn>(static_cast<uintptr_t>(fn_fs_holder))();
            void* fs = nullptr;
            if (!holder || !read_mem(holder, 0x08u, fs) || !fs) {
                c->status = NM_ERR_NOT_INITIALIZED;
                return -1;
            }
            WStringView ot_wsv{c->ot_file_ptr, c->ot_file_len};
            using FsExistsFn = uint8_t(NM_CALL*)(void*, const WStringView*);
            const uint8_t exists = reinterpret_cast<FsExistsFn>(static_cast<uintptr_t>(fn_fs_exists))(fs, &ot_wsv);
            if (exists == 0u) {
                c->status = NM_ERR_NOT_FOUND;
                return -3;
            }
        }

        using RmInstFn = void*(NM_CALL*)();
        void* rm = reinterpret_cast<RmInstFn>(static_cast<uintptr_t>(fn_rm_inst))();
        if (!rm) {
            c->status = NM_ERR_NOT_INITIALIZED;
            return -1;
        }

        WStringView wsv{c->meta_ptr, c->meta_len};
        using RmGetOtFn = void*(NM_CALL*)(void*, const WStringView*, const WStringView*);
        void* ot_slot = reinterpret_cast<RmGetOtFn>(static_cast<uintptr_t>(fn_rm_get))(rm, &wsv, &wsv);
        if (!ot_slot) {
            c->status = NM_ERR_NOT_FOUND;
            return -3;
        }
        if (!Phase2Services::validate_object_type_slot(ot_slot)) {
            c->status = NM_ERR_INVALID_ARG;
            return -6;
        }

        // ClientEntity's scalar deleting dtor (vtable[0] = 0x141558a50) calls operator delete(ent, 0x248)
        // -> allocator.free (0x142c8ca30, mimalloc mi_free) directly on the entity pointer with NO -16 header.
        // Allocate directly via allocator.alloc(0x248, 16) so mem is the true mimalloc slab block base.
        auto raw_alloc = reinterpret_cast<GameAllocator::RawAllocFn>(static_cast<uintptr_t>(fn_alloc));
        void* mem = raw_alloc(0x248u, 16u);
        if (!mem) {
            c->status = NM_ERR_ALLOC_FAILED;
            return -4;
        }
        std::memset(mem, 0, 0x248u);

        void* slot_handle = ot_slot;
        using CreateObjFn = void*(NM_CALL*)(void*, void**, void*, uint32_t, uint8_t);
        void* ent = reinterpret_cast<CreateObjFn>(static_cast<uintptr_t>(fn_ctor))(
            mem, &slot_handle, ig.client_world, 0u, 1u);
        if (!ent) {
            if (fn_free != 0) {
                auto raw_free = reinterpret_cast<GameAllocator::RawFreeFn>(static_cast<uintptr_t>(fn_free));
                raw_free(mem);
            }
            c->status = NM_ERR_GAME_EXCEPTION;
            return -5;
        }

        void* pos = nullptr;
        (void)read_mem(ent, off_or(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) {
            pos = call_get_component_unguarded(c->bid, c->base, "components.get_positioned", ent);
        }
        if (pos && ptr_readable_safe(pos, 0x2C0u)) {
            constexpr float kGridScale = 250.0f / 23.0f;
            const int32_t gx = static_cast<int32_t>(std::lround(c->x / kGridScale));
            const int32_t gy = static_cast<int32_t>(std::lround(c->y / kGridScale));
            std::memcpy(static_cast<uint8_t*>(pos) + off_or(c->bid, "components.positioned.grid_x", 0x294u), &gx, sizeof(gx));
            std::memcpy(static_cast<uint8_t*>(pos) + off_or(c->bid, "components.positioned.grid_y", 0x298u), &gy, sizeof(gy));
            std::memcpy(static_cast<uint8_t*>(pos) + off_or(c->bid, "components.positioned.world_x", 0x2B8u), &c->x, sizeof(c->x));
            std::memcpy(static_cast<uint8_t*>(pos) + off_or(c->bid, "components.positioned.world_y", 0x2BCu), &c->y, sizeof(c->y));
            std::memcpy(static_cast<uint8_t*>(pos) + off_or(c->bid, "components.positioned.world_z", 0x2B4u), &c->z, sizeof(c->z));
        }

        c->created = ent;
        c->status = NM_OK;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return ctx.status;
    if (!ctx.created) return NM_ERR_GAME_EXCEPTION;
    *out_handle = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(ctx.created));
    return NM_OK;
#else
    (void)x;
    (void)y;
    (void)z;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_remove_client_object(uint64_t handle) {
    if (handle == 0) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ent;
    } ctx{build_id_, image_base_, reinterpret_cast<void*>(static_cast<uintptr_t>(handle))};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_safe(c->ent, 0x90u)) return -1;
        const uint64_t fn_rm = sym_addr(c->bid, c->base, "world.entity_mark_for_removal");
        if (fn_rm == 0) return -2;
        using MarkRmFn = void(NM_CALL*)(void*);
        reinterpret_cast<MarkRmFn>(static_cast<uintptr_t>(fn_rm))(c->ent);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_SYMBOL_NOT_FOUND;
    return (rc == 0) ? NM_OK : NM_ERR_INVALID_ARG;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// --- World Extended Queries (ABI 0.7.0) ---

nm_status_t Phase2Services::world_get_player_allocation_key(
    uint32_t  entity_id,
    uint32_t* out_key) const {
    if (!out_key) return NM_ERR_INVALID_ARG;
    *out_key = 0u;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        uint32_t      key = 0u;
    } ctx{build_id_, image_base_, entity_id, 0u};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            return -2;
        }
        void* player = call_get_component_unguarded(c->bid, c->base, "components.get_player", ent);
        if (!player) return -2;
        const size_t key_off = off_or(c->bid, "components.player.allocation_key", 0x188u);
        if (!read_mem(player, key_off, c->key)) return -3;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    *out_key = ctx.key;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_get_world_item_allocation(
    uint32_t                    entity_id,
    nm_world_item_allocation_t* out_alloc) const {
    if (!out_alloc) return NM_ERR_INVALID_ARG;
    std::memset(out_alloc, 0, sizeof(*out_alloc));

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t               bid;
        uint64_t                    base;
        uint32_t                    entity_id;
        nm_world_item_allocation_t* out;
    } ctx{build_id_, image_base_, entity_id, out_alloc};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            return -2;
        }
        void* wi = call_get_component_unguarded(c->bid, c->base, "components.get_world_item", ent);
        if (!wi) return -2;

        uint32_t resolved_id = c->entity_id;
        (void)read_mem(ent, off_or(c->bid, "world.entity.id", 0x88u), resolved_id);

        uint32_t local_key = 0u;
        if (void* lp = resolve_entity_by_id_unguarded(c->bid, ig.client_world, 0u)) {
            if (void* lp_player = call_get_component_unguarded(c->bid, c->base, "components.get_player", lp)) {
                (void)read_mem(lp_player, off_or(c->bid, "components.player.allocation_key", 0x188u), local_key);
            }
        }

        const uint32_t now_tick_ms = static_cast<uint32_t>(GetTickCount());
        if (!Phase2Services::read_world_item_allocation_from_structs(
                wi, resolved_id, local_key, now_tick_ms, *c->out)) {
            return -3;
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_get_entity_life_pools(
    uint32_t         entity_id,
    nm_life_pools_t* out_pools) const {
    if (!out_pools) return NM_ERR_INVALID_ARG;
    std::memset(out_pools, 0, sizeof(*out_pools));

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t    bid;
        uint64_t         base;
        uint32_t         entity_id;
        nm_life_pools_t* out;
    } ctx{build_id_, image_base_, entity_id, out_pools};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            return -2;
        }
        void* life = call_get_component_unguarded(c->bid, c->base, "components.get_life", ent);
        if (!life) return -2;

        uint32_t resolved_id = c->entity_id;
        (void)read_mem(ent, off_or(c->bid, "world.entity.id", 0x88u), resolved_id);

        if (!Phase2Services::read_life_pools_from_struct(life, resolved_id, *c->out)) {
            return -3;
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_has_player_quest_flag(
    uint32_t entity_id,
    uint32_t flag_id,
    int32_t  is_league_flag,
    int32_t* out_has_flag) const {
    if (!out_has_flag) return NM_ERR_INVALID_ARG;
    *out_has_flag = 0;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        uint32_t      flag_id;
        int32_t       is_league_flag;
        int32_t       has_flag = 0;
        nm_status_t   status = NM_OK;
    } ctx{build_id_, image_base_, entity_id, flag_id, is_league_flag, 0, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) {
            c->status = NM_ERR_NOT_INITIALIZED;
            return -1;
        }
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        void* player = call_get_component_unguarded(c->bid, c->base, "components.get_player", ent);
        if (!player) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        const size_t vec_off = (c->is_league_flag != 0)
                                   ? off_or(c->bid, "components.player.league_quest_flags", 0x1D0u)
                                   : off_or(c->bid, "components.player.quest_flags", 0x1B8u);
        c->status = Phase2Services::read_player_quest_flag_from_vector(
            player, vec_off, c->flag_id, &c->has_flag);
        return (c->status == NM_OK) ? 0 : -3;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return ctx.status;
    *out_has_flag = ctx.has_flag;
    return NM_OK;
#else
    (void)entity_id;
    (void)flag_id;
    (void)is_league_flag;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::world_list_player_quest_flags(
    uint32_t  entity_id,
    int32_t   is_league_flag,
    uint32_t* out_flag_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0u;
    *out_total = 0u;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        int32_t       is_league_flag;
        uint32_t*     out_flag_ids;
        uint32_t      capacity;
        uint32_t      count = 0u;
        uint32_t      total = 0u;
        nm_status_t   status = NM_OK;
    } ctx{build_id_, image_base_, entity_id, is_league_flag, out_flag_ids, capacity, 0u, 0u, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) {
            c->status = NM_ERR_NOT_INITIALIZED;
            return -1;
        }
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        uint8_t flags = 0;
        if (read_mem(ent, off_or(c->bid, "world.entity.flags", 0x8Cu), flags) && (flags & 0x03u) != 0u) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        void* player = call_get_component_unguarded(c->bid, c->base, "components.get_player", ent);
        if (!player) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        const size_t vec_off = (c->is_league_flag != 0)
                                   ? off_or(c->bid, "components.player.league_quest_flags", 0x1D0u)
                                   : off_or(c->bid, "components.player.quest_flags", 0x1B8u);
        c->status = Phase2Services::list_player_quest_flags_from_vector(
            player, vec_off, c->out_flag_ids, c->capacity, &c->count, &c->total);
        return (c->status == NM_OK) ? 0 : -3;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return ctx.status;
    *out_count = ctx.count;
    *out_total = ctx.total;
    return NM_OK;
#else
    (void)entity_id;
    (void)is_league_flag;
    (void)out_flag_ids;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// --- Stats (0.4.0) ---

nm_status_t Phase2Services::stats_read_entity(uint32_t entity_id, int32_t stat_id, int32_t* out_value) const {
    if (!out_value) return NM_ERR_INVALID_ARG;
    *out_value = 0;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        int32_t       stat_id;
        int32_t       value = 0;
    } ctx{build_id_, image_base_, entity_id, stat_id, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        void* stats = call_get_component_unguarded(c->bid, c->base, "components.get_stats", ent);
        if (!stats) return -2;
        const uint64_t fn_read = sym_addr(c->bid, c->base, "stats.read");
        if (fn_read == 0) return -3;
        using ReadStatFn = int32_t(NM_CALL*)(void*, uint32_t);
        c->value = reinterpret_cast<ReadStatFn>(static_cast<uintptr_t>(fn_read))(
            stats, static_cast<uint32_t>(c->stat_id));
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || rc == -3) return NM_ERR_SYMBOL_NOT_FOUND;
    *out_value = ctx.value;
    return NM_OK;
#else
    (void)entity_id;
    (void)stat_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::stats_set_local_entity(uint32_t entity_id, int32_t stat_id, int32_t value) const {
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        int32_t       stat_id;
        int32_t       value;
    } ctx{build_id_, image_base_, entity_id, stat_id, value};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        void* stats = call_get_component_unguarded(c->bid, c->base, "components.get_stats", ent);
        if (!stats) return -2;
        const uint64_t fn_set = sym_addr(c->bid, c->base, "stats.set_local");
        if (fn_set == 0) return -3;
        using SetStatFn = void(NM_CALL*)(void*, uint32_t, int32_t);
        reinterpret_cast<SetStatFn>(static_cast<uintptr_t>(fn_set))(
            stats, static_cast<uint32_t>(c->stat_id), c->value);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || rc == -3) return NM_ERR_SYMBOL_NOT_FOUND;
    return NM_OK;
#else
    (void)entity_id;
    (void)stat_id;
    (void)value;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::stats_list_entity(
    uint32_t         entity_id,
    nm_stat_entry_t* out_buf,
    uint32_t         capacity,
    uint32_t*        out_count,
    uint32_t*        out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t    bid;
        uint64_t         base;
        uint32_t         entity_id;
        nm_stat_entry_t* out_buf;
        uint32_t         capacity;
        uint32_t         count = 0;
        uint32_t         total = 0;
    } ctx{build_id_, image_base_, entity_id, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        void* stats = call_get_component_unguarded(c->bid, c->base, "components.get_stats", ent);
        if (!stats) return -2;
        const size_t begin_off = off_or(c->bid, "stats.comp.entries_begin", 0xF0u);
        const size_t end_off   = off_or(c->bid, "stats.comp.entries_end", 0xF8u);
        const nm_status_t st = Phase2Services::read_stats_vector(
            stats, begin_off, end_off, c->out_buf, c->capacity, &c->count, &c->total);
        return (st == NM_OK) ? 0 : -3;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_SYMBOL_NOT_FOUND;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    *out_count = ctx.count;
    *out_total = ctx.total;
    return NM_OK;
#else
    (void)entity_id;
    (void)out_buf;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// --- Area Lifecycle (0.4.0) ---

nm_status_t Phase2Services::lifecycle_get_area_info(nm_area_info_t* out_info) const {
    if (!out_info) return NM_ERR_INVALID_ARG;
    std::memset(out_info, 0, sizeof(*out_info));
    out_info->struct_size = sizeof(*out_info);

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t   bid;
        uint64_t        base;
        nm_area_info_t* out;
    } ctx{build_id_, image_base_, out_info};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        (void)Phase2Services::read_area_info_from_structs(ig.client_world, ig.instance_client, *c->out);
        return 0;
    };

    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, nullptr, &ex);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::lifecycle_set_area_callback(nm_area_event_callback_t cb, void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p2_cb_mutex);
        g_area_cb = cb;
        g_area_ud = cb ? user_data : nullptr;
    }
    g_has_area_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

// --- Item Filter (0.4.0) ---

nm_status_t Phase2Services::filter_get_state(nm_item_filter_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t           bid;
        uint64_t                base;
        nm_item_filter_state_t* out;
    } ctx{build_id_, image_base_, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        populate_filter_state_unguarded(c->bid, c->base, *c->out);
        return 0;
    };
    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, nullptr, &ex);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::filter_reload() const {
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
    } ctx{build_id_, image_base_};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* opt = resolve_options_singleton_unguarded(c->bid, c->base);
        if (!opt || !ptr_readable_safe(opt, 0x560u)) return -1;
        auto* bytes = static_cast<uint8_t*>(opt);
        bytes[off_or(c->bid, "items.options.reload_show_msg", 0x543u)] = 0u;
        bytes[off_or(c->bid, "items.options.reload_pending", 0x542u)] = 1u;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_INITIALIZED;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::filter_get_world_item_result(
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result) const {
    if (!out_result) return NM_ERR_INVALID_ARG;
    std::memset(out_result, 0, sizeof(*out_result));
    out_result->struct_size = sizeof(*out_result);
    out_result->alert_sound_id = -1;
    out_result->minimap_icon_shape = -1;
    out_result->minimap_icon_color = -1;
    out_result->minimap_icon_size = -1;
    out_result->beam_color = -1;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t            bid;
        uint64_t                 base;
        uint32_t                 entity_id;
        nm_item_filter_result_t* out;
    } ctx{build_id_, image_base_, entity_id, out_result};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;
        void* wi = call_get_component_unguarded(c->bid, c->base, "components.get_world_item", ent);
        if (!wi || !ptr_readable_safe(wi, 0xB8u)) return -2;

        uint8_t style_valid = 0;
        (void)read_mem(wi, off_or(c->bid, "items.world_item.filter_style_valid", 0xB0u), style_valid);
        if (style_valid == 0) {
            const uint64_t fn_eval = sym_addr(c->bid, c->base, "items.world_item_eval_filter");
            if (fn_eval != 0) {
                using EvalFn = const void*(NM_CALL*)(void*);
                (void)reinterpret_cast<EvalFn>(static_cast<uintptr_t>(fn_eval))(wi);
                (void)read_mem(wi, off_or(c->bid, "items.world_item.filter_style_valid", 0xB0u), style_valid);
            }
        }

        int32_t vis_override = -1;
        const uint64_t fn_vis = sym_addr(c->bid, c->base, "items.world_item_is_visible");
        if (fn_vis != 0) {
            using IsVisFn = uint8_t(NM_CALL*)(void*);
            vis_override = reinterpret_cast<IsVisFn>(static_cast<uintptr_t>(fn_vis))(wi) ? 1 : 0;
        }

        if (style_valid != 0) {
            const void* style_ptr = static_cast<const uint8_t*>(wi) + off_or(c->bid, "items.world_item.filter_style", 0x70u);
            (void)Phase2Services::extract_item_filter_style(style_ptr, vis_override, *c->out);
        } else {
            c->out->evaluated = 0;
            c->out->is_visible = (vis_override == 0) ? 0u : 1u;
        }

        float lx = 0.0f, ly = 0.0f, lw = 0.0f, lh = 0.0f;
        if (find_ground_label_rect_unguarded(c->bid, c->base, ig.ingame_ui, ent, lx, ly, lw, lh)) {
            c->out->has_label_rect = 1u;
            c->out->label_x = lx;
            c->out->label_y = ly;
            c->out->label_w = lw;
            c->out->label_h = lh;
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_SYMBOL_NOT_FOUND;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::filter_evaluate_entity(
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result) const {
    if (!out_result) return NM_ERR_INVALID_ARG;
    std::memset(out_result, 0, sizeof(*out_result));
    out_result->struct_size = sizeof(*out_result);
    out_result->alert_sound_id = -1;
    out_result->minimap_icon_shape = -1;
    out_result->minimap_icon_color = -1;
    out_result->minimap_icon_size = -1;
    out_result->beam_color = -1;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t            bid;
        uint64_t                 base;
        uint32_t                 entity_id;
        nm_item_filter_result_t* out;
    } ctx{build_id_, image_base_, entity_id, out_result};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.client_world) return -1;
        void* ent = resolve_entity_by_id_unguarded(c->bid, ig.client_world, c->entity_id);
        if (!ent) return -2;

        void* item_entity = ent;
        if (void* wi = call_get_component_unguarded(c->bid, c->base, "components.get_world_item", ent)) {
            void* inner = nullptr;
            if (read_mem(wi, off_or(c->bid, "items.world_item.item_entity", 0x28u), inner) && inner) {
                item_entity = inner;
            }
        }

        void* opt = resolve_options_singleton_unguarded(c->bid, c->base);
        if (!opt || !ptr_readable_safe(opt, 0x560u)) return -1;

        uint32_t filter_kind = 0;
        void* filter_ptr = nullptr;
        void* ctrl_ptr = nullptr;
        uint8_t filter_valid = 0;
        (void)read_mem(opt, off_or(c->bid, "items.options.filter_kind", 0x510u), filter_kind);
        (void)read_mem(opt, off_or(c->bid, "items.options.active_filter_ptr", 0x518u), filter_ptr);
        (void)read_mem(opt, off_or(c->bid, "items.options.active_filter_ctrl", 0x520u), ctrl_ptr);
        (void)read_mem(opt, off_or(c->bid, "items.options.filter_valid", 0x545u), filter_valid);
        if (filter_valid == 0 || filter_kind == 0 || !filter_ptr) {
            c->out->evaluated = 0;
            c->out->is_visible = 1;
            return 0;
        }

        const uint64_t fn_match = sym_addr(c->bid, c->base, "items.filter_match");
        const uint64_t fn_dtor  = sym_addr(c->bid, c->base, "items.filter_style_dtor_custom_sounds");
        if (fn_match == 0) return -3;

        // Retain local shared_ptr strong ref on the game thread while evaluating.
        volatile LONG* strong_ref = nullptr;
        if (ctrl_ptr && ptr_readable_safe(ctrl_ptr, 0x10u)) {
            strong_ref = reinterpret_cast<volatile LONG*>(static_cast<uint8_t*>(ctrl_ptr) + 0x08u);
            InterlockedIncrement(strong_ref);
        }

        RawItemFilterStyle local_style{};
        using MatchFn = void*(NM_CALL*)(const void*, void*, void*);
        reinterpret_cast<MatchFn>(static_cast<uintptr_t>(fn_match))(filter_ptr, &local_style, item_entity);

        (void)Phase2Services::extract_item_filter_style(&local_style, -1, *c->out);

        // Destroy custom_sounds vector at local_style+0x28 via game allocator dtor (zero leaks!).
        if (fn_dtor != 0) {
            using VecDtorFn = void(NM_CALL*)(void*);
            reinterpret_cast<VecDtorFn>(static_cast<uintptr_t>(fn_dtor))(local_style.bytes + 0x28u);
        }

        if (strong_ref) {
            InterlockedDecrement(strong_ref);
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || rc == -3) return NM_ERR_SYMBOL_NOT_FOUND;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::filter_set_reload_callback(nm_filter_reload_callback_t cb, void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p2_cb_mutex);
        g_filter_reload_cb = cb;
        g_filter_reload_ud = cb ? user_data : nullptr;
    }
    g_has_filter_reload_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

// --- Camera (0.4.0) ---

nm_status_t Phase2Services::camera_get_state(nm_camera_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);
    out_state->zoom_override = -1.0f;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct Ctx {
        nm_build_id_t      bid;
        uint64_t           base;
        nm_camera_state_t* out;
    } ctx{build_id_, image_base_, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.camera_ctrl || !ptr_readable_safe(ig.camera_ctrl, 0x4C0u)) return 0;

        const uint8_t* ctrl = static_cast<const uint8_t*>(ig.camera_ctrl);
        const uint8_t* cam  = ctrl + off_or(c->bid, "world.camera_ctrl.camera", 0xA8u);
        if (!ptr_readable_safe(cam, 0x3D0u)) return 0;

        float eye[3] = {};
        float look[3] = {};
        (void)read_mem(cam, off_or(c->bid, "world.camera.eye_pos", 0x378u), eye);
        (void)read_mem(cam, off_or(c->bid, "world.camera.look_at", 0x384u), look);
        c->out->pos_x = eye[0];
        c->out->pos_y = eye[1];
        c->out->pos_z = eye[2];
        c->out->target_x = look[0];
        c->out->target_y = look[1];
        c->out->target_z = look[2];

        (void)read_mem(ctrl, off_or(c->bid, "world.camera_ctrl.zoom_current", 0x4A8u), c->out->zoom);
        (void)read_mem(ctrl, off_or(c->bid, "world.camera_ctrl.zoom_override", 0x4ACu), c->out->zoom_override);
        (void)read_mem(ctrl, off_or(c->bid, "world.camera_ctrl.zoom_target", 0x4B0u), c->out->zoom_target);

        float tan_hfov = 0.41421357f;
        float fov_scale = 0.5f;
        (void)read_mem(cam, off_or(c->bid, "world.camera.tan_half_fov", 0x268u), tan_hfov);
        (void)read_mem(cam, off_or(c->bid, "world.camera.fov_scale", 0x26Cu), fov_scale);
        c->out->fov = Phase2Services::compute_vertical_fov(tan_hfov, fov_scale);

        (void)read_mem(cam, off_or(c->bid, "world.camera.viewport_w", 0x270u), c->out->viewport_w);
        (void)read_mem(cam, off_or(c->bid, "world.camera.viewport_h", 0x274u), c->out->viewport_h);
        if (c->out->viewport_w == 0 || c->out->viewport_h == 0) {
            (void)read_mem(ctrl, off_or(c->bid, "world.camera_ctrl.viewport_w", 0x498u), c->out->viewport_w);
            (void)read_mem(ctrl, off_or(c->bid, "world.camera_ctrl.viewport_h", 0x49Cu), c->out->viewport_h);
        }

        (void)read_mem(cam, off_or(c->bid, "world.camera.view_proj", 0x100u), c->out->view_proj);
        c->out->valid = (c->out->viewport_w > 0 && c->out->viewport_h > 0) ? 1u : 0u;
        return 0;
    };

    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, nullptr, &ex);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::camera_world_to_screen(
    float    wx,
    float    wy,
    float    wz,
    float*   out_sx,
    float*   out_sy,
    int32_t* out_in_front) const {
    if (!out_sx || !out_sy || !out_in_front) return NM_ERR_INVALID_ARG;
    *out_sx = 0.0f;
    *out_sy = 0.0f;
    *out_in_front = 0;

#if defined(_WIN32)
    nm_camera_state_t cam{};
    const nm_status_t st = camera_get_state(&cam);
    if (st != NM_OK) return st;
    if (cam.valid == 0) return NM_ERR_NOT_INITIALIZED;

    float off_x = 0.0f;
    float off_y = 0.0f;
    const uint64_t vp_off_addr = sym_addr(build_id_, image_base_, "ui.viewport_offset_x");
    if (vp_off_addr != 0) {
        // ui.viewport_offset_x (0x1445998f0) and +4 (offset_y) are int32_t pixel offsets (cvtsi2ss at 0x140ca61be).
        const void* p = reinterpret_cast<const void*>(static_cast<uintptr_t>(vp_off_addr));
        int32_t ix = 0;
        int32_t iy = 0;
        if (read_mem(p, 0x0u, ix)) off_x = static_cast<float>(ix);
        if (read_mem(p, 0x4u, iy)) off_y = static_cast<float>(iy);
    }

    (void)project_world_to_screen(
        cam.view_proj, cam.viewport_w, cam.viewport_h, off_x, off_y, wx, wy, wz, out_sx, out_sy, out_in_front);
    return NM_OK;
#else
    (void)wx;
    (void)wy;
    (void)wz;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase2Services::camera_set_zoom_override(float zoom_override) {
    if (std::isnan(zoom_override) || std::isinf(zoom_override)) return NM_ERR_INVALID_ARG;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    const float value_to_write = (zoom_override < 0.0f)
                                     ? -1.0f
                                     : std::clamp(zoom_override, 0.05f, 3.0f);

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        float         val;
    } ctx{build_id_, image_base_, value_to_write};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LiveInGamePointers ig = resolve_ingame_pointers_unguarded(c->bid, c->base);
        if (!ig.camera_ctrl || !ptr_readable_safe(ig.camera_ctrl, 0x4C0u)) return -1;
        auto* dst = static_cast<uint8_t*>(ig.camera_ctrl) + off_or(c->bid, "world.camera_ctrl.zoom_override", 0x4ACu);
        std::memcpy(dst, &c->val, sizeof(c->val));
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return NM_ERR_NOT_INITIALIZED;
    zoom_override_modified_ = (value_to_write >= 0.0f);
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// --- Deterministic Dispatch Helpers ---

void Phase2Services::dispatch_area_event(int32_t event_kind, const nm_area_info_t* area_info) {
    fire_area_event_guarded(event_kind, area_info);
}

void Phase2Services::dispatch_filter_reloaded(int32_t succeeded, const nm_item_filter_state_t* filter_state) {
    fire_filter_reloaded_guarded(succeeded, filter_state);
}

// --- Pure Layout & Math Helpers (cross-platform deterministic unit testing) ---

size_t Phase2Services::traverse_rb_tree_entities(
    const void*         map_head_ptr,
    std::vector<void*>& out_entities,
    size_t              max_nodes) noexcept {
    if (!map_head_ptr) return 0;
    const void* root = nullptr;
    if (!read_mem(map_head_ptr, 0x08u, root) || !root || root == map_head_ptr) return 0;

    std::vector<const void*> stack;
    stack.reserve(64u);
    stack.push_back(root);

    size_t visited = 0;
    while (!stack.empty() && visited < max_nodes) {
        const void* node = stack.back();
        stack.pop_back();
        if (!node || node == map_head_ptr) continue;

        uint8_t is_nil = 1;
        if (!read_mem(node, 0x19u, is_nil) || is_nil != 0) continue;

        ++visited;
        void* entity_ptr = nullptr;
        if (read_mem(node, 0x28u, entity_ptr) && entity_ptr) {
            out_entities.push_back(entity_ptr);
        }

        const void* left = nullptr;
        const void* right = nullptr;
        if (read_mem(node, 0x10u, right) && right && right != map_head_ptr) {
            stack.push_back(right);
        }
        if (read_mem(node, 0x00u, left) && left && left != map_head_ptr) {
            stack.push_back(left);
        }
    }
    return visited;
}

void* Phase2Services::find_entity_in_rb_tree(const void* map_head_ptr, uint32_t entity_id) noexcept {
    if (!map_head_ptr) return nullptr;
    const void* node = nullptr;
    if (!read_mem(map_head_ptr, 0x08u, node) || !node) return nullptr;

    for (int step = 0; step < 64 && node && node != map_head_ptr; ++step) {
        uint8_t is_nil = 1;
        if (!read_mem(node, 0x19u, is_nil) || is_nil != 0) break;

        uint32_t key = 0;
        if (!read_mem(node, 0x20u, key)) break;
        if (entity_id == key) {
            void* ent = nullptr;
            return read_mem(node, 0x28u, ent) ? ent : nullptr;
        }
        const void* next = nullptr;
        if (!read_mem(node, (entity_id < key) ? 0x00u : 0x10u, next)) break;
        node = next;
    }
    return nullptr;
}

nm_status_t Phase2Services::read_stats_vector(
    const void*      stats_comp,
    size_t           begin_offset,
    size_t           end_offset,
    nm_stat_entry_t* out_buf,
    uint32_t         capacity,
    uint32_t*        out_count,
    uint32_t*        out_total) noexcept {
    if (!stats_comp || !out_count || !out_total) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;

    const uint8_t* vec_begin = nullptr;
    const uint8_t* vec_end = nullptr;
    if (!read_mem(stats_comp, begin_offset, vec_begin) || !read_mem(stats_comp, end_offset, vec_end)) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (!vec_begin || !vec_end || vec_end < vec_begin) {
        return NM_OK;
    }

    const size_t byte_len = static_cast<size_t>(vec_end - vec_begin);
    if ((byte_len % sizeof(nm_stat_entry_t)) != 0u) return NM_ERR_GAME_EXCEPTION;
    const size_t total = byte_len / sizeof(nm_stat_entry_t);
    if (total > 65536u) return NM_ERR_GAME_EXCEPTION;
    if (total > 0 && !ptr_readable_safe(vec_begin, byte_len)) return NM_ERR_GAME_EXCEPTION;

    *out_total = static_cast<uint32_t>(total);
    const uint32_t to_copy = static_cast<uint32_t>(std::min<size_t>(total, capacity));
    if (to_copy > 0 && out_buf) {
        std::memcpy(out_buf, vec_begin, static_cast<size_t>(to_copy) * sizeof(nm_stat_entry_t));
    }
    *out_count = to_copy;
    return NM_OK;
}

bool Phase2Services::read_area_info_from_structs(
    const void*     client_world,
    const void*     instance_client,
    nm_area_info_t& out) noexcept {
    std::memset(&out, 0, sizeof(out));
    out.struct_size = sizeof(out);
    if (!client_world) return false;

    const void* area_row = nullptr;
    if (!read_mem(client_world, 0xB0u, area_row) || !area_row) {
        return false;
    }

    out.in_game = 1u;

    uint8_t eff_lvl = 0;
    if (read_mem(client_world, 0xD4u, eff_lvl)) {
        out.effective_level = static_cast<int32_t>(eff_lvl);
    }
    (void)read_mem(client_world, 0x8E0u, out.area_seed);

    const wchar_t* id_w = nullptr;
    const wchar_t* name_w = nullptr;
    if (read_mem(area_row, 0x00u, id_w) && id_w) {
        copy_utf8_fixed(out.area_id, sizeof(out.area_id), read_c_wstr_safe(id_w));
    }
    if (read_mem(area_row, 0x08u, name_w) && name_w) {
        copy_utf8_fixed(out.area_name, sizeof(out.area_name), read_c_wstr_safe(name_w));
    }
    (void)read_mem(area_row, 0x10u, out.act);
    (void)read_mem(area_row, 0x14u, out.is_town);
    (void)read_mem(area_row, 0x26u, out.area_level);
    (void)read_mem(area_row, 0x2Au, out.hash16);
    (void)read_mem(area_row, 0x139u, out.is_guild_hideout);
    (void)read_mem(area_row, 0x14Eu, out.is_hideout);

    if (instance_client) {
        const void* instance_details = nullptr;
#if defined(_WIN32)
        const nm_build_id_t active_bid = g_p2_build_id.load(std::memory_order_acquire);
        const size_t details_ptr_off = off_or(active_bid, "network.instance_client.instance_details", 0xC298u);
        const size_t transition_off  = off_or(active_bid, "network.instance_details.transition_type", 0x84u);
#else
        constexpr size_t details_ptr_off = 0xC298u;
        constexpr size_t transition_off  = 0x84u;
#endif
        if (read_mem(instance_client, details_ptr_off, instance_details) && instance_details) {
            uint8_t transition = 0u;
            if (read_mem(instance_details, transition_off, transition)) {
                out.transition_type = transition;
            }
        }

        const void* const* rs_begin = nullptr;
        const void* const* rs_end = nullptr;
        if (read_mem(instance_client, 0xCFD8u, rs_begin) &&
            read_mem(instance_client, 0xCFE0u, rs_end) &&
            rs_begin && rs_end && rs_end >= rs_begin) {
            const size_t n = static_cast<size_t>(rs_end - rs_begin);
            if (n <= 256u && ptr_readable_safe(rs_begin, n * sizeof(void*))) {
                uint32_t written = 0;
                for (size_t i = 0; i < n && written < NM_AREA_MAX_RULESETS; ++i) {
                    const void* rs = rs_begin[i];
                    if (!rs) continue;
                    uint32_t rid = 0;
                    if (read_mem(rs, 0x08u, rid)) {
                        out.ruleset_ids[written++] = rid;
                    }
                }
                out.ruleset_count = written;
            }
        }
    }

    return true;
}

bool Phase2Services::read_world_item_allocation_from_structs(
    const void*                 world_item_comp,
    uint32_t                    entity_id,
    uint32_t                    local_player_alloc_key,
    uint32_t                    now_tick_ms,
    nm_world_item_allocation_t& out) noexcept {
    std::memset(&out, 0, sizeof(out));
    out.entity_id = entity_id;
    out.local_player_allocation_key = local_player_alloc_key;
    if (!world_item_comp) return false;

#if defined(_WIN32)
    const nm_build_id_t active_bid = g_p2_build_id.load(std::memory_order_acquire);
    const size_t alloc_id_off = off_or(active_bid, "items.world_item.allocation_id", 0x40u);
    const size_t duration_off = off_or(active_bid, "items.world_item.allocation_duration_ms", 0x44u);
    const size_t expire_off   = off_or(active_bid, "items.world_item.allocation_expire_ms", 0x48u);
    const size_t fresh_off    = off_or(active_bid, "items.world_item.dropped_fresh", 0x50u);
    const size_t perm_off     = off_or(active_bid, "items.world_item.permanently_allocated", 0x52u);
#else
    constexpr size_t alloc_id_off = 0x40u;
    constexpr size_t duration_off = 0x44u;
    constexpr size_t expire_off   = 0x48u;
    constexpr size_t fresh_off    = 0x50u;
    constexpr size_t perm_off     = 0x52u;
#endif

    uint32_t owner_key = 0u;
    uint32_t raw_duration = 0u;
    uint32_t expire_tick = 0u;
    uint8_t  dropped_fresh = 0u;
    uint8_t  perm_flag = 0u;
    if (!read_mem(world_item_comp, alloc_id_off, owner_key) ||
        !read_mem(world_item_comp, duration_off, raw_duration) ||
        !read_mem(world_item_comp, expire_off, expire_tick) ||
        !read_mem(world_item_comp, fresh_off, dropped_fresh) ||
        !read_mem(world_item_comp, perm_off, perm_flag)) {
        return false;
    }

    out.owner_allocation_key = owner_key;
    out.duration_ms = raw_duration & 0x7FFFFFFFu;
    out.expire_tick_ms = expire_tick;
    out.is_permanently_allocated = (perm_flag != 0u) ? 1u : 0u;
    out.is_dropped_fresh = (dropped_fresh != 0u) ? 1u : 0u;

    int32_t remaining = 0;
    if (owner_key != 0u && out.is_permanently_allocated == 0u) {
        const int32_t diff = static_cast<int32_t>(expire_tick - now_tick_ms);
        remaining = (diff > 0) ? diff : 0;
    }
    out.remaining_ms = remaining;

    const bool active = (owner_key != 0u) && (out.is_permanently_allocated != 0u || remaining > 0);
    out.is_allocated_to_other = (active && local_player_alloc_key != owner_key) ? 1u : 0u;
    out.is_allocated_to_local = (active && local_player_alloc_key == owner_key) ? 1u : 0u;
    return true;
}

int32_t Phase2Services::compute_life_pool_total_reserved(
    int32_t maximum,
    int32_t flat_reserved,
    int32_t reserved_permyriad) noexcept {
    // Exact float32 match for Game.exe 0x1401f2340 (LifePool::GetTotalReserved):
    //   xmm1 = (float)permyriad * (float)maximum * 0.0001f (0x38d1b717)
    //   pct  = ceil_pos(xmm1) (exact IEEE-754 float32 ceilf)
    //   return flat_reserved + pct;
    const float raw = static_cast<float>(reserved_permyriad) * static_cast<float>(maximum) * 0.0001f;
    int32_t pct = 0;
    if (std::isfinite(raw)) {
        const float c = std::ceil(raw);
        if (c >= -2147483648.0f && c < 2147483648.0f) {
            pct = static_cast<int32_t>(c);
        } else if (c >= 2147483648.0f) {
            pct = 2147483647;
        } else {
            pct = -2147483647 - 1;
        }
    }
    const int64_t sum = static_cast<int64_t>(flat_reserved) + static_cast<int64_t>(pct);
    if (sum > 2147483647LL) return 2147483647;
    if (sum < -2147483648LL) return -2147483647 - 1;
    return static_cast<int32_t>(sum);
}

bool Phase2Services::read_life_pools_from_struct(
    const void*      life_comp,
    uint32_t         entity_id,
    nm_life_pools_t& out) noexcept {
    std::memset(&out, 0, sizeof(out));
    out.entity_id = entity_id;
    if (!life_comp) return false;

#if defined(_WIN32)
    const nm_build_id_t active_bid = g_p2_build_id.load(std::memory_order_acquire);
    const size_t hp_base_off    = off_or(active_bid, "components.life.hp_pool", 0x178u);
    const size_t mana_base_off  = off_or(active_bid, "components.life.mana_pool", 0x1C8u);
    const size_t es_base_off    = off_or(active_bid, "components.life.es_pool", 0x210u);
    const size_t corpse_use_off = off_or(active_bid, "components.life.corpse_usable", 0x26Au);
    const size_t no_sink_off    = off_or(active_bid, "components.life.prevent_corpse_sinking", 0x26Bu);
#else
    constexpr size_t hp_base_off    = 0x178u;
    constexpr size_t mana_base_off  = 0x1C8u;
    constexpr size_t es_base_off    = 0x210u;
    constexpr size_t corpse_use_off = 0x26Au;
    constexpr size_t no_sink_off    = 0x26Bu;
#endif

    auto read_one_pool = [&](size_t pool_base, nm_life_pool_t& dst) noexcept -> bool {
        if (!read_mem(life_comp, pool_base + 0x10u, dst.flat_reserved) ||
            !read_mem(life_comp, pool_base + 0x14u, dst.reserved_permyriad) ||
            !read_mem(life_comp, pool_base + 0x2Cu, dst.maximum) ||
            !read_mem(life_comp, pool_base + 0x30u, dst.current) ||
            !read_mem(life_comp, pool_base + 0x40u, dst.recharge_delay_sec)) {
            return false;
        }
        dst.total_reserved = compute_life_pool_total_reserved(
            dst.maximum, dst.flat_reserved, dst.reserved_permyriad);
        const int64_t unres = static_cast<int64_t>(dst.maximum) - static_cast<int64_t>(dst.total_reserved);
        if (unres <= 0) {
            dst.unreserved_max = 0;
        } else if (unres > 2147483647LL) {
            dst.unreserved_max = 2147483647;
        } else {
            dst.unreserved_max = static_cast<int32_t>(unres);
        }
        return true;
    };

    if (!read_one_pool(hp_base_off, out.life) ||
        !read_one_pool(mana_base_off, out.mana) ||
        !read_one_pool(es_base_off, out.energy_shield)) {
        return false;
    }

    uint8_t corpse_usable = 0u;
    uint8_t prevent_sinking = 0u;
    if (!read_mem(life_comp, corpse_use_off, corpse_usable) ||
        !read_mem(life_comp, no_sink_off, prevent_sinking)) {
        return false;
    }
    out.corpse_usable = (corpse_usable != 0u) ? 1u : 0u;
    out.prevent_corpse_sinking = (prevent_sinking != 0u) ? 1u : 0u;
    return true;
}

nm_status_t Phase2Services::read_player_quest_flag_from_vector(
    const void* player_comp,
    size_t      vec_offset,
    uint32_t    flag_id,
    int32_t*    out_has_flag) noexcept {
    if (!player_comp || !out_has_flag) return NM_ERR_INVALID_ARG;
    *out_has_flag = 0;

    const uint8_t* vec_begin = nullptr;
    const uint8_t* vec_end = nullptr;
    if (!read_mem(player_comp, vec_offset + 0x00u, vec_begin) ||
        !read_mem(player_comp, vec_offset + 0x08u, vec_end)) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (vec_begin == nullptr && vec_end == nullptr) {
        return NM_OK;
    }
    if (!vec_begin || !vec_end || vec_end < vec_begin) {
        return NM_ERR_GAME_EXCEPTION;
    }

    const size_t byte_len = static_cast<size_t>(vec_end - vec_begin);
    if ((byte_len % 9u) != 0u) {
        return NM_ERR_GAME_EXCEPTION;
    }
    const size_t blocks = byte_len / 9u;
    if (blocks > 256u) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (byte_len > 0u && !ptr_readable_safe(vec_begin, byte_len)) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (blocks == 0u || flag_id >= 16384u) {
        return NM_OK;
    }

    const uint8_t  target_block = static_cast<uint8_t>(flag_id >> 6u);
    const uint64_t target_mask  = 1ull << (flag_id & 63u);

    // Every element is a packed 9-byte record { u8 block_index, unaligned u64 bitmask LE }.
    // Always read via std::memcpy (never unaligned uint64_t* cast).
    for (size_t i = 0; i < blocks; ++i) {
        const uint8_t* elem = vec_begin + i * 9u;
        uint8_t blk_idx = 0u;
        std::memcpy(&blk_idx, elem, 1u);
        if (blk_idx == target_block) {
            uint64_t bitmask = 0ull;
            std::memcpy(&bitmask, elem + 1u, sizeof(bitmask));
            if ((bitmask & target_mask) != 0ull) {
                *out_has_flag = 1;
                return NM_OK;
            }
        }
    }
    return NM_OK;
}

nm_status_t Phase2Services::list_player_quest_flags_from_vector(
    const void* player_comp,
    size_t      vec_offset,
    uint32_t*   out_flag_ids,
    uint32_t    capacity,
    uint32_t*   out_count,
    uint32_t*   out_total) noexcept {
    if (!player_comp || !out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0u;
    *out_total = 0u;

    const uint8_t* vec_begin = nullptr;
    const uint8_t* vec_end = nullptr;
    if (!read_mem(player_comp, vec_offset + 0x00u, vec_begin) ||
        !read_mem(player_comp, vec_offset + 0x08u, vec_end)) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (vec_begin == nullptr && vec_end == nullptr) {
        return NM_OK;
    }
    if (!vec_begin || !vec_end || vec_end < vec_begin) {
        return NM_ERR_GAME_EXCEPTION;
    }

    const size_t byte_len = static_cast<size_t>(vec_end - vec_begin);
    if ((byte_len % 9u) != 0u) {
        return NM_ERR_GAME_EXCEPTION;
    }
    const size_t blocks = byte_len / 9u;
    if (blocks > 256u) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (byte_len > 0u && !ptr_readable_safe(vec_begin, byte_len)) {
        return NM_ERR_GAME_EXCEPTION;
    }
    if (blocks == 0u) {
        return NM_OK;
    }

    // Stack-allocated block table (max 256 blocks, trivially destructible -> SEH/longjmp safe).
    struct DecodedFlagBlock {
        uint8_t  block_index;
        uint64_t bitmask;
    };
    DecodedFlagBlock decoded[256];
    bool strictly_sorted = true;

    for (size_t i = 0; i < blocks; ++i) {
        const uint8_t* elem = vec_begin + i * 9u;
        uint8_t  blk_idx = 0u;
        uint64_t bitmask = 0ull;
        std::memcpy(&blk_idx, elem, 1u);
        std::memcpy(&bitmask, elem + 1u, sizeof(bitmask));
        decoded[i] = {blk_idx, bitmask};
        if (i > 0u && blk_idx <= decoded[i - 1u].block_index) {
            strictly_sorted = false;
        }
    }

    size_t unique_blocks = blocks;
    if (!strictly_sorted) {
        std::sort(decoded, decoded + blocks, [](const DecodedFlagBlock& a, const DecodedFlagBlock& b) {
            return a.block_index < b.block_index;
        });
        size_t w = 0u;
        for (size_t r = 0u; r < blocks; ++r) {
            if (w > 0u && decoded[w - 1u].block_index == decoded[r].block_index) {
                decoded[w - 1u].bitmask |= decoded[r].bitmask;
            } else {
                decoded[w++] = decoded[r];
            }
        }
        unique_blocks = w;
    }

    const uint32_t effective_cap = (out_flag_ids != nullptr) ? capacity : 0u;
    uint32_t written = 0u;
    uint32_t total = 0u;

    for (size_t i = 0u; i < unique_blocks; ++i) {
        uint64_t mask = decoded[i].bitmask;
        if (mask == 0ull) continue;
        const uint32_t base_id = static_cast<uint32_t>(decoded[i].block_index) << 6u;
        for (uint32_t bit = 0u; bit < 64u && mask != 0ull; ++bit, mask >>= 1u) {
            if ((mask & 1ull) != 0ull) {
                if (written < effective_cap) {
                    out_flag_ids[written++] = base_id | bit;
                }
                ++total;
            }
        }
    }

    *out_count = written;
    *out_total = total;
    return NM_OK;
}

bool Phase2Services::extract_item_filter_style(
    const void*              style_ptr,
    int32_t                  visibility_override,
    nm_item_filter_result_t& out) noexcept {
    std::memset(&out, 0, sizeof(out));
    out.struct_size = sizeof(out);
    out.alert_sound_id = -1;
    out.minimap_icon_shape = -1;
    out.minimap_icon_color = -1;
    out.minimap_icon_size = -1;
    out.beam_color = -1;

    if (!style_ptr || !ptr_readable_safe(style_ptr, 0x40u)) return false;

    uint8_t flags[3] = {};
    uint8_t text_rgba[4] = {};
    uint8_t border_rgba[4] = {};
    uint8_t bg_rgba[4] = {};
    int32_t sound_id = -1;
    uint32_t sound_vol = 0;
    uint32_t font_size = 0;
    int32_t minimap_icon = -1;
    int32_t play_effect = -1;

    if (!read_mem(style_ptr, 0x00u, flags) ||
        !read_mem(style_ptr, 0x03u, text_rgba) ||
        !read_mem(style_ptr, 0x07u, border_rgba) ||
        !read_mem(style_ptr, 0x0Bu, bg_rgba) ||
        !read_mem(style_ptr, 0x10u, sound_id) ||
        !read_mem(style_ptr, 0x14u, sound_vol) ||
        !read_mem(style_ptr, 0x18u, font_size) ||
        !read_mem(style_ptr, 0x1Cu, minimap_icon) ||
        !read_mem(style_ptr, 0x20u, play_effect)) {
        return false;
    }

    out.evaluated = 1u;
    out.style_flags = static_cast<uint32_t>(flags[0]) |
                      (static_cast<uint32_t>(flags[1]) << 8) |
                      (static_cast<uint32_t>(flags[2]) << 16);

    if (visibility_override >= 0) {
        out.is_visible = (visibility_override != 0) ? 1u : 0u;
    } else {
        out.is_visible = ((flags[0] & 0x01u) == 0u) ? 1u : 0u;
    }

    if ((flags[0] & 0x04u) != 0u) out.text_rgba = pack_rgba_u32(text_rgba);
    if ((flags[0] & 0x08u) != 0u) out.border_rgba = pack_rgba_u32(border_rgba);
    if ((flags[0] & 0x10u) != 0u) out.bg_rgba = pack_rgba_u32(bg_rgba);
    if ((flags[1] & 0x01u) != 0u) out.font_size = font_size;

    if ((flags[1] & (0x02u | 0x04u)) != 0u) {
        out.alert_sound_id = sound_id;
        out.alert_sound_volume = sound_vol;
    }
    if ((flags[2] & 0x01u) != 0u && minimap_icon >= 0) {
        out.minimap_icon_shape = minimap_icon;
    }
    if ((flags[2] & 0x02u) != 0u && play_effect >= 0) {
        out.beam_color = play_effect;
        out.beam_temporary = ((flags[2] & 0x04u) == 0u) ? 1u : 0u;
    }

    return true;
}

float Phase2Services::compute_vertical_fov(float tan_half_fov, float fov_scale) noexcept {
    if (tan_half_fov <= 0.0f || fov_scale <= 1e-6f) {
        return 0.78539816339f; // default pi/4 = 45 degrees
    }
    return 2.0f * std::atan((0.5f / fov_scale) * tan_half_fov);
}

bool Phase2Services::project_world_to_screen(
    const float view_proj[16],
    uint32_t    viewport_w,
    uint32_t    viewport_h,
    float       offset_x,
    float       offset_y,
    float       wx,
    float       wy,
    float       wz,
    float*      out_sx,
    float*      out_sy,
    int32_t*    out_in_front) noexcept {
    if (!view_proj || !out_sx || !out_sy || !out_in_front || viewport_w == 0 || viewport_h == 0) {
        if (out_in_front) *out_in_front = 0;
        return false;
    }

    // Exact DirectX row-major v_row * M multiplication matching Camera::WorldToScreen (0x140fd3b40).
    const float cx = wx * view_proj[0] + wy * view_proj[4] + wz * view_proj[8]  + view_proj[12];
    const float cy = wx * view_proj[1] + wy * view_proj[5] + wz * view_proj[9]  + view_proj[13];
    const float cw = wx * view_proj[3] + wy * view_proj[7] + wz * view_proj[11] + view_proj[15];

    if (cw <= 1e-6f) {
        *out_in_front = 0;
        *out_sx = 0.0f;
        *out_sy = 0.0f;
        return false;
    }

    *out_in_front = 1;
    *out_sx = (static_cast<float>(viewport_w) * 0.5f) * (cx / cw + 1.0f) - offset_x;
    *out_sy = (static_cast<float>(viewport_h) * 0.5f) * (1.0f - cy / cw) - offset_y;
    return true;
}

bool Phase2Services::canonicalize_object_type_path(
    const char*  raw_metadata_utf8,
    std::string& out_canonical_key,
    std::string& out_ot_file_path) {
    out_canonical_key.clear();
    out_ot_file_path.clear();
    if (!raw_metadata_utf8) return false;

    std::string s(raw_metadata_utf8);
    size_t start = 0;
    while (start < s.size() && (s[start] == ' ' || s[start] == '\t' || s[start] == '\r' || s[start] == '\n')) {
        ++start;
    }
    size_t end = s.size();
    while (end > start && (s[end - 1] == ' ' || s[end - 1] == '\t' || s[end - 1] == '\r' || s[end - 1] == '\n')) {
        --end;
    }
    if (end <= start) return false;
    s = s.substr(start, end - start);

    for (char& ch : s) {
        if (ch == '\\') ch = '/';
    }
    while (!s.empty() && s.front() == '/') {
        s.erase(s.begin());
    }
    if (s.empty() || s.back() == '/') return false;

    // Validate segments: reject empty segments ("//") and "." / ".." traversal segments.
    size_t seg_begin = 0;
    while (seg_begin <= s.size()) {
        const size_t slash = s.find('/', seg_begin);
        const size_t seg_end = (slash == std::string::npos) ? s.size() : slash;
        const size_t seg_len = seg_end - seg_begin;
        if (seg_len == 0u) return false;
        if ((seg_len == 1u && s[seg_begin] == '.') ||
            (seg_len == 2u && s[seg_begin] == '.' && s[seg_begin + 1u] == '.')) {
            return false;
        }
        if (slash == std::string::npos) break;
        seg_begin = slash + 1u;
    }

    // Inspect the last path segment: only extensionless or trailing ".ot" (case-insensitive) is allowed.
    // Any other ".ext" (e.g. .ao, .epk, .pet, .act, .dds, .fmt, .smd, .ast, .mat, .sm, .amd, .ogg, .wav)
    // is rejected so ResourceManager::GetObjectType never allocates a 0-component slot.
    const size_t last_slash = s.find_last_of('/');
    const size_t last_seg_start = (last_slash == std::string::npos) ? 0u : (last_slash + 1u);
    const size_t dot_pos = s.find('.', last_seg_start);
    if (dot_pos != std::string::npos) {
        const size_t ext_len = s.size() - dot_pos;
        const bool is_ot =
            ext_len == 3u &&
            (s[dot_pos + 1u] == 'o' || s[dot_pos + 1u] == 'O') &&
            (s[dot_pos + 2u] == 't' || s[dot_pos + 2u] == 'T');
        if (!is_ot || dot_pos == last_seg_start) {
            return false;
        }
        s.resize(dot_pos);
    }

    if (s.empty()) return false;
    out_canonical_key = s;
    out_ot_file_path = s + ".ot";
    return true;
}

bool Phase2Services::validate_object_type_slot(const void* ot_slot) noexcept {
    if (!ot_slot || !ptr_readable_safe(ot_slot, 0x48u)) {
        return false;
    }
    uint32_t load_state = 0;
    if (!read_mem(ot_slot, 0x40u, load_state)) {
        return false;
    }
    if (load_state > 2u) {
        // State > 2 indicates a failed load with a stored exception at +0x28.
        return false;
    }
    if (load_state == 2u) {
        void* ot_data = nullptr;
        if (!read_mem(ot_slot, 0x28u, ot_data) || !ot_data || !ptr_readable_safe(ot_data, 0x90u)) {
            return false;
        }
        uintptr_t comp_begin = 0;
        uintptr_t comp_end = 0;
        uint8_t is_abstract = 0;
        if (!read_mem(ot_data, 0x10u, comp_begin) ||
            !read_mem(ot_data, 0x18u, comp_end) ||
            !read_mem(ot_data, 0x88u, is_abstract)) {
            return false;
        }
        if (comp_begin == 0u || comp_end <= comp_begin) {
            return false;
        }
        const uintptr_t byte_len = comp_end - comp_begin;
        if ((byte_len % sizeof(void*)) != 0u || (byte_len / sizeof(void*)) > 4096u) {
            return false;
        }
        if (is_abstract != 0u) {
            return false;
        }
    }
    return true;
}

nm_status_t Phase2Services::spawn_client_object_guarded(
    const char*                 raw_metadata_utf8,
    const ClientObjectSpawnOps& ops,
    void**                      out_entity) {
    if (!out_entity) return NM_ERR_INVALID_ARG;
    *out_entity = nullptr;

    std::string canonical_key;
    std::string ot_file_path;
    if (!canonicalize_object_type_path(raw_metadata_utf8, canonical_key, ot_file_path)) {
        return NM_ERR_INVALID_ARG;
    }

    const bool exists =
        (ops.has_overlay_file && ops.has_overlay_file(ot_file_path, ops.user_data)) ||
        (ops.fs_exists && ops.fs_exists(ot_file_path, ops.user_data));
    if (!exists) {
        return NM_ERR_NOT_FOUND;
    }

    if (!ops.get_object_type || !ops.create_client_object) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    void* ot_slot = ops.get_object_type(canonical_key, ops.user_data);
    if (!ot_slot) {
        return NM_ERR_NOT_FOUND;
    }
    if (!validate_object_type_slot(ot_slot)) {
        return NM_ERR_INVALID_ARG;
    }

    void* ent = ops.create_client_object(ot_slot, ops.user_data);
    if (!ent) {
        return NM_ERR_GAME_EXCEPTION;
    }
    *out_entity = ent;
    return NM_OK;
}

} // namespace nativemods
