#include "readable_cache.hpp"
#include "phase6_services.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "phase1_services.hpp"
#include "phase2_services.hpp"
#include "phase4_services.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cctype>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

// --- ABI 0.9.0 Stage 1 exact layout static_asserts (zero hidden padding, exact C# LayoutKind.Sequential parity) ---
static_assert(NM_ABI_VERSION == 0x00000900u, "NM_ABI_VERSION must be 0.9.0");
static_assert(sizeof(nm_abi_table_t) == 1616u, "nm_abi_table_t must be 1616 bytes (8 + 201*8)");
static_assert(offsetof(nm_abi_table_t, overlay_send_input) == 8u + 161u * 8u, "ABI 0.8.0 prefix preserved");
static_assert(offsetof(nm_abi_table_t, ui_picture_set_texture_ex) == 8u + 162u * 8u, "ABI 0.9.0 starts at slot 162");
static_assert(offsetof(nm_abi_table_t, audio_play_ogg_3d) == 8u + 176u * 8u, "3D audio starts at slot 176");
static_assert(offsetof(nm_abi_table_t, inv_get_info) == 8u + 179u * 8u, "Inventory/stash starts at slot 179");
static_assert(offsetof(nm_abi_table_t, world_get_entity_extra) == 8u + 185u * 8u, "World extra starts at slot 185");
static_assert(offsetof(nm_abi_table_t, screens_get_panel_handles) == 8u + 188u * 8u, "Screens handles at slot 188");
static_assert(offsetof(nm_abi_table_t, chat_add_local) == 8u + 189u * 8u, "Local chat at slot 189");
static_assert(offsetof(nm_abi_table_t, camera_get_state_ex) == 8u + 190u * 8u, "Camera ex at slot 190");
static_assert(offsetof(nm_abi_table_t, filter_list_installed) == 8u + 192u * 8u, "Filter ex at slot 192");
static_assert(offsetof(nm_abi_table_t, stats_set_changed_callback) == 8u + 196u * 8u, "Stats cb at slot 196");
static_assert(offsetof(nm_abi_table_t, lookup_constant) == 8u + 200u * 8u, "ABI 0.9.0 Stage 1 ends at slot 200");

static_assert(sizeof(nm_inventory_info_t) == 24u, "nm_inventory_info_t must be 24 bytes");
static_assert(sizeof(nm_item_extra_t) == 32u, "nm_item_extra_t must be 32 bytes");
static_assert(sizeof(nm_stash_tab_info_t) == 160u, "nm_stash_tab_info_t must be 160 bytes");
static_assert(offsetof(nm_stash_tab_info_t, name) == 0x20u, "stash_tab_info.name at +0x20");
static_assert(sizeof(nm_world_entity_extra_t) == 168u, "nm_world_entity_extra_t must be 168 bytes");
static_assert(offsetof(nm_world_entity_extra_t, render_name) == 0x28u, "entity_extra.render_name at +0x28");
static_assert(sizeof(nm_world_label_state_t) == 32u, "nm_world_label_state_t must be 32 bytes");
static_assert(sizeof(nm_screens_panels_ex_t) == 112u, "nm_screens_panels_ex_t must be 112 bytes");
static_assert(offsetof(nm_screens_panels_ex_t, escape_menu_panel) == 0x60u, "escape_menu_panel at +0x60");
static_assert(offsetof(nm_screens_panels_ex_t, chat_box_panel) == 0x68u, "chat_box_panel at +0x68");
static_assert(sizeof(nm_camera_state_ex_t) == 240u, "nm_camera_state_ex_t must be 240 bytes");
static_assert(offsetof(nm_camera_state_ex_t, view_matrix) == 0x30u, "view_matrix at +0x30");
static_assert(offsetof(nm_camera_state_ex_t, proj_matrix) == 0x70u, "proj_matrix at +0x70");
static_assert(offsetof(nm_camera_state_ex_t, view_no_shake) == 0xB0u, "view_no_shake at +0xb0");
static_assert(sizeof(nm_camera_override_t) == 32u, "nm_camera_override_t must be 32 bytes");
static_assert(sizeof(nm_item_filter_entry_t) == 400u, "nm_item_filter_entry_t must be 400 bytes");
static_assert(offsetof(nm_item_filter_entry_t, name) == 0x10u, "filter_entry.name at +0x10");
static_assert(offsetof(nm_item_filter_entry_t, path) == 0x90u, "filter_entry.path at +0x90");

namespace {

std::mutex                     g_p6_cb_mutex;
nm_entity_lifecycle_callback_t g_entity_lc_cb = nullptr;
void*                          g_entity_lc_ud = nullptr;
nm_stat_changed_callback_t     g_stat_changed_cb = nullptr;
void*                          g_stat_changed_ud = nullptr;

std::atomic<bool>              g_has_entity_lc_cb{false};
std::atomic<bool>              g_has_stat_changed_cb{false};
std::atomic<nm_build_id_t>     g_p6_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>          g_p6_image_base{0};

std::mutex                     g_cam_ov_mutex;
nm_camera_override_t           g_cam_ov{};
std::atomic<bool>              g_has_cam_ov{false};

std::mutex                               g_stats_cache_mutex;
std::unordered_map<const void*, uint32_t> g_stats_to_entity_cache;

// Cross-platform MSVC UTF-16LE SSO std::wstring layout (32 bytes on both Linux & Windows!)
struct MsvcWString16 {
    union {
        uint16_t  buf[8];
        uint16_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcWString16) == 32u, "MsvcWString16 must be 32 bytes");

struct WStringView16 {
    const uint16_t* ptr;
    uint64_t        len;
};
static_assert(sizeof(WStringView16) == 16u, "WStringView16 must be 16 bytes");

bool ptr_readable_p6(const void* p, size_t len) noexcept {
    return nativemods::ptr_readable_cached(p, len);
}

template <typename T>
bool read_mem_p6(const void* base, size_t offset, T& out) noexcept {
    if (!base) return false;
    const auto* addr = static_cast<const uint8_t*>(base) + offset;
    if (!ptr_readable_p6(addr, sizeof(T))) return false;
    std::memcpy(&out, addr, sizeof(T));
    return true;
}

void copy_utf8_fixed_p6(char* dst, size_t cap, const std::string& src) noexcept {
    if (!dst || cap == 0) return;
    const size_t n = std::min(src.size(), cap - 1u);
    if (n > 0) std::memcpy(dst, src.data(), n);
    dst[n] = '\0';
}

nm_status_t write_utf8_out_p6(const std::string& s, char* out_buf, size_t cap, size_t* out_len) noexcept {
    if (out_len) *out_len = s.size();
    if (!out_buf && cap == 0) return NM_OK;
    if (!out_buf || cap < s.size() + 1u) return NM_ERR_BUFFER_TOO_SMALL;
    if (!s.empty()) std::memcpy(out_buf, s.data(), s.size());
    out_buf[s.size()] = '\0';
    return NM_OK;
}

std::string utf16_to_utf8_p6(const uint16_t* ptr, size_t len) {
    if (!ptr || len == 0 || len > 8192u) return {};
    std::string out;
    out.reserve(len);
    for (size_t i = 0; i < len; ++i) {
        uint32_t cp = ptr[i];
        if (cp >= 0xD800u && cp <= 0xDBFFu && i + 1u < len) {
            const uint32_t lo = ptr[i + 1u];
            if (lo >= 0xDC00u && lo <= 0xDFFFu) {
                cp = 0x10000u + (((cp - 0xD800u) << 10) | (lo - 0xDC00u));
                ++i;
            }
        }
        if (cp < 0x80u) {
            out.push_back(static_cast<char>(cp));
        } else if (cp < 0x800u) {
            out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        } else if (cp < 0x10000u) {
            out.push_back(static_cast<char>(0xE0u | ((cp >> 12) & 0x0Fu)));
            out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        } else {
            out.push_back(static_cast<char>(0xF0u | ((cp >> 18) & 0x07u)));
            out.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
            out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
            out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        }
    }
    return out;
}

std::string read_msvc_ws16_safe(const void* addr) {
    if (!addr || !ptr_readable_p6(addr, sizeof(MsvcWString16))) return {};
    const auto* ws = static_cast<const MsvcWString16*>(addr);
    if (ws->size == 0 || ws->size > 4096u) return {};
    const uint16_t* chars = (ws->cap >= 8u) ? ws->ptr : ws->buf;
    if (!chars || !ptr_readable_p6(chars, static_cast<size_t>(ws->size) * sizeof(uint16_t))) return {};
    return utf16_to_utf8_p6(chars, static_cast<size_t>(ws->size));
}

void fire_entity_lifecycle_guarded(
    int32_t                           event_kind,
    uint32_t                          entity_id,
    const nm_world_entity_snapshot_t* snapshot) {
    if (!g_has_entity_lc_cb.load(std::memory_order_acquire)) return;
    nm_entity_lifecycle_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        cb = g_entity_lc_cb;
        ud = g_entity_lc_ud;
    }
    if (!cb) return;

    struct Ctx {
        nm_entity_lifecycle_callback_t    cb;
        int32_t                           kind;
        uint32_t                          eid;
        const nm_world_entity_snapshot_t* snap;
        void*                             ud;
    } ctx{cb, event_kind, entity_id, snapshot, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->kind, c->eid, c->snap, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void fire_stat_changed_guarded(uint32_t entity_id, int32_t stat_id, int32_t new_value) {
    if (!g_has_stat_changed_cb.load(std::memory_order_acquire)) return;
    nm_stat_changed_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        cb = g_stat_changed_cb;
        ud = g_stat_changed_ud;
    }
    if (!cb) return;

    struct Ctx {
        nm_stat_changed_callback_t cb;
        uint32_t                   eid;
        int32_t                    stat_id;
        int32_t                    val;
        void*                      ud;
    } ctx{cb, entity_id, stat_id, new_value, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->eid, c->stat_id, c->val, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

#if defined(_WIN32)

size_t off_or_p6(nm_build_id_t bid, std::string_view name, size_t fallback) noexcept {
    if (bid != NM_BUILD_UNKNOWN && bid != NM_BUILD_SYNTHETIC) {
        if (const EmbeddedOffset* o = find_offset(bid, name)) {
            return o->offset;
        }
    }
    return fallback;
}

uint64_t sym_addr_p6(nm_build_id_t bid, uint64_t base, std::string_view name) noexcept {
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return 0;
    const EmbeddedSymbol* s = find_symbol(bid, name);
    if (!s || s->rva == 0 || s->status == NM_SYM_STATUS_UNVERIFIED) return 0;
    return base + s->rva;
}

std::wstring utf8_to_wide_p6(const char* s) {
    if (!s || s[0] == '\0') return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, w.data(), n);
    return w;
}

std::string wide_to_utf8_p6(const wchar_t* ptr, size_t len) {
    if (!ptr || len == 0 || len > 8192u) return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
}

std::string read_c_wstr_p6(const wchar_t* ptr) {
    if (!ptr || !ptr_readable_p6(ptr, sizeof(wchar_t))) return {};
    size_t len = 0;
    while (len < 1024u && ptr_readable_p6(ptr + len, sizeof(wchar_t)) && ptr[len] != L'\0') {
        ++len;
    }
    return wide_to_utf8_p6(ptr, len);
}

void init_msvc_ws_p6(nm_build_id_t bid, uint64_t base, MsvcWString16& ws, const std::wstring& src) {
    std::memset(&ws, 0, sizeof(ws));
    ws.cap = 7u;
    if (src.empty()) return;
    const uint64_t assign_addr = sym_addr_p6(bid, base, "runtime.wstring_assign");
    if (assign_addr != 0) {
        using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        reinterpret_cast<AssignFn>(static_cast<uintptr_t>(assign_addr))(&ws, src.c_str(), static_cast<uint64_t>(src.size()));
    } else if (src.size() < 8u) {
        std::memcpy(ws.buf, src.data(), src.size() * sizeof(wchar_t));
        ws.size = src.size();
    }
}

void destroy_msvc_ws_p6(nm_build_id_t bid, uint64_t base, MsvcWString16& ws) {
    const uint64_t dtor = sym_addr_p6(bid, base, "runtime.wstring_destroy");
    if (dtor != 0) {
        using DtorFn = void(NM_CALL*)(void*);
        reinterpret_cast<DtorFn>(static_cast<uintptr_t>(dtor))(&ws);
    }
}

struct LivePointersP6 {
    void* state_stack = nullptr;
    void* ingame_state = nullptr;
    void* escape_state = nullptr;
    void* client_world = nullptr;
    void* instance_client = nullptr;
    void* ingame_ui = nullptr;
    void* camera_ctrl = nullptr;
};

LivePointersP6 resolve_live_pointers_p6(nm_build_id_t bid, uint64_t base) {
    LivePointersP6 out{};
    const uint64_t ss_global = sym_addr_p6(bid, base, "frame.state_stack_global");
    if (ss_global != 0) {
        void* ss = nullptr;
        if (read_mem_p6(reinterpret_cast<const void*>(static_cast<uintptr_t>(ss_global)), 0, ss) && ss) {
            out.state_stack = ss;
            void* igs = nullptr;
            if (read_mem_p6(ss, off_or_p6(bid, "frame.state_stack.ingame_state", 0x88u), igs) && igs) {
                out.ingame_state = igs;
                (void)read_mem_p6(igs, off_or_p6(bid, "frame.ingame_state.world", 0x218u), out.client_world);
                (void)read_mem_p6(igs, off_or_p6(bid, "frame.ingame_state.ingame_ui", 0x978u), out.ingame_ui);
                (void)read_mem_p6(igs, off_or_p6(bid, "frame.ingame_state.camera_ctrl", 0x270u), out.camera_ctrl);
            }
            // Scan active stack for EscapeState (sid == 3 or frame.vtable_escape_state)
            uint8_t* vbegin = nullptr;
            uint8_t* vend = nullptr;
            const uint64_t vt_escape = sym_addr_p6(bid, base, "frame.vtable_escape_state");
            const size_t sid_off = off_or_p6(bid, "frame.state.state_id", 0x209u);
            if (read_mem_p6(ss, off_or_p6(bid, "frame.state_stack.active_begin", 0x08u), vbegin) &&
                read_mem_p6(ss, off_or_p6(bid, "frame.state_stack.active_end", 0x10u), vend) &&
                vbegin && vend && vend > vbegin) {
                const size_t count = static_cast<size_t>(vend - vbegin) / 0x10u;
                if (count > 0 && count <= 64u && ptr_readable_p6(vbegin, count * 0x10u)) {
                    for (size_t idx = count; idx > 0; --idx) {
                        void* st = nullptr;
                        if (!read_mem_p6(vbegin + (idx - 1u) * 0x10u, 0, st) || !st) continue;
                        uint64_t vt = 0;
                        uint8_t sid = 0xFFu;
                        (void)read_mem_p6(st, 0, vt);
                        (void)read_mem_p6(st, sid_off, sid);
                        if ((vt_escape && vt == vt_escape) || sid == 3u) {
                            out.escape_state = st;
                            break;
                        }
                    }
                }
            }
        }
    }

    const uint64_t fn_ic = sym_addr_p6(bid, base, "world.get_instance_client");
    if (fn_ic != 0) {
        using GetIcFn = void*(NM_CALL*)();
        out.instance_client = reinterpret_cast<GetIcFn>(static_cast<uintptr_t>(fn_ic))();
    }
    if (!out.client_world && out.instance_client) {
        (void)read_mem_p6(out.instance_client, off_or_p6(bid, "network.instance_client.world", 0xC278u), out.client_world);
    }
    if (!out.instance_client && out.client_world) {
        (void)read_mem_p6(out.client_world, off_or_p6(bid, "world.client_world.instance_client", 0x968u), out.instance_client);
    }
    return out;
}

void* resolve_entity_p6(nm_build_id_t bid, uint64_t base, void* world, uint32_t entity_id) {
    if (!world) return nullptr;
    if (entity_id == 0u) {
        void* lp = nullptr;
        if (read_mem_p6(world, off_or_p6(bid, "world.client_world.local_player", 0x970u), lp) && lp) {
            return lp;
        }
        return nullptr;
    }
    const uint64_t fn_find = sym_addr_p6(bid, base, "world.entity_mgr_find_by_id");
    if (fn_find == 0) return nullptr;
    const size_t em_off = off_or_p6(bid, "world.client_world.entity_manager", 0xA18u);
    using FindFn = void*(NM_CALL*)(void*, uint32_t);
    return reinterpret_cast<FindFn>(static_cast<uintptr_t>(fn_find))(
        static_cast<uint8_t*>(world) + em_off, entity_id);
}

void* get_comp_p6(nm_build_id_t bid, uint64_t base, std::string_view sym_name, void* entity) {
    if (!entity) return nullptr;
    const uint64_t fn = sym_addr_p6(bid, base, sym_name);
    if (fn == 0) return nullptr;
    using GetCompFn = void*(NM_CALL*)(void*);
    return reinterpret_cast<GetCompFn>(static_cast<uintptr_t>(fn))(entity);
}

bool ctrl_is_visible_p6(nm_build_id_t bid, uint64_t base, void* ctrl) {
    if (!ctrl || !ptr_readable_p6(ctrl, 0x1F0u)) return false;
    const uint64_t fn_vis = sym_addr_p6(bid, base, "ui.control_is_visible");
    if (fn_vis != 0) {
        using IsVisFn = uint8_t(NM_CALL*)(void*);
        return reinterpret_cast<IsVisFn>(static_cast<uintptr_t>(fn_vis))(ctrl) != 0;
    }
    uint32_t flags = 0;
    if (!read_mem_p6(ctrl, off_or_p6(bid, "ui.control.flags", 0x1E8u), flags)) return false;
    return (flags & 0x800u) != 0u;
}

struct SharedPtrRaw {
    void* ptr;
    void* ctrl;
};

void release_shared_ptr_p6(SharedPtrRaw& sp) {
    if (!sp.ctrl || !ptr_readable_p6(sp.ctrl, 0x10u)) {
        sp.ptr = nullptr;
        sp.ctrl = nullptr;
        return;
    }
    auto* strong = reinterpret_cast<volatile LONG*>(static_cast<uint8_t*>(sp.ctrl) + 0x08u);
    if (InterlockedDecrement(strong) == 0) {
        void** vt = nullptr;
        if (read_mem_p6(sp.ctrl, 0, vt) && vt && ptr_readable_p6(vt, 2 * sizeof(void*))) {
            using DtorFn = void(NM_CALL*)(void*);
            if (vt[0]) reinterpret_cast<DtorFn>(vt[0])(sp.ctrl);
            auto* weak = reinterpret_cast<volatile LONG*>(static_cast<uint8_t*>(sp.ctrl) + 0x0Cu);
            if (InterlockedDecrement(weak) == 0 && vt[1]) {
                reinterpret_cast<DtorFn>(vt[1])(sp.ctrl);
            }
        }
    }
    sp.ptr = nullptr;
    sp.ctrl = nullptr;
}

// Looks up an Inventory shared_ptr by inv_id across personal (+0xc890), guild (+0xca10), and trade (+0xcb90) managers.
bool lookup_inventory_p6(nm_build_id_t bid, uint64_t base, void* ic, uint32_t inv_id, SharedPtrRaw& out_sp) {
    out_sp = {nullptr, nullptr};
    if (!ic) return false;
    const uint64_t fn_lookup = sym_addr_p6(bid, base, "items.inv_lookup_by_id");
    if (fn_lookup == 0) return false;
    using LookupFn = SharedPtrRaw*(NM_CALL*)(void*, SharedPtrRaw*, uint32_t);
    auto lookup = reinterpret_cast<LookupFn>(static_cast<uintptr_t>(fn_lookup));

    const size_t mgr_offs[3] = {
        off_or_p6(bid, "items.instance_client.inv_mgr_personal", 0xC890u),
        off_or_p6(bid, "items.instance_client.inv_mgr_guild",    0xCA10u),
        off_or_p6(bid, "items.instance_client.inv_mgr_trade",    0xCB90u),
    };
    for (size_t off : mgr_offs) {
        void* mgr = static_cast<uint8_t*>(ic) + off;
        if (!ptr_readable_p6(mgr, 0x178u)) continue;
        SharedPtrRaw sp{nullptr, nullptr};
        lookup(mgr, &sp, inv_id);
        if (sp.ptr != nullptr) {
            out_sp = sp;
            return true;
        }
        release_shared_ptr_p6(sp);
    }
    return false;
}

void* resolve_options_p6(nm_build_id_t bid, uint64_t base) {
    const uint64_t fn_get = sym_addr_p6(bid, base, "items.options_singleton_get");
    if (fn_get != 0) {
        using GetOptFn = void*(NM_CALL*)();
        void* opt = reinterpret_cast<GetOptFn>(static_cast<uintptr_t>(fn_get))();
        if (opt) return opt;
    }
    const uint64_t glob = sym_addr_p6(bid, base, "items.options_singleton_global");
    return (glob != 0) ? reinterpret_cast<void*>(static_cast<uintptr_t>(glob)) : nullptr;
}

// Lightweight entity snapshot builder for lifecycle hooks (no allocation inside SEH).
void populate_minimal_entity_snapshot_p6(
    nm_build_id_t               bid,
    uint64_t                    base,
    void*                       ent,
    nm_world_entity_snapshot_t& out) {
    std::memset(&out, 0, sizeof(out));
    out.struct_size = sizeof(out);
    if (!ent || !ptr_readable_p6(ent, 0xA0u)) return;
    out.entity_ptr = ent;
    (void)read_mem_p6(ent, off_or_p6(bid, "world.entity.id", 0x88u), out.entity_id);

    void* ot_slot = nullptr;
    if (read_mem_p6(ent, off_or_p6(bid, "world.entity.object_type_slot", 0x08u), ot_slot) && ot_slot) {
        const std::string meta = read_msvc_ws16_safe(static_cast<const uint8_t*>(ot_slot) + 0x08u);
        copy_utf8_fixed_p6(out.metadata_path, sizeof(out.metadata_path), meta);
    }
    void* pos = nullptr;
    (void)read_mem_p6(ent, off_or_p6(bid, "world.entity.positioned", 0x98u), pos);
    if (pos && ptr_readable_p6(pos, 0x2C0u)) {
        (void)read_mem_p6(pos, off_or_p6(bid, "components.positioned.grid_x", 0x294u), out.grid_x);
        (void)read_mem_p6(pos, off_or_p6(bid, "components.positioned.grid_y", 0x298u), out.grid_y);
        (void)read_mem_p6(pos, off_or_p6(bid, "components.positioned.world_x", 0x2B8u), out.world_x);
        (void)read_mem_p6(pos, off_or_p6(bid, "components.positioned.world_y", 0x2BCu), out.world_y);
        (void)read_mem_p6(pos, off_or_p6(bid, "components.positioned.world_z", 0x2B4u), out.world_z);
    }
    if (get_comp_p6(bid, base, "components.get_player", ent))          out.kind_flags |= NM_ENTITY_KIND_PLAYER;
    if (get_comp_p6(bid, base, "components.get_world_item", ent))      out.kind_flags |= NM_ENTITY_KIND_WORLD_ITEM;
    if (get_comp_p6(bid, base, "components.get_chest", ent))           out.kind_flags |= NM_ENTITY_KIND_CHEST;
    if (get_comp_p6(bid, base, "components.get_npc", ent))             out.kind_flags |= NM_ENTITY_KIND_NPC;
    if (get_comp_p6(bid, base, "components.get_portal", ent))          out.kind_flags |= NM_ENTITY_KIND_PORTAL;
    if (get_comp_p6(bid, base, "components.get_area_transition", ent)) out.kind_flags |= NM_ENTITY_KIND_AREA_TRANSITION;
    if (void* life = get_comp_p6(bid, base, "components.get_life", ent)) {
        (void)read_mem_p6(life, off_or_p6(bid, "components.life.cur_hp", 0x1A8u), out.hp);
        (void)read_mem_p6(life, off_or_p6(bid, "components.life.max_hp", 0x1A4u), out.max_hp);
        if (out.hp > 0) {
            out.is_alive = 1u;
            out.kind_flags |= NM_ENTITY_KIND_ALIVE;
        }
        if ((out.kind_flags & (NM_ENTITY_KIND_PLAYER | NM_ENTITY_KIND_NPC)) == 0u) {
            out.kind_flags |= NM_ENTITY_KIND_MONSTER;
        }
    }
}

void NM_CALL hook_entity_mgr_insert_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_entity_lc_cb.load(std::memory_order_acquire)) return;
    void* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!ent) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t              bid;
        uint64_t                   base;
        void*                      ent;
        nm_world_entity_snapshot_t snap{};
        void*                      stats_ptr = nullptr;
    } rctx{bid, base, ent, {}, nullptr};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        populate_minimal_entity_snapshot_p6(c->bid, c->base, c->ent, c->snap);
        c->stats_ptr = get_comp_p6(c->bid, c->base, "components.get_stats", c->ent);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK && rctx.snap.entity_id != 0u) {
        if (rctx.stats_ptr) {
            std::lock_guard<std::mutex> lock(g_stats_cache_mutex);
            if (g_stats_to_entity_cache.size() > 4096u) g_stats_to_entity_cache.clear();
            g_stats_to_entity_cache[rctx.stats_ptr] = rctx.snap.entity_id;
        }
        fire_entity_lifecycle_guarded(NM_ENTITY_EVT_SPAWNED, rctx.snap.entity_id, &rctx.snap);
    }
}

void NM_CALL hook_entity_mgr_remove_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx) return;
    void* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!ent) return;

    const bool need_cb = g_has_entity_lc_cb.load(std::memory_order_acquire);
    const bool need_cache = g_has_stat_changed_cb.load(std::memory_order_acquire);
    if (!need_cb && !need_cache) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t              bid;
        uint64_t                   base;
        void*                      ent;
        bool                       need_snap;
        nm_world_entity_snapshot_t snap{};
        void*                      stats_ptr = nullptr;
    } rctx{bid, base, ent, need_cb, {}, nullptr};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (c->need_snap) {
            populate_minimal_entity_snapshot_p6(c->bid, c->base, c->ent, c->snap);
        }
        c->stats_ptr = get_comp_p6(c->bid, c->base, "components.get_stats", c->ent);
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK) {
        if (rctx.stats_ptr) {
            std::lock_guard<std::mutex> lock(g_stats_cache_mutex);
            g_stats_to_entity_cache.erase(rctx.stats_ptr);
        }
        if (need_cb && rctx.snap.entity_id != 0u) {
            fire_entity_lifecycle_guarded(NM_ENTITY_EVT_REMOVED, rctx.snap.entity_id, &rctx.snap);
        }
    }
}

void NM_CALL hook_stats_notify_listeners_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_stat_changed_cb.load(std::memory_order_acquire)) return;
    // Verified in stats.set_local (0x24d66a0): rcx = stats+0x8, r8 = StatsComponent*, r9d = stat_id.
    void* stats_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[2]));
    const int32_t stat_id = static_cast<int32_t>(ctx->args[3] & 0xFFFFFFFFull);
    if (!stats_comp) return;

    uint32_t cached_eid = 0;
    {
        std::lock_guard<std::mutex> lock(g_stats_cache_mutex);
        auto it = g_stats_to_entity_cache.find(stats_comp);
        if (it != g_stats_to_entity_cache.end()) {
            cached_eid = it->second;
        }
    }

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         stats;
        int32_t       stat_id;
        uint32_t      eid;
        int32_t       val = 0;
        bool          found_eid = false;
    } rctx{bid, base, stats_comp, stat_id, cached_eid, 0, cached_eid != 0u};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!c->found_eid) {
            LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
            if (lp.client_world) {
                void* player = resolve_entity_p6(c->bid, c->base, lp.client_world, 0u);
                if (player && get_comp_p6(c->bid, c->base, "components.get_stats", player) == c->stats) {
                    if (read_mem_p6(player, off_or_p6(c->bid, "world.entity.id", 0x88u), c->eid) && c->eid != 0u) {
                        c->found_eid = true;
                    }
                }
            }
        }
        const uint64_t fn_read = sym_addr_p6(c->bid, c->base, "stats.read");
        if (fn_read != 0) {
            using ReadFn = int32_t(NM_CALL*)(void*, uint32_t);
            c->val = reinterpret_cast<ReadFn>(static_cast<uintptr_t>(fn_read))(
                c->stats, static_cast<uint32_t>(c->stat_id));
        }
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK) {
        if (rctx.found_eid && cached_eid == 0u) {
            std::lock_guard<std::mutex> lock(g_stats_cache_mutex);
            if (g_stats_to_entity_cache.size() > 4096u) g_stats_to_entity_cache.clear();
            g_stats_to_entity_cache[stats_comp] = rctx.eid;
        }
        fire_stat_changed_guarded(rctx.eid, stat_id, rctx.val);
    }
}

void NM_CALL hook_camera_ctrl_update_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_cam_ov.load(std::memory_order_acquire)) return;
    void* cam_ctrl = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!cam_ctrl) return;

    nm_camera_override_t ov{};
    {
        std::lock_guard<std::mutex> lock(g_cam_ov_mutex);
        ov = g_cam_ov;
    }
    if (ov.mask == 0u) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t        bid;
        void*                ctrl;
        nm_camera_override_t ov;
    } cctx{bid, cam_ctrl, ov};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ctrl, 0x4D0u)) return 0;
        auto* base_p = static_cast<uint8_t*>(c->ctrl);
        if ((c->ov.mask & NM_CAM_OVERRIDE_Z_ROTATION) != 0u) {
            const size_t rot_off = off_or_p6(c->bid, "world.camera_ctrl.z_rotation", 0x46Cu);
            std::memcpy(base_p + rot_off, &c->ov.z_rotation, sizeof(float));
        }
        if ((c->ov.mask & NM_CAM_OVERRIDE_OFFSET) != 0u) {
            const size_t off_off = off_or_p6(c->bid, "world.camera_ctrl.offset", 0x45Cu);
            const float xyz[3] = {c->ov.offset_x, c->ov.offset_y, c->ov.offset_z};
            std::memcpy(base_p + off_off, xyz, sizeof(xyz));
        }
        if ((c->ov.mask & NM_CAM_OVERRIDE_DISABLE_SHAKE) != 0u && c->ov.disable_shake != 0u) {
            const size_t cam_off    = off_or_p6(c->bid, "world.camera_ctrl.camera", 0xA8u);
            const size_t noshake_off = off_or_p6(c->bid, "world.camera.view_no_shake", 0x200u);
            const size_t view_off    = off_or_p6(c->bid, "world.camera.view_matrix", 0x2A8u);
            uint8_t* cam = base_p + cam_off;
            if (ptr_readable_p6(cam, view_off + 64u)) {
                std::memcpy(cam + view_off, cam + noshake_off, 64u);
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &cctx, nullptr, &ex);
}

#endif // _WIN32

} // namespace

Phase6Services::~Phase6Services() {
    reset(nullptr);
}

void Phase6Services::configure(nm_build_id_t build_id, uint64_t image_base) noexcept {
    build_id_ = build_id;
    image_base_ = image_base;
    g_p6_build_id.store(build_id, std::memory_order_release);
    g_p6_image_base.store(image_base, std::memory_order_release);
}

void Phase6Services::install_live_hooks(
    nm_build_id_t  build_id,
    uint64_t       image_base,
    HookEngine&    hooks,
    GameAllocator& allocator) {
    build_id_ = build_id;
    image_base_ = image_base;
    allocator_ = &allocator;
    g_p6_build_id.store(build_id, std::memory_order_release);
    g_p6_image_base.store(image_base, std::memory_order_release);

#if defined(_WIN32)
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

    auto arm = [&](const char* sym_name, nm_hook_phase_t phase, nm_hook_chain_callback_t cb) {
        const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
        if (!sym || sym->rva == 0 || sym->status == NM_SYM_STATUS_UNVERIFIED) return;
        nm_hook_handle_t h = NM_HOOK_INVALID;
        const nm_status_t st = hooks.install_inline_chain(
            image_base + sym->rva, sym->expected_bytes_hex, phase, 0, cb, nullptr, &h);
        if (st == NM_OK && h != NM_HOOK_INVALID) {
            installed_handles_.push_back(h);
            logger_logf("INFO", "[PHASE6] Armed chain hook '%s' (phase=%d, handle=%llu)",
                        sym_name, static_cast<int>(phase), static_cast<unsigned long long>(h));
        } else {
            logger_logf("WARN", "[PHASE6] Failed to arm chain hook '%s' (status=%d)", sym_name, static_cast<int>(st));
        }
    };

    arm("world.entity_mgr_insert", NM_HOOK_PHASE_POST, &hook_entity_mgr_insert_post);
    arm("world.entity_mgr_remove", NM_HOOK_PHASE_PRE,  &hook_entity_mgr_remove_pre);
    arm("stats.notify_listeners",  NM_HOOK_PHASE_POST, &hook_stats_notify_listeners_post);
    arm("world.camera_ctrl_update", NM_HOOK_PHASE_POST, &hook_camera_ctrl_update_post);
#else
    (void)hooks;
#endif
}

void Phase6Services::reset(HookEngine* hooks) {
    if (hooks) {
        for (nm_hook_handle_t h : installed_handles_) {
            (void)hooks->remove(h);
        }
    }
    installed_handles_.clear();
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        g_entity_lc_cb = nullptr;
        g_entity_lc_ud = nullptr;
        g_stat_changed_cb = nullptr;
        g_stat_changed_ud = nullptr;
    }
    g_has_entity_lc_cb.store(false, std::memory_order_release);
    g_has_stat_changed_cb.store(false, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_cam_ov_mutex);
        std::memset(&g_cam_ov, 0, sizeof(g_cam_ov));
    }
    g_has_cam_ov.store(false, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_stats_cache_mutex);
        g_stats_to_entity_cache.clear();
    }
    build_id_ = NM_BUILD_UNKNOWN;
    image_base_ = 0;
    allocator_ = nullptr;
    g_p6_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_p6_image_base.store(0, std::memory_order_release);
}

// ============================================================================
// UI Control Completeness (ABI 0.9.0)
// ============================================================================

nm_status_t Phase6Services::ui_scrollable_set_range(void* ctrl, float min_offset, float max_offset) const {
    if (!ctrl || !std::isfinite(min_offset) || !std::isfinite(max_offset) || max_offset < min_offset) {
        return NM_ERR_INVALID_ARG;
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_range = sym_addr_p6(build_id_, image_base_, "ui.scrollbar_set_range");
    const uint64_t fn_upd   = sym_addr_p6(build_id_, image_base_, "ui.scrollable_frame_update_layout");
    if (fn_range == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint64_t      fn_range;
        uint64_t      fn_upd;
        uint64_t      mn;
        uint64_t      mx;
    } ctx{
        build_id_, ctrl, fn_range, fn_upd,
        (min_offset > 0.0f) ? static_cast<uint64_t>(min_offset) : 0ull,
        (max_offset > 0.0f) ? static_cast<uint64_t>(max_offset) : 0ull,
    };
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* v_sb = nullptr;
        if (!read_mem_p6(c->ctrl, off_or_p6(c->bid, "ui.scrollable_frame.v_scrollbar", 0x2E8u), v_sb)) return -1;
        if (!v_sb) return -2;
        using SetRangeFn = void(NM_CALL*)(void*, uint64_t, uint64_t);
        reinterpret_cast<SetRangeFn>(static_cast<uintptr_t>(c->fn_range))(v_sb, c->mn, c->mx);
        if (c->fn_upd != 0) {
            using UpdFn = void(NM_CALL*)(void*);
            reinterpret_cast<UpdFn>(static_cast<uintptr_t>(c->fn_upd))(c->ctrl);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_scrollable_update_bounds(void* ctrl) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_bounds = sym_addr_p6(build_id_, image_base_, "ui.scrollable_frame_update_bounds");
    if (fn_bounds == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx { void* ctrl; uint64_t fn_bounds; } ctx{ctrl, fn_bounds};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ctrl, 0x2F8u)) return -1;
        using UpdFn = void(NM_CALL*)(void*);
        reinterpret_cast<UpdFn>(static_cast<uintptr_t>(c->fn_bounds))(c->ctrl);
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

nm_status_t Phase6Services::ui_tab_container_clear_tabs(void* ctrl) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_clear = sym_addr_p6(build_id_, image_base_, "ui.tab_container_clear_tabs");
    if (fn_clear == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx { void* ctrl; uint64_t fn_clear; } ctx{ctrl, fn_clear};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ctrl, 0x330u)) return -1;
        using ClearFn = void(NM_CALL*)(void*);
        reinterpret_cast<ClearFn>(static_cast<uintptr_t>(c->fn_clear))(c->ctrl);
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

nm_status_t Phase6Services::ui_combobox_get_selected_text(
    void*   ctrl,
    char*   out_utf8,
    size_t  capacity,
    size_t* out_len) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
    if (out_len) *out_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_get = sym_addr_p6(build_id_, image_base_, "ui.combobox_get_selected_text");
    if (fn_get == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        uint64_t      fn_get;
        std::string   text;
    } ctx{build_id_, image_base_, ctrl, fn_get, {}};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ctrl, 0x670u)) return -1;
        alignas(16) MsvcWString16 out_ws{};
        std::memset(&out_ws, 0, sizeof(out_ws));
        out_ws.cap = 7u;
        using GetSelTextFn = MsvcWString16*(NM_CALL*)(void*, MsvcWString16*);
        reinterpret_cast<GetSelTextFn>(static_cast<uintptr_t>(c->fn_get))(c->ctrl, &out_ws);
        c->text = read_msvc_ws16_safe(&out_ws);
        destroy_msvc_ws_p6(c->bid, c->base, out_ws);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    return write_utf8_out_p6(ctx.text, out_utf8, capacity, out_len);
#else
    (void)out_utf8;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_set_auto_width(void* ctrl, int32_t enabled) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        void*         ctrl;
        uint8_t       en;
    } ctx{build_id_, ctrl, static_cast<uint8_t>(enabled ? 1u : 0u)};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        const size_t layout_off = off_or_p6(c->bid, "ui.control.layout", 0x220u);
        void* layout = static_cast<uint8_t*>(c->ctrl) + layout_off;
        void** lvt = nullptr;
        if (!read_mem_p6(layout, 0, lvt) || !lvt || !ptr_readable_p6(lvt, 3 * sizeof(void*)) || !lvt[2]) {
            return -1;
        }
        using SetAutoWidthFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<SetAutoWidthFn>(lvt[2])(layout, c->en);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)enabled;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_label_set_color(void* label_ctrl, uint32_t rgba) const {
    if (!label_ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        uint32_t      rgba;
    } ctx{build_id_, image_base_, label_ctrl, rgba};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        const size_t text_off = off_or_p6(c->bid, "ui.label.text_interface", 0x298u);
        void* sub = static_cast<uint8_t*>(c->ctrl) + text_off;
        void** svt = nullptr;
        if (!read_mem_p6(sub, 0, svt) || !svt || !ptr_readable_p6(svt, 3 * sizeof(void*)) || !svt[1] || !svt[2]) {
            return -1;
        }
        // Read current text via Label+0x298 vtable[1] (GetText -> WStringView16).
        WStringView16 wsv{nullptr, 0};
        using GetTextFn = WStringView16*(NM_CALL*)(void*, WStringView16*);
        reinterpret_cast<GetTextFn>(svt[1])(sub, &wsv);
        std::string current;
        if (wsv.ptr && wsv.len > 0 && wsv.len <= 4096u &&
            ptr_readable_p6(wsv.ptr, static_cast<size_t>(wsv.len) * sizeof(uint16_t))) {
            current = utf16_to_utf8_p6(wsv.ptr, static_cast<size_t>(wsv.len));
        }
        const std::string plain = Phase6Services::strip_rgb_markup(current);
        const std::string colored = Phase4Services::format_label_rich_text_color(plain.c_str(), c->rgba);
        const std::wstring wide = utf8_to_wide_p6(colored.c_str());

        alignas(16) MsvcWString16 ws{};
        init_msvc_ws_p6(c->bid, c->base, ws, wide);
        using SetTextFn = void(NM_CALL*)(void*, const void*);
        reinterpret_cast<SetTextFn>(svt[2])(sub, &ws);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : ((st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION);
#else
    (void)rgba;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_get_text(void* ctrl, char* out_utf8, size_t capacity, size_t* out_len) const {
    if (!ctrl) return NM_ERR_INVALID_ARG;
    if (out_len) *out_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        std::string   text;
    } ctx{build_id_, image_base_, ctrl, {}};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint64_t vt = 0;
        if (!read_mem_p6(c->ctrl, 0, vt) || vt == 0) return -1;
        const uint64_t rva = (vt >= c->base) ? (vt - c->base) : 0ull;
        const nm_ui_control_kind_t kind = Phase6Services::classify_vtable_rva(c->bid, rva);

        // TextBox (or any text input via vtable[6] AsTextInput): MsvcWString at +0x338.
        bool is_textbox = (kind == NM_UI_CTRL_TEXTBOX);
        if (!is_textbox) {
            void** vtbl = reinterpret_cast<void**>(static_cast<uintptr_t>(vt));
            if (ptr_readable_p6(vtbl, 7 * sizeof(void*)) && vtbl[6]) {
                using AsTextFn = void*(NM_CALL*)(void*);
                is_textbox = (reinterpret_cast<AsTextFn>(vtbl[6])(c->ctrl) != nullptr);
            }
        }
        if (is_textbox) {
            c->text = read_msvc_ws16_safe(static_cast<const uint8_t*>(c->ctrl) + 0x338u);
            return 0;
        }

        // Button caption interface at +0x3F8 (slot 1 GetText); Label text interface at +0x298 (slot 1 GetText).
        const size_t iface_off = (kind == NM_UI_CTRL_BUTTON)
                                     ? 0x3F8u
                                     : off_or_p6(c->bid, "ui.label.text_interface", 0x298u);
        void* sub = static_cast<uint8_t*>(c->ctrl) + iface_off;
        void** svt = nullptr;
        if (read_mem_p6(sub, 0, svt) && svt && ptr_readable_p6(svt, 2 * sizeof(void*)) && svt[1]) {
            WStringView16 wsv{nullptr, 0};
            using GetTextFn = WStringView16*(NM_CALL*)(void*, WStringView16*);
            reinterpret_cast<GetTextFn>(svt[1])(sub, &wsv);
            if (wsv.ptr && wsv.len > 0 && wsv.len <= 4096u &&
                ptr_readable_p6(wsv.ptr, static_cast<size_t>(wsv.len) * sizeof(uint16_t))) {
                c->text = utf16_to_utf8_p6(wsv.ptr, static_cast<size_t>(wsv.len));
                return 0;
            }
        }
        // Fallback: Label inline MsvcWString at +0x338 (verified in Label+0x298 slot[1] 0x18c2be0: lea rax,[rcx+0xa0]).
        c->text = read_msvc_ws16_safe(static_cast<const uint8_t*>(c->ctrl) + 0x338u);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    return write_utf8_out_p6(ctx.text, out_utf8, capacity, out_len);
#else
    (void)out_utf8;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_classify_control(void* ctrl, int32_t* out_kind) const {
    if (!ctrl || !out_kind) return NM_ERR_INVALID_ARG;
    *out_kind = NM_UI_CTRL_UNKNOWN;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         ctrl;
        int32_t       kind = NM_UI_CTRL_UNKNOWN;
    } ctx{build_id_, image_base_, ctrl, NM_UI_CTRL_UNKNOWN};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        uint64_t vt = 0;
        if (!read_mem_p6(c->ctrl, 0, vt) || vt < c->base) return -1;
        c->kind = static_cast<int32_t>(Phase6Services::classify_vtable_rva(c->bid, vt - c->base));
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_kind = ctx.kind;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_add_child(void* parent_ctrl, void* child_ctrl, int32_t index) const {
    if (!parent_ctrl || !child_ctrl || parent_ctrl == child_ctrl) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_add    = sym_addr_p6(build_id_, image_base_, "ui.add_child");
    const uint64_t fn_detach = sym_addr_p6(build_id_, image_base_, "ui.detach_from_parent");
    if (fn_add == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        void*         parent;
        void*         child;
        int32_t       index;
        uint64_t      fn_add;
        uint64_t      fn_detach;
    } ctx{build_id_, parent_ctrl, child_ctrl, index, fn_add, fn_detach};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        const size_t parent_off = off_or_p6(c->bid, "ui.control.parent", 0x1E0u);
        const size_t cont_off   = off_or_p6(c->bid, "ui.control.children_container", 0xB8u);
        const size_t begin_off  = off_or_p6(c->bid, "ui.control.children_begin", 0xC0u);
        const size_t end_off    = off_or_p6(c->bid, "ui.control.children_end", 0xC8u);

        void* cur_parent = nullptr;
        if (read_mem_p6(c->child, parent_off, cur_parent) && cur_parent != nullptr && c->fn_detach != 0) {
            using DetachFn = void(NM_CALL*)(void*);
            reinterpret_cast<DetachFn>(static_cast<uintptr_t>(c->fn_detach))(c->child);
        }

        uint8_t* cbegin = nullptr;
        uint8_t* cend = nullptr;
        size_t count = 0;
        if (read_mem_p6(c->parent, begin_off, cbegin) && read_mem_p6(c->parent, end_off, cend) &&
            cbegin && cend && cend >= cbegin) {
            count = static_cast<size_t>(cend - cbegin) / sizeof(void*);
        }
        const uint64_t insert_idx =
            (c->index < 0 || static_cast<size_t>(c->index) > count) ? static_cast<uint64_t>(count)
                                                                    : static_cast<uint64_t>(c->index);
        using AddChildFn = void(NM_CALL*)(void*, uint64_t, void*);
        reinterpret_cast<AddChildFn>(static_cast<uintptr_t>(c->fn_add))(
            static_cast<uint8_t*>(c->parent) + cont_off, insert_idx, c->child);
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

nm_status_t Phase6Services::ui_ingame_close_all_panels() const {
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_close = sym_addr_p6(build_id_, image_base_, "ui.ingame_ui_close_all_panels");
    if (fn_close == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx { nm_build_id_t bid; uint64_t base; uint64_t fn_close; } ctx{build_id_, image_base_, fn_close};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        using CloseAllFn = uint8_t(NM_CALL*)(void*, uint8_t);
        (void)reinterpret_cast<CloseAllFn>(static_cast<uintptr_t>(c->fn_close))(lp.ingame_ui, 0u);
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

nm_status_t Phase6Services::ui_split_window_show(
    uint32_t inv_id,
    uint32_t item_id,
    uint32_t max_stack,
    uint16_t flags,
    uint16_t extra) const {
    if (max_stack < 2u) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_show = sym_addr_p6(build_id_, image_base_, "ui.split_window_show");
    if (fn_show == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_show;
        uint32_t      inv_id;
        uint32_t      item_id;
        uint32_t      max_stack;
        uint16_t      flags;
        uint16_t      extra;
    } ctx{build_id_, image_base_, fn_show, inv_id, item_id, max_stack, flags, extra};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        // Verified at 0x14030df85: InGameUI vtable[144] (+0x480) returns SplitWindow*.
        void** vt = nullptr;
        if (!read_mem_p6(lp.ingame_ui, 0, vt) || !vt || !ptr_readable_p6(vt + 144, sizeof(void*)) || !vt[144]) {
            return -2;
        }
        using GetSplitWinFn = void*(NM_CALL*)(void*);
        void* split_win = reinterpret_cast<GetSplitWinFn>(vt[144])(lp.ingame_ui);
        if (!split_win) return -2;
        using ShowFn = void(NM_CALL*)(void*, uint32_t, uint32_t, uint32_t, uint16_t, uint16_t);
        reinterpret_cast<ShowFn>(static_cast<uintptr_t>(c->fn_show))(
            split_win, c->inv_id, c->item_id, c->max_stack, c->flags, c->extra);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)inv_id; (void)item_id; (void)flags; (void)extra;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::ui_inventory_set_cosmetics(int32_t cosmetics_tab) const {
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_set = sym_addr_p6(build_id_, image_base_, "ui.inventory_set_cosmetics");
    if (fn_set == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_set;
        uint8_t       cos;
    } ctx{build_id_, image_base_, fn_set, static_cast<uint8_t>(cosmetics_tab ? 1u : 0u)};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        void* inv_panel = nullptr;
        if (!read_mem_p6(lp.ingame_ui, off_or_p6(c->bid, "ui.ingame_ui.inventory_panel", 0x628u), inv_panel) || !inv_panel) {
            return -2;
        }
        using SetCosFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<SetCosFn>(static_cast<uintptr_t>(c->fn_set))(inv_panel, c->cos);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)cosmetics_tab;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Inventory, Stash & Enriched Item Snapshot
// ============================================================================

nm_status_t Phase6Services::inv_get_info(uint32_t inv_id, nm_inventory_info_t* out_info) const {
    if (!out_info) return NM_ERR_INVALID_ARG;
    std::memset(out_info, 0, sizeof(*out_info));
    out_info->struct_size = sizeof(*out_info);
    out_info->inventory_id = inv_id;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t        bid;
        uint64_t             base;
        uint32_t             inv_id;
        nm_inventory_info_t* out;
    } ctx{build_id_, image_base_, inv_id, out_info};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) return -1;
        SharedPtrRaw sp{};
        if (!lookup_inventory_p6(c->bid, c->base, lp.instance_client, c->inv_id, sp) || !sp.ptr) {
            return -2;
        }
        (void)read_mem_p6(sp.ptr, off_or_p6(c->bid, "items.inventory.inv_type", 0x140u), c->out->inv_type);
        (void)read_mem_p6(sp.ptr, off_or_p6(c->bid, "items.inventory.cols", 0x150u), c->out->cols);
        (void)read_mem_p6(sp.ptr, off_or_p6(c->bid, "items.inventory.rows", 0x154u), c->out->rows);
        uint64_t sz = 0;
        const size_t map_off = off_or_p6(c->bid, "items.inventory.slot_map", 0x188u);
        (void)read_mem_p6(sp.ptr, map_off + 0x08u, sz);
        c->out->item_count = static_cast<uint32_t>(std::min<uint64_t>(sz, 4096ull));
        release_shared_ptr_p6(sp);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::inv_list_items(
    uint32_t            inv_id,
    nm_item_snapshot_t* out_buf,
    uint32_t            capacity,
    uint32_t*           out_count,
    uint32_t*           out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t       bid;
        uint64_t            base;
        uint32_t            inv_id;
        nm_item_snapshot_t* out_buf;
        uint32_t            cap;
        uint32_t            count = 0;
        uint32_t            total = 0;
    } ctx{build_id_, image_base_, inv_id, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) return -1;
        SharedPtrRaw sp{};
        if (!lookup_inventory_p6(c->bid, c->base, lp.instance_client, c->inv_id, sp) || !sp.ptr) {
            return -2;
        }

        const size_t map_off = off_or_p6(c->bid, "items.inventory.slot_map", 0x188u);
        void* head = nullptr;
        uint64_t map_size = 0;
        if (read_mem_p6(sp.ptr, map_off, head) && read_mem_p6(sp.ptr, map_off + 0x08u, map_size) &&
            head && map_size > 0 && map_size <= 4096u) {
            void* root = nullptr;
            if (read_mem_p6(head, 0x08u, root) && root && root != head) {
                // Iterative in-order RB-tree traversal (fixed stack -> SEH safe).
                void* stack[64];
                size_t top = 0;
                void* cur = root;
                size_t visited = 0;
                while ((cur != nullptr && cur != head) || top > 0) {
                    while (cur != nullptr && cur != head && top < 64u) {
                        uint8_t is_nil = 1;
                        if (!read_mem_p6(cur, 0x19u, is_nil) || is_nil != 0) break;
                        stack[top++] = cur;
                        void* left = nullptr;
                        if (!read_mem_p6(cur, 0x00u, left)) break;
                        cur = left;
                    }
                    if (top == 0 || ++visited > 4096u) break;
                    void* node = stack[--top];
                    uint32_t key_item_id = 0;
                    void* slot = nullptr;
                    if (read_mem_p6(node, 0x20u, key_item_id) && read_mem_p6(node, 0x28u, slot) && slot) {
                        void* item_ent = nullptr;
                        int32_t gx = -1;
                        int32_t gy = -1;
                        if (read_mem_p6(slot, 0x00u, item_ent) && item_ent) {
                            (void)read_mem_p6(slot, 0x08u, gx);
                            (void)read_mem_p6(slot, 0x0Cu, gy);
                            if (c->count < c->cap) {
                                nm_item_snapshot_t& dst = c->out_buf[c->count];
                                std::memset(&dst, 0, sizeof(dst));
                                dst.inventory_id = c->inv_id;
                                dst.item_id = key_item_id;
                                dst.grid_x = gx;
                                dst.grid_y = gy;
                                Phase1Services::populate_item_snapshot_unguarded(c->bid, c->base, item_ent, dst);
                                ++c->count;
                            }
                            ++c->total;
                        }
                    }
                    void* right = nullptr;
                    cur = read_mem_p6(node, 0x10u, right) ? right : nullptr;
                }
            }
        }
        release_shared_ptr_p6(sp);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    *out_count = ctx.count;
    *out_total = ctx.total;
    return NM_OK;
#else
    (void)inv_id; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::item_get_extra(void* item_entity, nm_item_extra_t* out_extra) const {
    if (!item_entity || !out_extra) return NM_ERR_INVALID_ARG;
    std::memset(out_extra, 0, sizeof(*out_extra));
    out_extra->struct_size = sizeof(*out_extra);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t    bid;
        uint64_t         base;
        void*            ent;
        nm_item_extra_t* out;
    } ctx{build_id_, image_base_, item_entity, out_extra};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ent, 0x10u)) return -1;

        if (void* base_comp = get_comp_p6(c->bid, c->base, "items.get_base_component", c->ent)) {
            uint8_t flags = 0;
            if (read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.flags", 0xC7u), flags)) {
                c->out->corrupted = (flags & 0x01u) ? 1u : 0u;
                c->out->account_bound = (flags & 0x08u) ? 1u : 0u;
            }
            (void)read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.influences_mask", 0xC6u), c->out->influences_mask);
            void* bs = nullptr;
            if (read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.static_data", 0x10u), bs) && bs) {
                (void)read_mem_p6(bs, off_or_p6(c->bid, "items.base_static.base_hash32", 0x8Cu), c->out->base_hash32);
            }
        }
        if (void* qual_comp = get_comp_p6(c->bid, c->base, "items.get_quality_component", c->ent)) {
            c->out->has_quality = 1u;
            (void)read_mem_p6(qual_comp, off_or_p6(c->bid, "items.quality_comp.quality", 0x18u), c->out->quality);
        }
        if (void* mods_comp = get_comp_p6(c->bid, c->base, "items.get_mods_component", c->ent)) {
            uint8_t deser = 1;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.deserialised", 0x2E2u), deser) && deser == 0) {
                const uint64_t fn_ens = sym_addr_p6(c->bid, c->base, "items.mods_ensure_deserialised");
                if (fn_ens != 0) {
                    using EnsureFn = void(NM_CALL*)(void*);
                    reinterpret_cast<EnsureFn>(static_cast<uintptr_t>(fn_ens))(mods_comp);
                }
            }
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.req_level", 0x2BCu), c->out->req_level);
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.mirrored", 0x2DFu), c->out->mirrored);
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.split", 0x2E0u), c->out->split);
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.foil", 0x2E3u), c->out->foil);
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.synthesised", 0x2E5u), c->out->synthesised);
        }
        if (void* sock_comp = get_comp_p6(c->bid, c->base, "items.get_sockets_component", c->ent)) {
            c->out->has_sockets = 1u;
            const uint64_t fn_cnt = sym_addr_p6(c->bid, c->base, "items.sockets_get_count");
            if (fn_cnt != 0) {
                using SockCntFn = uint32_t(NM_CALL*)(void*);
                c->out->socket_count = reinterpret_cast<SockCntFn>(static_cast<uintptr_t>(fn_cnt))(sock_comp);
            }
        }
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

nm_status_t Phase6Services::stash_list_tabs(
    uint32_t             stash_mode,
    nm_stash_tab_info_t* out_buf,
    uint32_t             capacity,
    uint32_t*            out_count,
    uint32_t*            out_total) const {
    if (!out_count || !out_total || stash_mode > 2u) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t        bid;
        uint64_t             base;
        uint32_t             mode;
        nm_stash_tab_info_t* out_buf;
        uint32_t             cap;
        uint32_t             count = 0;
        uint32_t             total = 0;
        nm_status_t          status = NM_OK;
    } ctx{build_id_, image_base_, stash_mode, out_buf, capacity, 0, 0, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }

        void* vec_ptr = nullptr;
        const uint64_t fn_list = sym_addr_p6(c->bid, c->base, "ui.stash_get_tab_list");
        if (fn_list != 0) {
            using GetListFn = void*(NM_CALL*)(void*, uint8_t);
            vec_ptr = reinterpret_cast<GetListFn>(static_cast<uintptr_t>(fn_list))(
                lp.instance_client, static_cast<uint8_t>(c->mode));
        } else {
            const size_t vec_off = (c->mode == 0u)
                                       ? off_or_p6(c->bid, "ui.instance_client.personal_stash_tabs", 0xC498u)
                                       : ((c->mode == 1u)
                                              ? off_or_p6(c->bid, "ui.instance_client.guild_stash_tabs", 0xC4B0u)
                                              : off_or_p6(c->bid, "ui.instance_client.trade_stash_tabs", 0xC4C8u));
            vec_ptr = static_cast<uint8_t*>(lp.instance_client) + vec_off;
        }
        const uint8_t* vbegin = nullptr;
        const uint8_t* vend = nullptr;
        if (!vec_ptr || !read_mem_p6(vec_ptr, 0x00u, vbegin) || !read_mem_p6(vec_ptr, 0x08u, vend)) {
            c->status = NM_ERR_GAME_EXCEPTION;
            return -2;
        }
        c->status = Phase6Services::parse_stash_tab_info_buffer(
            vbegin, vend, c->mode, c->out_buf, c->cap, &c->count, &c->total);
        return (c->status == NM_OK) ? 0 : -2;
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
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::stash_select_tab(uint32_t stash_mode, uint32_t tab_index) const {
    if (stash_mode > 2u) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_sel = sym_addr_p6(build_id_, image_base_, "ui.tab_container_select");
    if (fn_sel == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      mode;
        uint32_t      idx;
        uint64_t      fn_sel;
    } ctx{build_id_, image_base_, stash_mode, tab_index, fn_sel};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        const size_t panel_off = (c->mode == 0u)
                                     ? off_or_p6(c->bid, "ui.ingame_ui.stash_panel", 0x630u)
                                     : ((c->mode == 1u)
                                            ? off_or_p6(c->bid, "ui.ingame_ui.guild_stash_panel", 0x638u)
                                            : off_or_p6(c->bid, "ui.ingame_ui.trade_stash_panel", 0x640u));
        void* panel = nullptr;
        void* stash_ctrl = nullptr;
        void* tab_cont = nullptr;
        if (!read_mem_p6(lp.ingame_ui, panel_off, panel) || !panel) return -2;
        if (!read_mem_p6(panel, off_or_p6(c->bid, "ui.stash_panel.stash_control", 0x3A8u), stash_ctrl) || !stash_ctrl) return -2;
        if (!read_mem_p6(stash_ctrl, off_or_p6(c->bid, "ui.stash_control.tab_container", 0x3A8u), tab_cont) || !tab_cont) return -2;
        using SelFn = void(NM_CALL*)(void*, uint64_t);
        reinterpret_cast<SelFn>(static_cast<uintptr_t>(c->fn_sel))(tab_cont, static_cast<uint64_t>(c->idx));
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)tab_index;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::stash_get_affinities(
    uint32_t              stash_mode,
    nm_affinity_target_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) const {
    if (!out_count || !out_total || stash_mode > 1u) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t         bid;
        uint64_t              base;
        uint32_t              mode;
        nm_affinity_target_t* out_buf;
        uint32_t              cap;
        uint32_t              count = 0;
        uint32_t              total = 0;
        nm_status_t           status = NM_OK;
    } ctx{build_id_, image_base_, stash_mode, out_buf, capacity, 0, 0, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }
        const size_t map_off = (c->mode == 0u)
                                   ? off_or_p6(c->bid, "items.instance_client.personal_affinity_map", 0xC4E0u)
                                   : off_or_p6(c->bid, "items.instance_client.guild_affinity_map", 0xC520u);
        const uint8_t* umap = static_cast<const uint8_t*>(lp.instance_client) + map_off;
        void* sentinel = nullptr;
        uint64_t sz = 0;
        if (!read_mem_p6(umap, 0x08u, sentinel) || !read_mem_p6(umap, 0x10u, sz)) {
            c->status = NM_ERR_GAME_EXCEPTION;
            return -2;
        }
        c->status = Phase6Services::parse_affinity_unordered_list(
            sentinel, sz, c->out_buf, c->cap, &c->count, &c->total);
        return (c->status == NM_OK) ? 0 : -2;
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
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Enriched WorldEntity, WorldLabel & Entity Lifecycle
// ============================================================================

nm_status_t Phase6Services::world_get_entity_extra(uint32_t entity_id, nm_world_entity_extra_t* out_extra) const {
    if (!out_extra) return NM_ERR_INVALID_ARG;
    std::memset(out_extra, 0, sizeof(*out_extra));
    out_extra->struct_size = sizeof(*out_extra);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t            bid;
        uint64_t                 base;
        uint32_t                 eid;
        nm_world_entity_extra_t* out;
    } ctx{build_id_, image_base_, entity_id, out_extra};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;

        (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.id", 0x88u), c->out->entity_id);
        (void)read_mem_p6(lp.client_world, off_or_p6(c->bid, "world.client_world.tile_hash", 0x114u), c->out->tile_hash);

        void* pos = nullptr;
        (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) pos = get_comp_p6(c->bid, c->base, "components.get_positioned", ent);
        if (pos) {
            (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.team_flags", 0x1E0u), c->out->team_flags);
            (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.rotation", 0x29Cu), c->out->rotation);
        }
        if (void* rend = get_comp_p6(c->bid, c->base, "components.get_render", ent)) {
            float b[3] = {};
            if (read_mem_p6(rend, off_or_p6(c->bid, "components.render.bounds", 0x12Cu), b)) {
                c->out->bounds_x = b[0];
                c->out->bounds_y = b[1];
                c->out->bounds_z = b[2];
            }
            const std::string rname = read_msvc_ws16_safe(
                static_cast<const uint8_t*>(rend) + off_or_p6(c->bid, "components.render.name", 0x148u));
            copy_utf8_fixed_p6(c->out->render_name, sizeof(c->out->render_name), rname);
        }
        if (void* targ = get_comp_p6(c->bid, c->base, "components.get_targetable", ent)) {
            uint8_t hov = 0;
            if (read_mem_p6(targ, off_or_p6(c->bid, "components.targetable.is_hovered", 0x52u), hov)) {
                c->out->is_hovered = hov ? 1u : 0u;
            }
        }
        if (void* chest = get_comp_p6(c->bid, c->base, "components.get_chest", ent)) {
            uint8_t sb = 0, lk = 0, ds = 0;
            (void)read_mem_p6(chest, off_or_p6(c->bid, "components.chest.is_strongbox", 0x16Bu), sb);
            (void)read_mem_p6(chest, off_or_p6(c->bid, "components.chest.is_locked", 0x16Au), lk);
            (void)read_mem_p6(chest, off_or_p6(c->bid, "components.chest.is_destroyed", 0x169u), ds);
            c->out->is_strongbox = sb ? 1u : 0u;
            c->out->is_locked = lk ? 1u : 0u;
            c->out->is_destroyed = ds ? 1u : 0u;
        }
        if (void* trans = get_comp_p6(c->bid, c->base, "components.get_transitionable", ent)) {
            c->out->has_transitionable = 1u;
            (void)read_mem_p6(trans, off_or_p6(c->bid, "components.transitionable.current_state", 0x121u), c->out->transitionable_state);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_get_label_state(nm_world_label_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t           bid;
        uint64_t                base;
        nm_world_label_state_t* out;
    } ctx{build_id_, image_base_, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        void* wlm = nullptr;
        if (!read_mem_p6(lp.ingame_ui, off_or_p6(c->bid, "ui.ingame_ui.world_label_mgr", 0x6E8u), wlm) || !wlm) {
            return -2;
        }
        (void)read_mem_p6(wlm, off_or_p6(c->bid, "ui.world_label_mgr.hovered_label", 0x4D0u), c->out->hovered_label_ptr);
        (void)read_mem_p6(wlm, off_or_p6(c->bid, "ui.world_label_mgr.hovered_entity", 0x4D8u), c->out->hovered_entity_ptr);
        uint8_t hi = 0;
        if (read_mem_p6(wlm, off_or_p6(c->bid, "ui.world_label_mgr.always_highlight_toggle", 0x6B8u), hi)) {
            c->out->always_highlight_toggle = hi ? 1u : 0u;
        }
        if (c->out->hovered_entity_ptr) {
            (void)read_mem_p6(c->out->hovered_entity_ptr, off_or_p6(c->bid, "world.entity.id", 0x88u), c->out->hovered_entity_id);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_set_entity_lifecycle_callback(nm_entity_lifecycle_callback_t cb, void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        g_entity_lc_cb = cb;
        g_entity_lc_ud = cb ? user_data : nullptr;
    }
    g_has_entity_lc_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

// ============================================================================
// Extended Screens Panel Handles & Local Chat Append (#14)
// ============================================================================

nm_status_t Phase6Services::screens_get_panel_handles(nm_screens_panels_ex_t* out_panels) const {
    if (!out_panels) return NM_ERR_INVALID_ARG;
    std::memset(out_panels, 0, sizeof(*out_panels));
    out_panels->struct_size = sizeof(*out_panels);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t           bid;
        uint64_t                base;
        nm_screens_panels_ex_t* out;
    } ctx{build_id_, image_base_, out_panels};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        auto* o = c->out;

        if (lp.escape_state) {
            void* esc_iface = nullptr;
            const size_t esc_iface_off = off_or_p6(c->bid, "ui.escape_state.escape_menu_iface", 0x7B0u);
            const size_t esc_menu_off  = off_or_p6(c->bid, "ui.escape_menu.iface_offset", 0x298u);
            if (read_mem_p6(lp.escape_state, esc_iface_off, esc_iface) && esc_iface &&
                reinterpret_cast<uintptr_t>(esc_iface) > esc_menu_off) {
                void* esc_menu = static_cast<uint8_t*>(esc_iface) - esc_menu_off;
                if (ptr_readable_p6(esc_menu, esc_menu_off + sizeof(void*))) {
                    o->escape_menu_panel = esc_menu;
                    if (ctrl_is_visible_p6(c->bid, c->base, esc_menu)) {
                        o->visible_panels |= NM_PANEL_ESCAPE_MENU;
                    }
                }
            }
        }

        if (!lp.ingame_ui) return 0;
        void* hud = lp.ingame_ui;
        if (ctrl_is_visible_p6(c->bid, c->base, hud)) o->visible_panels |= NM_PANEL_HUD;

        void* inv = nullptr;
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.inventory_panel", 0x628u), inv) && inv) {
            void* cos = nullptr;
            (void)read_mem_p6(inv, off_or_p6(c->bid, "ui.inventory_panel.cosmetics_tab_container", 0x520u), cos);
            o->cosmetics_panel = cos;
            if (ctrl_is_visible_p6(c->bid, c->base, inv)) {
                o->visible_panels |= NM_PANEL_INVENTORY;
                if (cos && ctrl_is_visible_p6(c->bid, c->base, cos)) {
                    o->visible_panels |= NM_PANEL_COSMETICS;
                }
            }
        }
        void* passive = nullptr;
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.passive_panel", 0x650u), passive) &&
            passive && ctrl_is_visible_p6(c->bid, c->base, passive)) {
            o->visible_panels |= NM_PANEL_PASSIVE_TREE;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.atlas_passive_panel", 0x668u), o->atlas_passive_panel) &&
            o->atlas_passive_panel && ctrl_is_visible_p6(c->bid, c->base, o->atlas_passive_panel)) {
            o->visible_panels |= NM_PANEL_ATLAS_TREE;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.npc_dialogue", 0x790u), o->npc_dialogue_panel) &&
            o->npc_dialogue_panel && ctrl_is_visible_p6(c->bid, c->base, o->npc_dialogue_panel)) {
            o->visible_panels |= NM_PANEL_NPC_DIALOGUE;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.player_trade", 0x7C0u), o->player_trade_panel) &&
            o->player_trade_panel && ctrl_is_visible_p6(c->bid, c->base, o->player_trade_panel)) {
            o->visible_panels |= NM_PANEL_PLAYER_TRADE;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.vendor_buy", 0x7B8u), o->vendor_buy_panel) &&
            o->vendor_buy_panel && ctrl_is_visible_p6(c->bid, c->base, o->vendor_buy_panel)) {
            o->visible_panels |= NM_PANEL_VENDOR_BUY;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.vendor_sell", 0x7C8u), o->vendor_sell_panel) &&
            o->vendor_sell_panel && ctrl_is_visible_p6(c->bid, c->base, o->vendor_sell_panel)) {
            o->visible_panels |= NM_PANEL_VENDOR_SELL;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.map_view", 0x6E0u), o->minimap_panel) &&
            o->minimap_panel && ctrl_is_visible_p6(c->bid, c->base, o->minimap_panel)) {
            o->visible_panels |= NM_PANEL_MINIMAP;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.active_left_panel", 0x608u), o->left_side_panel) &&
            o->left_side_panel && ctrl_is_visible_p6(c->bid, c->base, o->left_side_panel)) {
            o->visible_panels |= NM_PANEL_LEFT_SIDE;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.active_right_panel", 0x610u), o->right_side_panel) &&
            o->right_side_panel && ctrl_is_visible_p6(c->bid, c->base, o->right_side_panel)) {
            o->visible_panels |= NM_PANEL_RIGHT_SIDE;
        }
        void* p_stash = nullptr;
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.stash_panel", 0x630u), p_stash) &&
            p_stash && ctrl_is_visible_p6(c->bid, c->base, p_stash)) {
            o->visible_panels |= NM_PANEL_STASH;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.guild_stash_panel", 0x638u), o->guild_stash_panel) &&
            o->guild_stash_panel && ctrl_is_visible_p6(c->bid, c->base, o->guild_stash_panel)) {
            o->visible_panels |= NM_PANEL_GUILD_STASH;
        }
        if (read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.trade_stash_panel", 0x640u), o->trade_stash_panel) &&
            o->trade_stash_panel && ctrl_is_visible_p6(c->bid, c->base, o->trade_stash_panel)) {
            o->visible_panels |= NM_PANEL_TRADE_STASH;
        }
        (void)read_mem_p6(hud, off_or_p6(c->bid, "ui.ingame_ui.chat_box", 0x540u), o->chat_box_panel);
        return 0;
    };
    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, nullptr, &ex);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::chat_add_local(
    const char* sender_utf8,
    const char* text_utf8,
    uint32_t    argb_color) const {
    if (!text_utf8 || text_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_add = sym_addr_p6(build_id_, image_base_, "ui.chat_box_add_message");
    if (fn_add == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_add;
        std::wstring  sender_w;
        std::wstring  text_w;
        uint32_t      argb;
    } ctx{
        build_id_, image_base_, fn_add,
        (sender_utf8 && sender_utf8[0] != '\0') ? utf8_to_wide_p6(sender_utf8) : std::wstring{},
        utf8_to_wide_p6(text_utf8),
        argb_color,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        void* chat_box = nullptr;
        if (!read_mem_p6(lp.ingame_ui, off_or_p6(c->bid, "ui.ingame_ui.chat_box", 0x540u), chat_box) || !chat_box) {
            return -2;
        }
        // Verified #18: void ChatBox::AddMessage(void* chatBox, uint32_t channel, const WStringView* sender,
        //                                        const WStringView* text, uint8_t bypassFilter, uint32_t argbColor)
        // channel MUST be < 7 (0 = local/system), bypassFilter = 1, 0 network traffic.
        const WStringView16 sender_v{
            reinterpret_cast<const uint16_t*>(c->sender_w.c_str()),
            static_cast<uint64_t>(c->sender_w.size()),
        };
        const WStringView16 text_v{
            reinterpret_cast<const uint16_t*>(c->text_w.c_str()),
            static_cast<uint64_t>(c->text_w.size()),
        };
        using AddMsgFn = void(NM_CALL*)(void*, uint32_t, const WStringView16*, const WStringView16*, uint8_t, uint32_t);
        reinterpret_cast<AddMsgFn>(static_cast<uintptr_t>(c->fn_add))(
            chat_box, 0u, &sender_v, &text_v, 1u, c->argb);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)sender_utf8; (void)argb_color;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Extended Camera State & Overrides
// ============================================================================

nm_status_t Phase6Services::camera_get_state_ex(nm_camera_state_ex_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t         bid;
        uint64_t              base;
        nm_camera_state_ex_t* out;
    } ctx{build_id_, image_base_, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.camera_ctrl || !ptr_readable_p6(lp.camera_ctrl, 0x4D0u)) return -1;
        auto* ctrl = static_cast<const uint8_t*>(lp.camera_ctrl);
        (void)read_mem_p6(ctrl, off_or_p6(c->bid, "world.camera_ctrl.offset", 0x45Cu), c->out->offset);
        (void)read_mem_p6(ctrl, off_or_p6(c->bid, "world.camera_ctrl.z_rotation", 0x46Cu), c->out->z_rotation);
        (void)read_mem_p6(ctrl, off_or_p6(c->bid, "world.camera_ctrl.focus_world", 0x478u), c->out->focus_world);

        const uint8_t* cam = ctrl + off_or_p6(c->bid, "world.camera_ctrl.camera", 0xA8u);
        (void)read_mem_p6(cam, off_or_p6(c->bid, "world.camera.near_plane", 0x260u), c->out->near_plane);
        (void)read_mem_p6(cam, off_or_p6(c->bid, "world.camera.far_plane", 0x264u), c->out->far_plane);
        (void)read_mem_p6(cam, off_or_p6(c->bid, "world.camera.view_matrix", 0x2A8u), c->out->view_matrix);
        (void)read_mem_p6(cam, off_or_p6(c->bid, "world.camera.proj_matrix", 0x2E8u), c->out->proj_matrix);
        (void)read_mem_p6(cam, off_or_p6(c->bid, "world.camera.view_no_shake", 0x200u), c->out->view_no_shake);
        c->out->valid = 1u;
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

nm_status_t Phase6Services::camera_set_overrides(const nm_camera_override_t* overrides) {
    if (!overrides || overrides->mask == 0u) {
        {
            std::lock_guard<std::mutex> lock(g_cam_ov_mutex);
            std::memset(&g_cam_ov, 0, sizeof(g_cam_ov));
            g_cam_ov.struct_size = sizeof(g_cam_ov);
        }
        g_has_cam_ov.store(false, std::memory_order_release);
        return NM_OK;
    }
    if (overrides->struct_size != 0u && overrides->struct_size != sizeof(nm_camera_override_t)) {
        return NM_ERR_INVALID_ARG;
    }
    if ((overrides->mask & NM_CAM_OVERRIDE_Z_ROTATION) != 0u && !std::isfinite(overrides->z_rotation)) {
        return NM_ERR_INVALID_ARG;
    }
    if ((overrides->mask & NM_CAM_OVERRIDE_OFFSET) != 0u &&
        (!std::isfinite(overrides->offset_x) || !std::isfinite(overrides->offset_y) || !std::isfinite(overrides->offset_z))) {
        return NM_ERR_INVALID_ARG;
    }
    {
        std::lock_guard<std::mutex> lock(g_cam_ov_mutex);
        g_cam_ov = *overrides;
        g_cam_ov.struct_size = sizeof(g_cam_ov);
    }
    g_has_cam_ov.store(true, std::memory_order_release);
    return NM_OK;
}

// ============================================================================
// Extended Item Filter
// ============================================================================

nm_status_t Phase6Services::filter_list_installed(
    nm_item_filter_entry_t* out_buf,
    uint32_t                capacity,
    uint32_t*               out_count,
    uint32_t*               out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    if (capacity > 0 && !out_buf) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t           bid;
        uint64_t                base;
        nm_item_filter_entry_t* out_buf;
        uint32_t                cap;
        uint32_t                count = 0;
        uint32_t                total = 0;
    } ctx{build_id_, image_base_, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* opt = resolve_options_p6(c->bid, c->base);
        if (!opt) return -1;
        void* mgr = nullptr;
        if (!read_mem_p6(opt, off_or_p6(c->bid, "items.options.filter_mgr", 0x548u), mgr) || !mgr) return -1;

        uint32_t active_kind = 0;
        (void)read_mem_p6(opt, off_or_p6(c->bid, "items.options.filter_kind", 0x510u), active_kind);
        void* active_entry = nullptr;
        const uint64_t fn_sel = sym_addr_p6(c->bid, c->base, "items.filter_get_selected_entry");
        if (fn_sel != 0) {
            using GetSelFn = void*(NM_CALL*)(void*, uint8_t);
            active_entry = reinterpret_cast<GetSelFn>(static_cast<uintptr_t>(fn_sel))(mgr, active_kind == 2u ? 1u : 0u);
        }

        const uint8_t* begin = nullptr;
        const uint8_t* end = nullptr;
        if (!read_mem_p6(mgr, off_or_p6(c->bid, "items.filter_mgr.entries_begin", 0x140u), begin) ||
            !read_mem_p6(mgr, off_or_p6(c->bid, "items.filter_mgr.entries_end", 0x148u), end) ||
            !begin || !end || end < begin) {
            return 0;
        }
        constexpr size_t kEntryStride = 0xD0u;
        const size_t n = std::min<size_t>(static_cast<size_t>(end - begin) / kEntryStride, 512u);
        if (n > 0 && !ptr_readable_p6(begin, n * kEntryStride)) return -2;

        for (size_t i = 0; i < n; ++i) {
            const uint8_t* e = begin + i * kEntryStride;
            if (c->count < c->cap) {
                auto& dst = c->out_buf[c->count];
                std::memset(&dst, 0, sizeof(dst));
                dst.struct_size = sizeof(dst);
                dst.index = static_cast<uint32_t>(i);
                (void)read_mem_p6(e, 0xA0u, dst.filter_kind);
                uint8_t is_local = 0;
                (void)read_mem_p6(e, 0xC8u, is_local);
                dst.is_online = (is_local == 0u) ? 1u : 0u;
                dst.is_active = (e == active_entry) ? 1u : 0u;
                const std::string name = read_msvc_ws16_safe(e + 0x20u);
                const std::string src_path = read_msvc_ws16_safe(e + 0x00u);
                copy_utf8_fixed_p6(dst.name, sizeof(dst.name), name);
                copy_utf8_fixed_p6(dst.path, sizeof(dst.path), src_path.empty() ? name : src_path);
                ++c->count;
            }
            ++c->total;
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    *out_count = ctx.count;
    *out_total = ctx.total;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::filter_select(const char* name_or_path_utf8, uint32_t filter_kind) const {
    if (!name_or_path_utf8 || name_or_path_utf8[0] == '\0' || filter_kind > 2u) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_apply = sym_addr_p6(build_id_, image_base_, "items.filter_select_apply");
    if (fn_apply == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_apply;
        std::string   target;
        uint32_t      kind;
    } ctx{build_id_, image_base_, fn_apply, std::string(name_or_path_utf8), filter_kind};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* opt = resolve_options_p6(c->bid, c->base);
        if (!opt) return -1;
        void* mgr = nullptr;
        if (!read_mem_p6(opt, off_or_p6(c->bid, "items.options.filter_mgr", 0x548u), mgr) || !mgr) return -1;

        const uint8_t* begin = nullptr;
        const uint8_t* end = nullptr;
        if (!read_mem_p6(mgr, off_or_p6(c->bid, "items.filter_mgr.entries_begin", 0x140u), begin) ||
            !read_mem_p6(mgr, off_or_p6(c->bid, "items.filter_mgr.entries_end", 0x148u), end) ||
            !begin || !end || end <= begin) {
            return -2;
        }
        constexpr size_t kEntryStride = 0xD0u;
        const size_t n = std::min<size_t>(static_cast<size_t>(end - begin) / kEntryStride, 512u);
        const uint8_t* matched = nullptr;
        for (size_t i = 0; i < n; ++i) {
            const uint8_t* e = begin + i * kEntryStride;
            const std::string ename = read_msvc_ws16_safe(e + 0x20u);
            const std::string epath = read_msvc_ws16_safe(e + 0x00u);
            if (ename == c->target || epath == c->target) {
                matched = e;
                break;
            }
        }
        if (!matched) return -2;

        uint32_t entry_kind = c->kind;
        if (entry_kind == 0u) {
            (void)read_mem_p6(matched, 0xA0u, entry_kind);
        }
        if (entry_kind == 0u) entry_kind = 1u;
        auto* opt_b = static_cast<uint8_t*>(opt);
        std::memcpy(opt_b + off_or_p6(c->bid, "items.options.filter_kind", 0x510u), &entry_kind, sizeof(entry_kind));
        opt_b[off_or_p6(c->bid, "items.options.filter_valid", 0x545u)] = 1u;

        // Update mgr+0x170 active filter name string and invoke items.filter_select_apply(mgr, showMsg=0).
        const std::wstring matched_w = utf8_to_wide_p6(read_msvc_ws16_safe(matched + 0x20u).c_str());
        const uint64_t fn_assign = sym_addr_p6(c->bid, c->base, "runtime.wstring_assign");
        if (fn_assign != 0 && ptr_readable_p6(static_cast<uint8_t*>(mgr) + 0x170u, sizeof(MsvcWString16))) {
            using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
            reinterpret_cast<AssignFn>(static_cast<uintptr_t>(fn_assign))(
                static_cast<uint8_t*>(mgr) + 0x170u, matched_w.c_str(), static_cast<uint64_t>(matched_w.size()));
        }
        using ApplyFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<ApplyFn>(static_cast<uintptr_t>(c->fn_apply))(mgr, 0u);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::filter_parse_and_evaluate(
    const char*              filter_text_utf8,
    uint32_t                 entity_id,
    nm_item_filter_result_t* out_result,
    char*                    out_custom_sound_utf8,
    size_t                   sound_capacity,
    size_t*                  out_sound_len) const {
    if (!filter_text_utf8 || !out_result) return NM_ERR_INVALID_ARG;
    std::memset(out_result, 0, sizeof(*out_result));
    out_result->struct_size = sizeof(*out_result);
    out_result->alert_sound_id = -1;
    out_result->minimap_icon_shape = -1;
    out_result->minimap_icon_color = -1;
    out_result->minimap_icon_size = -1;
    out_result->beam_color = -1;
    if (out_sound_len) *out_sound_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_parse = sym_addr_p6(build_id_, image_base_, "items.filter_parse");
    const uint64_t fn_match = sym_addr_p6(build_id_, image_base_, "items.filter_match");
    const uint64_t fn_dtor_snd = sym_addr_p6(build_id_, image_base_, "items.filter_style_dtor_custom_sounds");
    if (fn_parse == 0 || fn_match == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t            bid;
        uint64_t                 base;
        uint64_t                 fn_parse;
        uint64_t                 fn_match;
        uint64_t                 fn_dtor_snd;
        std::wstring             text_w;
        uint32_t                 eid;
        nm_item_filter_result_t* out;
        std::string              custom_sound;
    } ctx{
        build_id_, image_base_, fn_parse, fn_match, fn_dtor_snd,
        utf8_to_wide_p6(filter_text_utf8), entity_id, out_result, {},
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;

        // If WorldItem entity, unwrap inner ItemEntity at WorldItem+0x28.
        void* item_ent = ent;
        if (void* wi = get_comp_p6(c->bid, c->base, "components.get_world_item", ent)) {
            void* inner = nullptr;
            if (read_mem_p6(wi, off_or_p6(c->bid, "items.world_item.item_entity", 0x28u), inner) && inner) {
                item_ent = inner;
            }
        }

        alignas(16) MsvcWString16 text_ws{};
        init_msvc_ws_p6(c->bid, c->base, text_ws, c->text_w);

        alignas(16) uint8_t parsed_filter[0x60] = {};
        alignas(16) MsvcWString16 err_out{};
        std::memset(&err_out, 0, sizeof(err_out));
        err_out.cap = 7u;

        // Verified at 0xe13a00: ItemFilter* Parse(ItemFilter* out, const std::wstring* text, uint32_t kind, std::wstring* errOut)
        using ParseFn = void*(NM_CALL*)(void*, const void*, uint32_t, void*);
        reinterpret_cast<ParseFn>(static_cast<uintptr_t>(c->fn_parse))(parsed_filter, &text_ws, 1u, &err_out);

        alignas(16) uint8_t style_buf[0x40] = {};
        using MatchFn = uint8_t(NM_CALL*)(const void*, void*, void*);
        (void)reinterpret_cast<MatchFn>(static_cast<uintptr_t>(c->fn_match))(parsed_filter, item_ent, style_buf);

        (void)Phase2Services::extract_item_filter_style(style_buf, -1, *c->out);

        // Read first custom_sounds entry at ItemFilterStyle + 0x28 (std::vector<MsvcWString16>).
        const size_t cs_off = off_or_p6(c->bid, "items.filter_style.custom_sounds", 0x28u);
        const uint8_t* cs_begin = nullptr;
        const uint8_t* cs_end = nullptr;
        if (read_mem_p6(style_buf, cs_off, cs_begin) && read_mem_p6(style_buf, cs_off + 0x08u, cs_end) &&
            cs_begin && cs_end && cs_end >= cs_begin + sizeof(MsvcWString16)) {
            c->custom_sound = read_msvc_ws16_safe(cs_begin);
        }

        if (c->fn_dtor_snd != 0) {
            using DtorSndFn = void(NM_CALL*)(void*);
            reinterpret_cast<DtorSndFn>(static_cast<uintptr_t>(c->fn_dtor_snd))(style_buf + cs_off);
        }
        destroy_msvc_ws_p6(c->bid, c->base, *reinterpret_cast<MsvcWString16*>(parsed_filter + 0x20u));
        destroy_msvc_ws_p6(c->bid, c->base, err_out);
        destroy_msvc_ws_p6(c->bid, c->base, text_ws);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    if (out_custom_sound_utf8 || out_sound_len) {
        return write_utf8_out_p6(ctx.custom_sound, out_custom_sound_utf8, sound_capacity, out_sound_len);
    }
    return NM_OK;
#else
    (void)entity_id; (void)out_custom_sound_utf8; (void)sound_capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::filter_get_world_item_custom_sound(
    uint32_t entity_id,
    char*    out_utf8,
    size_t   capacity,
    size_t*  out_len) const {
    if (!out_utf8 && !out_len) return NM_ERR_INVALID_ARG;
    if (out_len) *out_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      eid;
        std::string   sound;
    } ctx{build_id_, image_base_, entity_id, {}};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* wi = get_comp_p6(c->bid, c->base, "components.get_world_item", ent);
        if (!wi) return -2;
        uint8_t valid = 0;
        if (!read_mem_p6(wi, off_or_p6(c->bid, "items.world_item.filter_style_valid", 0xB0u), valid) || valid == 0) {
            return 0;
        }
        const size_t style_off = off_or_p6(c->bid, "items.world_item.filter_style", 0x70u);
        const size_t cs_off    = off_or_p6(c->bid, "items.filter_style.custom_sounds", 0x28u);
        const uint8_t* cs_begin = nullptr;
        const uint8_t* cs_end = nullptr;
        if (read_mem_p6(wi, style_off + cs_off, cs_begin) &&
            read_mem_p6(wi, style_off + cs_off + 0x08u, cs_end) &&
            cs_begin && cs_end && cs_end >= cs_begin + sizeof(MsvcWString16)) {
            c->sound = read_msvc_ws16_safe(cs_begin);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    return write_utf8_out_p6(ctx.sound, out_utf8, capacity, out_len);
#else
    (void)entity_id; (void)out_utf8; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Live Stats Callback, GEAL Builtins Enumeration & Address Library Lookup
// ============================================================================

nm_status_t Phase6Services::stats_set_changed_callback(nm_stat_changed_callback_t cb, void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        g_stat_changed_cb = cb;
        g_stat_changed_ud = cb ? user_data : nullptr;
    }
    g_has_stat_changed_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase6Services::geal_get_stock_builtin_count(uint32_t* out_count) const {
    if (!out_count) return NM_ERR_INVALID_ARG;
    *out_count = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t list_addr = sym_addr_p6(build_id_, image_base_, "geal.builtin_name_list");
    const uint64_t tbl_addr  = sym_addr_p6(build_id_, image_base_, "geal.builtin_factory_table");
    if (list_addr == 0 && tbl_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        uint64_t list_addr;
        uint64_t tbl_addr;
        uint32_t count = 0;
    } ctx{list_addr, tbl_addr, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (c->list_addr != 0) {
            const auto* tree = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(c->list_addr));
            void* head = nullptr;
            uint64_t sz = 0;
            if (read_mem_p6(tree, 0x00u, head) && read_mem_p6(tree, 0x08u, sz) && head && sz > 0) {
                std::vector<std::string> names;
                if (Phase6Services::enumerate_geal_name_tree(head, sz, names) == NM_OK && !names.empty()) {
                    c->count = static_cast<uint32_t>(names.size());
                    return 0;
                }
            }
        }
        if (c->tbl_addr != 0) {
            const uint8_t* vbegin = nullptr;
            const uint8_t* vend = nullptr;
            const auto* vec = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(c->tbl_addr));
            if (read_mem_p6(vec, 0x00u, vbegin) && read_mem_p6(vec, 0x08u, vend) && vbegin && vend && vend >= vbegin) {
                c->count = static_cast<uint32_t>((vend - vbegin) / 16u);
                return 0;
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, nullptr, &ex);
    if (st != NM_OK) return st;
    *out_count = ctx.count;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::geal_get_stock_builtin_at(
    uint32_t index,
    char*    out_name_utf8,
    size_t   capacity,
    size_t*  out_len) const {
    if (!out_name_utf8 && !out_len) return NM_ERR_INVALID_ARG;
    if (out_len) *out_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t list_addr = sym_addr_p6(build_id_, image_base_, "geal.builtin_name_list");
    const uint64_t tbl_addr  = sym_addr_p6(build_id_, image_base_, "geal.builtin_factory_table");
    if (list_addr == 0 && tbl_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        uint64_t    list_addr;
        uint64_t    tbl_addr;
        uint32_t    index;
        std::string name;
        bool        found = false;
    } ctx{list_addr, tbl_addr, index, {}, false};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (c->list_addr != 0) {
            const auto* tree = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(c->list_addr));
            void* head = nullptr;
            uint64_t sz = 0;
            if (read_mem_p6(tree, 0x00u, head) && read_mem_p6(tree, 0x08u, sz) && head && sz > 0) {
                std::vector<std::string> names;
                if (Phase6Services::enumerate_geal_name_tree(head, sz, names) == NM_OK && !names.empty()) {
                    if (c->index < names.size()) {
                        c->name = names[c->index];
                        c->found = true;
                    }
                    return 0;
                }
            }
        }
        if (c->tbl_addr != 0) {
            const uint8_t* vbegin = nullptr;
            const uint8_t* vend = nullptr;
            const auto* vec = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(c->tbl_addr));
            if (read_mem_p6(vec, 0x00u, vbegin) && read_mem_p6(vec, 0x08u, vend) && vbegin && vend && vend > vbegin) {
                const size_t n = static_cast<size_t>(vend - vbegin) / 16u;
                if (c->index < n) {
                    const wchar_t* wname = nullptr;
                    if (read_mem_p6(vbegin + static_cast<size_t>(c->index) * 16u, 0, wname) && wname) {
                        c->name = read_c_wstr_p6(wname);
                        c->found = true;
                    }
                }
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, nullptr, &ex);
    if (st != NM_OK) return st;
    if (!ctx.found) return NM_ERR_NOT_FOUND;
    return write_utf8_out_p6(ctx.name, out_name_utf8, capacity, out_len);
#else
    (void)index; (void)out_name_utf8; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::lookup_offset(const char* name, uint32_t* out_offset) const {
    if (!name || name[0] == '\0' || !out_offset) return NM_ERR_INVALID_ARG;
    *out_offset = 0;
    const EmbeddedOffset* o = find_offset(build_id_, name);
    if (!o) return NM_ERR_SYMBOL_NOT_FOUND;
    *out_offset = static_cast<uint32_t>(o->offset);
    return NM_OK;
}

nm_status_t Phase6Services::lookup_constant(
    const char* name,
    int64_t*    out_int,
    char*       out_str_utf8,
    size_t      capacity,
    size_t*     out_len,
    int32_t*    out_is_string) const {
    if (!name || name[0] == '\0') return NM_ERR_INVALID_ARG;
    if (out_int) *out_int = 0;
    if (out_len) *out_len = 0;
    if (out_is_string) *out_is_string = 0;

    const EmbeddedConstant* c = find_constant(build_id_, name);
    if (!c) return NM_ERR_SYMBOL_NOT_FOUND;
    if (out_int) *out_int = c->int_value;
    if (out_is_string) *out_is_string = c->is_string ? 1 : 0;
    if (out_str_utf8 || out_len) {
        const std::string sval = c->str_value ? std::string(c->str_value) : std::string{};
        return write_utf8_out_p6(sval, out_str_utf8, capacity, out_len);
    }
    return NM_OK;
}

// ============================================================================
// Deterministic Dispatch & Pure Cross-Platform Unit-Test Helpers
// ============================================================================

void Phase6Services::dispatch_entity_lifecycle(
    int32_t                           event_kind,
    uint32_t                          entity_id,
    const nm_world_entity_snapshot_t* snapshot) {
    fire_entity_lifecycle_guarded(event_kind, entity_id, snapshot);
}

void Phase6Services::dispatch_stat_changed(uint32_t entity_id, int32_t stat_id, int32_t new_value) {
    fire_stat_changed_guarded(entity_id, stat_id, new_value);
}

nm_ui_control_kind_t Phase6Services::classify_vtable_rva(nm_build_id_t build_id, uint64_t vtable_rva) noexcept {
    if (vtable_rva == 0ull || build_id == NM_BUILD_UNKNOWN) return NM_UI_CTRL_UNKNOWN;
    struct VtableEntry {
        const char*          sym;
        nm_ui_control_kind_t kind;
    };
    static constexpr VtableEntry kEntries[] = {
        {"ui.vtable_frame",            NM_UI_CTRL_FRAME},
        {"ui.vtable_label",            NM_UI_CTRL_LABEL},
        {"ui.vtable_button",           NM_UI_CTRL_BUTTON},
        {"ui.vtable_textbox",          NM_UI_CTRL_TEXTBOX},
        {"ui.vtable_checkbox",         NM_UI_CTRL_CHECKBOX},
        {"ui.vtable_picture",          NM_UI_CTRL_PICTURE},
        {"ui.vtable_stack_layout",     NM_UI_CTRL_STACK_LAYOUT},
        {"ui.vtable_scrollable_frame", NM_UI_CTRL_SCROLLABLE_FRAME},
        {"ui.vtable_tab_container",    NM_UI_CTRL_TAB_CONTAINER},
        {"ui.vtable_combobox",         NM_UI_CTRL_COMBOBOX},
        {"ui.vtable_control_listbox",  NM_UI_CTRL_LISTBOX},
        {"ui.vtable_scrollbar",        NM_UI_CTRL_SCROLLBAR},
        {"ui.vtable_flow_layout",      NM_UI_CTRL_FLOW_LAYOUT},
        {"ui.vtable_item_popup",       NM_UI_CTRL_ITEM_POPUP},
        {"ui.vtable_tooltip_bubble",   NM_UI_CTRL_TOOLTIP_BUBBLE},
        {"ui.vtable_world_item_label", NM_UI_CTRL_WORLD_ITEM_LABEL},
    };
    for (const auto& e : kEntries) {
        const EmbeddedSymbol* s = find_symbol(build_id, e.sym);
        if (s && s->rva != 0ull && s->rva == vtable_rva) {
            return e.kind;
        }
    }
    return NM_UI_CTRL_UNKNOWN;
}

std::string Phase6Services::strip_rgb_markup(const std::string& text_utf8) {
    // Strip all "<rgb(...)>{...}" color wrappers produced by format_label_rich_text_color or stock rich labels.
    std::string out;
    out.reserve(text_utf8.size());
    size_t i = 0;
    while (i < text_utf8.size()) {
        if (text_utf8.compare(i, 5, "<rgb(") == 0) {
            const size_t open_brace = text_utf8.find(")>{", i + 5u);
            if (open_brace != std::string::npos) {
                const size_t close_brace = text_utf8.find('}', open_brace + 3u);
                if (close_brace != std::string::npos) {
                    out.append(text_utf8, open_brace + 3u, close_brace - (open_brace + 3u));
                    i = close_brace + 1u;
                    continue;
                }
            }
        }
        out.push_back(text_utf8[i++]);
    }
    return out;
}

bool Phase6Services::get_active_camera_override(nm_camera_override_t& out) noexcept {
    std::memset(&out, 0, sizeof(out));
    if (!g_has_cam_ov.load(std::memory_order_acquire)) return false;
    std::lock_guard<std::mutex> lock(g_cam_ov_mutex);
    out = g_cam_ov;
    return out.mask != 0u;
}

nm_status_t Phase6Services::parse_stash_tab_info_buffer(
    const uint8_t*       vec_begin,
    const uint8_t*       vec_end,
    uint32_t             stash_mode,
    nm_stash_tab_info_t* out_buf,
    uint32_t             capacity,
    uint32_t*            out_count,
    uint32_t*            out_total) noexcept {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
    if (vec_begin == nullptr && vec_end == nullptr) return NM_OK;
    if (!vec_begin || !vec_end || vec_end < vec_begin) return NM_ERR_GAME_EXCEPTION;

    constexpr size_t kStashTabStride = 0x68u;
    const size_t byte_len = static_cast<size_t>(vec_end - vec_begin);
    if ((byte_len % kStashTabStride) != 0u) return NM_ERR_GAME_EXCEPTION;
    const size_t n = byte_len / kStashTabStride;
    if (n > 2048u) return NM_ERR_GAME_EXCEPTION;
    if (byte_len > 0 && !ptr_readable_p6(vec_begin, byte_len)) return NM_ERR_GAME_EXCEPTION;

    const uint32_t eff_cap = (out_buf != nullptr) ? capacity : 0u;
    uint32_t written = 0;
    for (size_t i = 0; i < n; ++i) {
        const uint8_t* e = vec_begin + i * kStashTabStride;
        if (written < eff_cap) {
            auto& dst = out_buf[written++];
            std::memset(&dst, 0, sizeof(dst));
            dst.struct_size = sizeof(dst);
            dst.tab_index = static_cast<uint32_t>(i);
            dst.stash_mode = stash_mode;
            (void)read_mem_p6(e, 0x28u, dst.tab_id);
            (void)read_mem_p6(e, 0x2Cu, dst.colour);
            (void)read_mem_p6(e, 0x34u, dst.stash_type);
            uint16_t pfi = 0xFFFFu;
            (void)read_mem_p6(e, 0x3Au, pfi);
            dst.parent_folder_index = (pfi == 0xFFFFu) ? -1 : static_cast<int32_t>(pfi);
            uint8_t flg = 0;
            (void)read_mem_p6(e, 0x3Du, flg);
            dst.flags = flg;
            const std::string name = read_msvc_ws16_safe(e + 0x08u);
            copy_utf8_fixed_p6(dst.name, sizeof(dst.name), name);
        }
    }
    *out_count = written;
    *out_total = static_cast<uint32_t>(n);
    return NM_OK;
}

nm_status_t Phase6Services::parse_affinity_unordered_list(
    const void*           list_sentinel,
    uint64_t              declared_size,
    nm_affinity_target_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) noexcept {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
    if (!list_sentinel || declared_size == 0u) return NM_OK;
    if (declared_size > 256u) return NM_ERR_GAME_EXCEPTION;

    const void* node = nullptr;
    if (!read_mem_p6(list_sentinel, 0x00u, node)) return NM_ERR_GAME_EXCEPTION;
    const uint32_t eff_cap = (out_buf != nullptr) ? capacity : 0u;
    uint32_t written = 0;
    uint32_t total = 0;
    for (uint64_t step = 0; step < declared_size && node != nullptr && node != list_sentinel; ++step) {
        uint8_t aff_id = 0;
        uint16_t tab_idx = 0;
        const void* next = nullptr;
        if (!read_mem_p6(node, 0x00u, next) ||
            !read_mem_p6(node, 0x10u, aff_id) ||
            !read_mem_p6(node, 0x12u, tab_idx)) {
            break;
        }
        if (written < eff_cap) {
            out_buf[written].tab_index = tab_idx;
            out_buf[written].affinity_id = aff_id;
            out_buf[written].reserved = 0u;
            ++written;
        }
        ++total;
        node = next;
    }
    *out_count = written;
    *out_total = total;
    return NM_OK;
}

nm_status_t Phase6Services::enumerate_geal_name_tree(
    const void*               tree_head,
    uint64_t                  declared_size,
    std::vector<std::string>& out_names) {
    out_names.clear();
    if (!tree_head || declared_size == 0u) return NM_OK;
    if (declared_size > 4096u) return NM_ERR_GAME_EXCEPTION;

    const void* root = nullptr;
    if (!read_mem_p6(tree_head, 0x08u, root) || !root || root == tree_head) return NM_OK;

    // Iterative in-order traversal of MSVC std::map<std::wstring_view, uint32_t> (0x38B nodes).
    // Node layout (verified at 0x1ee84b9): +0x00 left, +0x08 parent, +0x10 right, +0x19 isNil,
    // +0x20 ptr, +0x28 len, +0x30 domain_flags (bit 0 = client-callable: 1=client, 3=shared).
    const void* stack[64];
    size_t top = 0;
    const void* cur = root;
    size_t visited = 0;
    while ((cur != nullptr && cur != tree_head) || top > 0) {
        while (cur != nullptr && cur != tree_head && top < 64u) {
            uint8_t is_nil = 1;
            if (!read_mem_p6(cur, 0x19u, is_nil) || is_nil != 0) break;
            stack[top++] = cur;
            const void* left = nullptr;
            if (!read_mem_p6(cur, 0x00u, left)) break;
            cur = left;
        }
        if (top == 0 || ++visited > 4096u) break;
        const void* node = stack[--top];
        const uint16_t* wptr = nullptr;
        uint64_t wlen = 0;
        uint32_t domain = 0;
        if (read_mem_p6(node, 0x20u, wptr) &&
            read_mem_p6(node, 0x28u, wlen) &&
            read_mem_p6(node, 0x30u, domain)) {
            if ((domain & 0x01u) != 0u && wptr && wlen > 0 && wlen <= 256u &&
                ptr_readable_p6(wptr, static_cast<size_t>(wlen) * sizeof(uint16_t))) {
                out_names.push_back(utf16_to_utf8_p6(wptr, static_cast<size_t>(wlen)));
            }
        }
        const void* right = nullptr;
        cur = read_mem_p6(node, 0x10u, right) ? right : nullptr;
    }
    return NM_OK;
}

} // namespace nativemods
