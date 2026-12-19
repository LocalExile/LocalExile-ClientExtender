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
#include <cwchar>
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
static_assert(sizeof(nm_abi_table_t) >= 1616u, "nm_abi_table_t must preserve Stage 1 prefix (>= 1616 bytes)");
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

static_assert(sizeof(nm_abi_table_t) == 1800u, "nm_abi_table_t must be 1800 bytes (8 + 224*8)");
static_assert(offsetof(nm_abi_table_t, item_get_details) == 8u + 201u * 8u, "Stage 2 Batch 1 starts at slot 201");
static_assert(offsetof(nm_abi_table_t, world_list_entity_buffs) == 8u + 204u * 8u, "Stage 2 Batch 2 starts at slot 204");
static_assert(offsetof(nm_abi_table_t, world_get_player_identity) == 8u + 206u * 8u, "Stage 2 Batch 3 starts at slot 206");
static_assert(offsetof(nm_abi_table_t, world_get_terrain_info) == 8u + 211u * 8u, "Stage 2 Batch 4 starts at slot 211");
static_assert(offsetof(nm_abi_table_t, screens_get_p2_panels) == 8u + 220u * 8u, "Stage 2 Batch 5 starts at slot 220");
static_assert(offsetof(nm_abi_table_t, net_unregister_packet_observer) == 8u + 222u * 8u, "Stage 2 Batch 5 ends at slot 222");
static_assert(offsetof(nm_abi_table_t, files_oodle_decompress) == 8u + 223u * 8u, "ABI 0.9.0 ends at slot 223 (Oodle decompress)");

static_assert(sizeof(nm_item_details_t) == 320u, "nm_item_details_t must be 320 bytes");
static_assert(offsetof(nm_item_details_t, item_name) == 0x90u, "item_details.item_name at +0x90");
static_assert(sizeof(nm_item_mod_t) == 192u, "nm_item_mod_t must be 192 bytes");
static_assert(offsetof(nm_item_mod_t, id) == 0x40u, "item_mod.id at +0x40");
static_assert(offsetof(nm_item_mod_t, name) == 0x80u, "item_mod.name at +0x80");
static_assert(sizeof(nm_item_sockets_t) == 80u, "nm_item_sockets_t must be 80 bytes");
static_assert(offsetof(nm_item_sockets_t, socketed_gems) == 0x20u, "item_sockets.socketed_gems at +0x20");
static_assert(sizeof(nm_buff_info_t) == 240u, "nm_buff_info_t must be 240 bytes");
static_assert(offsetof(nm_buff_info_t, id) == 0x28u, "buff_info.id at +0x28");
static_assert(offsetof(nm_buff_info_t, name) == 0x88u, "buff_info.name at +0x88");
static_assert(sizeof(nm_player_identity_t) == 104u, "nm_player_identity_t must be 104 bytes");
static_assert(offsetof(nm_player_identity_t, character_name) == 0x18u, "player_identity.character_name at +0x18");
static_assert(sizeof(nm_actor_state_t) == 64u, "nm_actor_state_t must be 64 bytes");
static_assert(sizeof(nm_actor_skill_t) == 112u, "nm_actor_skill_t must be 112 bytes");
static_assert(offsetof(nm_actor_skill_t, internal_id) == 0x30u, "actor_skill.internal_id at +0x30");
static_assert(sizeof(nm_deployed_object_t) == 16u, "nm_deployed_object_t must be 16 bytes");
static_assert(sizeof(nm_terrain_info_t) == 40u, "nm_terrain_info_t must be 40 bytes");
static_assert(sizeof(nm_minimap_icon_t) == 112u, "nm_minimap_icon_t must be 112 bytes");
static_assert(offsetof(nm_minimap_icon_t, icon_id) == 0x28u, "minimap_icon.icon_id at +0x28");
static_assert(sizeof(nm_passive_tree_state_t) == 48u, "nm_passive_tree_state_t must be 48 bytes");
static_assert(sizeof(nm_ground_effect_t) == 40u, "nm_ground_effect_t must be 40 bytes");
static_assert(sizeof(nm_screens_panels_p2_t) == 88u, "nm_screens_panels_p2_t must be 88 bytes");
static_assert(offsetof(nm_screens_panels_p2_t, currency_exchange) == 0x40u, "p2_panels.currency_exchange at +0x40");

namespace {

std::mutex                     g_p6_cb_mutex;
nm_entity_lifecycle_callback_t g_entity_lc_cb = nullptr;
void*                          g_entity_lc_ud = nullptr;
nm_stat_changed_callback_t     g_stat_changed_cb = nullptr;
void*                          g_stat_changed_ud = nullptr;
nm_buff_event_callback_t       g_buff_cb = nullptr;
void*                          g_buff_ud = nullptr;
nm_player_lifecycle_callback_t g_player_lc_cb = nullptr;
void*                          g_player_lc_ud = nullptr;

std::atomic<bool>              g_has_entity_lc_cb{false};
std::atomic<bool>              g_has_stat_changed_cb{false};
std::atomic<bool>              g_has_buff_cb{false};
std::atomic<bool>              g_has_player_lc_cb{false};
std::atomic<nm_build_id_t>     g_p6_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>          g_p6_image_base{0};

struct PacketObserverEntry {
    uint64_t                      token = 0;
    uint32_t                      flags = 0;
    nm_packet_observer_callback_t cb = nullptr;
    void*                         user_data = nullptr;
};
std::mutex                       g_pkt_obs_mutex;
std::vector<PacketObserverEntry> g_pkt_obs_entries;
uint64_t                         g_pkt_obs_next_token = 1;
std::atomic<uint32_t>            g_pkt_obs_flags_mask{0u};

#if defined(_WIN32)
constexpr size_t kMaxObservedPacketBytes = 65536u;
struct C2sSendCaptureTls {
    bool     active = false;
    void*    target_stream = nullptr;
    uint16_t opcode = 0;
    uint32_t ruleset_id = 0;
    size_t   len = 0;
    uint8_t  buf[kMaxObservedPacketBytes];
};
thread_local C2sSendCaptureTls g_c2s_capture_tls{};
#endif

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

std::string read_c_wstr16_safe(const uint16_t* ptr) {
    if (!ptr || !ptr_readable_p6(ptr, sizeof(uint16_t))) return {};
    size_t len = 0;
    while (len < 1024u && ptr_readable_p6(ptr + len, sizeof(uint16_t)) && ptr[len] != 0u) {
        ++len;
    }
    return utf16_to_utf8_p6(ptr, len);
}

void fire_buff_event_guarded(
    int32_t               event_kind,
    uint32_t              entity_id,
    uint16_t              instance_id,
    const nm_buff_info_t* buff_or_null) {
    if (!g_has_buff_cb.load(std::memory_order_acquire)) return;
    nm_buff_event_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        cb = g_buff_cb;
        ud = g_buff_ud;
    }
    if (!cb) return;
    struct Ctx {
        nm_buff_event_callback_t cb;
        int32_t                  kind;
        uint32_t                 eid;
        uint16_t                 inst;
        const nm_buff_info_t*    buff;
        void*                    ud;
    } ctx{cb, event_kind, entity_id, instance_id, buff_or_null, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->kind, c->eid, c->inst, c->buff, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void fire_player_lifecycle_guarded(
    int32_t  event_kind,
    uint32_t entity_id,
    uint32_t param0,
    uint32_t param1) {
    if (!g_has_player_lc_cb.load(std::memory_order_acquire)) return;
    nm_player_lifecycle_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        cb = g_player_lc_cb;
        ud = g_player_lc_ud;
    }
    if (!cb) return;
    struct Ctx {
        nm_player_lifecycle_callback_t cb;
        int32_t                        kind;
        uint32_t                       eid;
        uint32_t                       p0;
        uint32_t                       p1;
        void*                          ud;
    } ctx{cb, event_kind, entity_id, param0, param1, ud};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->cb(c->kind, c->eid, c->p0, c->p1, c->ud);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void fire_packet_observed_guarded(
    uint32_t       match_flag,
    int32_t        direction,
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       payload_len) {
    if ((g_pkt_obs_flags_mask.load(std::memory_order_acquire) & match_flag) == 0u) return;
    std::vector<PacketObserverEntry> snapshot;
    {
        std::lock_guard<std::mutex> lock(g_pkt_obs_mutex);
        snapshot.reserve(g_pkt_obs_entries.size());
        for (const auto& e : g_pkt_obs_entries) {
            if ((e.flags & match_flag) != 0u && e.cb != nullptr) {
                snapshot.push_back(e);
            }
        }
    }
    for (const auto& e : snapshot) {
        struct Ctx {
            nm_packet_observer_callback_t cb;
            int32_t                       dir;
            uint16_t                      op;
            uint32_t                      rs_id;
            const uint8_t*                data;
            uint32_t                      len;
            void*                         ud;
        } ctx{e.cb, direction, opcode, ruleset_id, payload, payload_len, e.user_data};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->dir, c->op, c->rs_id, c->data, c->len, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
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
    if (!ctx) return;
    const bool need_cb = g_has_entity_lc_cb.load(std::memory_order_acquire);
    const bool need_cache = g_has_stat_changed_cb.load(std::memory_order_acquire);
    if (!need_cb && !need_cache) return;
    void* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!ent) return;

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
        } else {
            (void)read_mem_p6(c->ent, off_or_p6(c->bid, "world.entity.id", 0x88u), c->snap.entity_id);
        }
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
        if (need_cb) {
            fire_entity_lifecycle_guarded(NM_ENTITY_EVT_SPAWNED, rctx.snap.entity_id, &rctx.snap);
        }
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

void* lookup_component_by_name_p6(nm_build_id_t bid, uint64_t base, void* entity, const char* comp_name) {
    if (!entity || !comp_name) return nullptr;
    const uint64_t get_ot = sym_addr_p6(bid, base, "items.entity_get_object_type");
    if (get_ot == 0) return nullptr;

    using GetOtFn = void*(NM_CALL*)(void*);
    void* obj_type = reinterpret_cast<GetOtFn>(static_cast<uintptr_t>(get_ot))(
        static_cast<uint8_t*>(entity) + 0x08u);
    if (!obj_type || !ptr_readable_p6(obj_type, 0x38u)) return nullptr;

    // [obj_type+0x28]..[obj_type+0x30] is a flat 16B-stride array of { const char* name; int32_t comp_idx; uint32_t pad; }.
    // Scan by strcmp (components.map_lookup 0x157210 hashes raw const char* pointer identity against Game.exe .rdata!).
    const void* table_begin = nullptr;
    const void* table_end = nullptr;
    if (!read_mem_p6(obj_type, 0x28u, table_begin) || !read_mem_p6(obj_type, 0x30u, table_end)) {
        return nullptr;
    }
    const int32_t comp_idx = Phase6Services::find_component_index_in_flat_table(table_begin, table_end, comp_name);
    if (comp_idx < 0) return nullptr;

    void** comp_arr = nullptr;
    if (!read_mem_p6(entity, 0x10u, comp_arr) || !comp_arr ||
        !ptr_readable_p6(comp_arr + comp_idx, sizeof(void*))) {
        return nullptr;
    }
    return comp_arr[comp_idx];
}

uint32_t read_component_owner_entity_id_p6(nm_build_id_t bid, void* comp, void** out_entity = nullptr) {
    if (out_entity) *out_entity = nullptr;
    if (!comp) return 0u;
    void* ent = nullptr;
    if (!read_mem_p6(comp, 0x08u, ent) || !ent) return 0u;
    if (out_entity) *out_entity = ent;
    uint32_t eid = 0u;
    (void)read_mem_p6(ent, off_or_p6(bid, "world.entity.id", 0x88u), eid);
    return eid;
}

bool read_buff_live_p6(
    nm_build_id_t   bid,
    uint64_t        base,
    void*           buffs_comp,
    void*           buff_ptr,
    nm_buff_info_t& out) {
    if (!buff_ptr) return false;
    float rem_override = -1.0f;
    const uint64_t fn_rem = sym_addr_p6(bid, base, "components.buffs_get_remaining_time");
    if (fn_rem != 0 && buffs_comp != nullptr) {
        using GetRemFn = float(NM_CALL*)(void*, void*);
        const float r = reinterpret_cast<GetRemFn>(static_cast<uintptr_t>(fn_rem))(buffs_comp, buff_ptr);
        if (std::isfinite(r) && r >= 0.0f) {
            rem_override = r;
        }
    }
    int32_t charges_override = -1;
    void* handler = nullptr;
    if (read_mem_p6(buff_ptr, off_or_p6(bid, "components.buff.handler", 0x148u), handler) && handler) {
        void** hvt = nullptr;
        if (read_mem_p6(handler, 0, hvt) && hvt && ptr_readable_p6(hvt, 9 * sizeof(void*)) && hvt[8]) {
            using CustomCntFn = int32_t(NM_CALL*)(void*);
            const int32_t custom_c = reinterpret_cast<CustomCntFn>(hvt[8])(handler);
            if (custom_c >= 0) {
                charges_override = custom_c;
            }
        }
    }
    return Phase6Services::parse_buff_record(buff_ptr, rem_override, charges_override, &out);
}

void NM_CALL hook_buffs_add_buff_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_buff_cb.load(std::memory_order_acquire)) return;
    void* buffs_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    const uint16_t inst_id = static_cast<uint16_t>(ctx->args[1] & 0xFFFFu);
    if (!buffs_comp) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        void*          comp;
        uint16_t       inst_id;
        uint32_t       eid = 0;
        bool           has_info = false;
        nm_buff_info_t info{};
    } rctx{bid, base, buffs_comp, inst_id, 0, false, {}};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        c->eid = read_component_owner_entity_id_p6(c->bid, c->comp);
        if (c->eid == 0u) return 0;
        void** begin = nullptr;
        void** end = nullptr;
        if (!read_mem_p6(c->comp, off_or_p6(c->bid, "components.buffs.active_begin", 0x160u), begin) ||
            !read_mem_p6(c->comp, off_or_p6(c->bid, "components.buffs.active_end", 0x168u), end) ||
            !begin || !end || end <= begin) {
            return 0;
        }
        const size_t n = std::min<size_t>(static_cast<size_t>(end - begin), 256u);
        if (!ptr_readable_p6(begin, n * sizeof(void*))) return 0;
        const size_t id_off = off_or_p6(c->bid, "components.buff.instance_id", 0x9Cu);
        for (size_t i = n; i > 0; --i) {
            void* b = begin[i - 1u];
            uint16_t bid_val = 0;
            if (b && read_mem_p6(b, id_off, bid_val) && bid_val == c->inst_id) {
                if (read_buff_live_p6(c->bid, c->base, c->comp, b, c->info)) {
                    c->has_info = true;
                }
                break;
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK && rctx.eid != 0u) {
        fire_buff_event_guarded(NM_BUFF_EVT_ADDED, rctx.eid, inst_id, rctx.has_info ? &rctx.info : nullptr);
    }
}

void NM_CALL hook_buffs_remove_buff_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_buff_cb.load(std::memory_order_acquire)) return;
    void* buffs_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    const uint16_t inst_id = static_cast<uint16_t>(ctx->args[1] & 0xFFFFu);
    if (!buffs_comp) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint32_t eid = read_component_owner_entity_id_p6(bid, buffs_comp);
    if (eid != 0u) {
        fire_buff_event_guarded(NM_BUFF_EVT_REMOVED, eid, inst_id, nullptr);
    }
}

void NM_CALL hook_life_die_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_player_lc_cb.load(std::memory_order_acquire)) return;
    void* life_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    void* killer_ent = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    const uint32_t kind = static_cast<uint32_t>(ctx->args[2] & 0xFFu);
    if (!life_comp) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         life;
        void*         killer;
        uint32_t      eid = 0;
        uint32_t      killer_id = 0;
        bool          is_player = false;
    } rctx{bid, base, life_comp, killer_ent, 0, 0, false};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* ent = nullptr;
        c->eid = read_component_owner_entity_id_p6(c->bid, c->life, &ent);
        if (!ent || c->eid == 0u) return 0;
        if (get_comp_p6(c->bid, c->base, "components.get_player", ent) != nullptr) {
            c->is_player = true;
            if (c->killer) {
                (void)read_mem_p6(c->killer, off_or_p6(c->bid, "world.entity.id", 0x88u), c->killer_id);
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK && rctx.is_player && rctx.eid != 0u) {
        fire_player_lifecycle_guarded(NM_PLAYER_EVT_DIED, rctx.eid, rctx.killer_id, kind);
    }
}

void NM_CALL hook_life_revive_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_player_lc_cb.load(std::memory_order_acquire)) return;
    void* life_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!life_comp) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p6_image_base.load(std::memory_order_acquire);
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         life;
        uint32_t      eid = 0;
        bool          is_player = false;
    } rctx{bid, base, life_comp, 0, false};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* ent = nullptr;
        c->eid = read_component_owner_entity_id_p6(c->bid, c->life, &ent);
        if (ent && c->eid != 0u && get_comp_p6(c->bid, c->base, "components.get_player", ent) != nullptr) {
            c->is_player = true;
        }
        return 0;
    };
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &rctx, nullptr, &ex) == NM_OK && rctx.is_player && rctx.eid != 0u) {
        fire_player_lifecycle_guarded(NM_PLAYER_EVT_RESPAWNED, rctx.eid, 0u, 0u);
    }
}

void NM_CALL hook_player_on_level_up_post(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_has_player_lc_cb.load(std::memory_order_acquire)) return;
    void* player_comp = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (!player_comp) return;

    const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
    const uint32_t eid = read_component_owner_entity_id_p6(bid, player_comp);
    uint8_t new_level = 0;
    (void)read_mem_p6(player_comp, off_or_p6(bid, "components.player.level", 0x1ACu), new_level);
    if (eid != 0u) {
        fire_player_lifecycle_guarded(NM_PLAYER_EVT_LEVEL_UP, eid, static_cast<uint32_t>(new_level), 0u);
    }
}

void NM_CALL hook_socket_send_locked_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx) return;
    const uint32_t mask = g_pkt_obs_flags_mask.load(std::memory_order_acquire);
    if ((mask & (NM_PKT_OBS_C2S_RAW | NM_PKT_OBS_RULESET_C2S)) == 0u) {
        g_c2s_capture_tls.active = false;
        return;
    }
    void* pkt = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1]));
    if (!pkt) return;
    uint16_t opcode = 0;
    if (!read_mem_p6(pkt, 0x08u, opcode)) return;

    // Outside SRW lock! If C->S 0x02CA ruleset observer is subscribed, read fields directly from Packet0x02CA.
    if (opcode == NM_OPCODE_RULESET_C2S && (mask & NM_PKT_OBS_RULESET_C2S) != 0u) {
        const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
        const uint8_t* pdata = nullptr;
        size_t plen = 0;
        uint8_t rs_id = 0;
        if (read_mem_p6(pkt, off_or_p6(bid, "network.packet_0x2ca.payload_data", 0x70u), pdata) &&
            read_mem_p6(pkt, off_or_p6(bid, "network.packet_0x2ca.payload_len", 0x80u), plen) &&
            read_mem_p6(pkt, off_or_p6(bid, "network.packet_0x2ca.ruleset_id", 0x90u), rs_id)) {
            const uint32_t clamped = static_cast<uint32_t>(std::min<size_t>(plen, kMaxObservedPacketBytes));
            if (clamped == 0u || (pdata && ptr_readable_p6(pdata, clamped))) {
                fire_packet_observed_guarded(
                    NM_PKT_OBS_RULESET_C2S, NM_PKT_DIR_C2S, opcode, static_cast<uint32_t>(rs_id),
                    clamped > 0u ? pdata : nullptr, clamped);
            }
        }
    }

    if ((mask & NM_PKT_OBS_C2S_RAW) != 0u) {
        void* inst = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
        void* target_stream = nullptr;
        const nm_build_id_t bid = g_p6_build_id.load(std::memory_order_acquire);
        if (inst) {
            (void)read_mem_p6(inst, off_or_p6(bid, "network.instance_client.socket", 0xC288u), target_stream);
        }
        g_c2s_capture_tls.active = (target_stream != nullptr);
        g_c2s_capture_tls.target_stream = target_stream;
        g_c2s_capture_tls.opcode = opcode;
        g_c2s_capture_tls.ruleset_id = 0u;
        g_c2s_capture_tls.len = 0u;
        if (opcode == NM_OPCODE_RULESET_C2S) {
            uint8_t rs_id = 0;
            if (read_mem_p6(pkt, off_or_p6(bid, "network.packet_0x2ca.ruleset_id", 0x90u), rs_id)) {
                g_c2s_capture_tls.ruleset_id = rs_id;
            }
        }
    } else {
        g_c2s_capture_tls.active = false;
        g_c2s_capture_tls.target_stream = nullptr;
    }
}

void NM_CALL hook_socket_write_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    // SRW lock stream+0x248 IS HELD HERE!
    // Strictly lock-free, allocation-free memcpy into pre-allocated thread-local buffer ONLY.
    if (!ctx || !g_c2s_capture_tls.active) return;
    void* stream = reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0]));
    if (stream != g_c2s_capture_tls.target_stream) return;
    const auto* src = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(ctx->args[1]));
    const size_t n = static_cast<size_t>(ctx->args[2]);
    if (!src || n == 0u) return;
    const size_t avail = kMaxObservedPacketBytes - g_c2s_capture_tls.len;
    if (avail == 0u) return;
    const size_t to_copy = std::min(n, avail);
    std::memcpy(g_c2s_capture_tls.buf + g_c2s_capture_tls.len, src, to_copy);
    g_c2s_capture_tls.len += to_copy;
}

void NM_CALL hook_socket_send_locked_post(nm_hook_context_t* /*ctx*/, void* /*ud*/) {
    // SRW lock stream+0x248 has ALREADY been released before socket_send_locked returns!
    if (!g_c2s_capture_tls.active) return;
    g_c2s_capture_tls.active = false;
    if (g_c2s_capture_tls.len == 0u) return;
    const uint8_t* payload = g_c2s_capture_tls.buf;
    uint32_t payload_len = static_cast<uint32_t>(g_c2s_capture_tls.len);
    uint16_t opcode = g_c2s_capture_tls.opcode;
    // Strip the 2-byte big-endian opcode prefix if present so observers get payload bytes consistently.
    if (payload_len >= 2u) {
        const uint16_t wire_op = static_cast<uint16_t>((static_cast<uint16_t>(payload[0]) << 8) | payload[1]);
        if (wire_op == opcode) {
            payload += 2u;
            payload_len -= 2u;
        }
    }
    fire_packet_observed_guarded(
        NM_PKT_OBS_C2S_RAW, NM_PKT_DIR_C2S, opcode, g_c2s_capture_tls.ruleset_id,
        payload_len > 0u ? payload : nullptr, payload_len);
}

#endif // _WIN32

// Inventory+0x188 is a map keyed by item ID, not by cell. Share the bounded in-order walk
// between enumeration, item tooltip lookup, and use-mode lookup. A visitor can stop before reading unrelated items.
template <typename Visitor>
void visit_inventory_slots(const void* inventory, size_t map_off, Visitor visit) {
    void* head = nullptr;
    uint64_t count = 0;
    if (!read_mem_p6(inventory, map_off, head) || !head ||
        !read_mem_p6(inventory, map_off + 0x08u, count) || count == 0 || count > 4096u) return;
    void* cur = nullptr;
    if (!read_mem_p6(head, 0x08u, cur)) return;
    void* stack[64];
    size_t top = 0;
    for (uint64_t visited = 0; visited < count; ++visited) {
        while (cur && cur != head) {
            uint8_t is_nil = 1;
            if (!read_mem_p6(cur, 0x19u, is_nil) || is_nil) break;
            if (top == 64u) return;
            stack[top++] = cur;
            if (!read_mem_p6(cur, 0x00u, cur)) return;
        }
        if (top == 0) return;
        void* node = stack[--top];
        uint32_t id = 0;
        void* slot = nullptr;
        void* entity = nullptr;
        if (read_mem_p6(node, 0x20u, id) && read_mem_p6(node, 0x28u, slot) &&
            read_mem_p6(slot, 0x00u, entity) && entity) {
            int32_t x = -1;
            int32_t y = -1;
            (void)read_mem_p6(slot, 0x08u, x);
            (void)read_mem_p6(slot, 0x0Cu, y);
            if (!visit(id, entity, x, y)) return;
        }
        if (!read_mem_p6(node, 0x10u, cur)) return;
    }
}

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

    arm("world.entity_mgr_insert",   NM_HOOK_PHASE_POST, &hook_entity_mgr_insert_post);
    arm("world.entity_mgr_remove",   NM_HOOK_PHASE_PRE,  &hook_entity_mgr_remove_pre);
    arm("stats.notify_listeners",    NM_HOOK_PHASE_POST, &hook_stats_notify_listeners_post);
    arm("world.camera_ctrl_update",  NM_HOOK_PHASE_POST, &hook_camera_ctrl_update_post);
    // Stage 2 hooks (all <= 5 Win64 args, safe for install_inline_chain; S->C raw/0x2c9 forwarded from live_engine_hooks)
    arm("components.buffs_add_buff",     NM_HOOK_PHASE_POST, &hook_buffs_add_buff_post);
    arm("components.buffs_remove_buff",  NM_HOOK_PHASE_PRE,  &hook_buffs_remove_buff_pre);
    arm("components.life_die",           NM_HOOK_PHASE_POST, &hook_life_die_post);
    arm("components.life_revive",        NM_HOOK_PHASE_POST, &hook_life_revive_post);
    arm("components.player_on_level_up", NM_HOOK_PHASE_POST, &hook_player_on_level_up_post);
    arm("network.socket_send_locked",    NM_HOOK_PHASE_PRE,  &hook_socket_send_locked_pre);
    arm("network.socket_write",          NM_HOOK_PHASE_PRE,  &hook_socket_write_pre);
    arm("network.socket_send_locked",    NM_HOOK_PHASE_POST, &hook_socket_send_locked_post);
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
        g_buff_cb = nullptr;
        g_buff_ud = nullptr;
        g_player_lc_cb = nullptr;
        g_player_lc_ud = nullptr;
    }
    g_has_entity_lc_cb.store(false, std::memory_order_release);
    g_has_stat_changed_cb.store(false, std::memory_order_release);
    g_has_buff_cb.store(false, std::memory_order_release);
    g_has_player_lc_cb.store(false, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_pkt_obs_mutex);
        g_pkt_obs_entries.clear();
        g_pkt_obs_next_token = 1;
    }
    g_pkt_obs_flags_mask.store(0u, std::memory_order_release);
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
        uint64_t vt = 0;
        if (!read_mem_p6(c->ctrl, 0, vt) || vt < c->base) return -2;
        if (Phase6Services::classify_vtable_rva(c->bid, vt - c->base) != NM_UI_CTRL_LABEL) {
            return -2;
        }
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
        destroy_msvc_ws_p6(c->bid, c->base, ws);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_INVALID_ARG;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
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

        // Restrict text-interface dispatch strictly to verified Button (+0x3F8) and Label (+0x298) controls.
        if (kind != NM_UI_CTRL_BUTTON && kind != NM_UI_CTRL_LABEL) {
            return -2;
        }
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
        if (kind == NM_UI_CTRL_LABEL) {
            // Fallback: Label inline MsvcWString at +0x338 (verified in Label+0x298 slot[1] 0x18c2be0: lea rax,[rcx+0xa0]).
            c->text = read_msvc_ws16_safe(static_cast<const uint8_t*>(c->ctrl) + 0x338u);
            return 0;
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_INVALID_ARG;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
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
    const uint64_t fn_detach = sym_addr_p6(build_id_, image_base_, "ui.control_detach");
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

int32_t Phase6Services::ui_control_set_text_tooltip(
    void*       owner_ctrl,
    const char* utf8_markup,
    uint8_t     anchor_mode,
    float       max_width) const {
    if (!owner_ctrl || anchor_mode > 5u) return 0;
    if (utf8_markup == nullptr || utf8_markup[0] == '\0') {
        return ui_control_remove_tooltip(owner_ctrl, anchor_mode);
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t pool_addr        = sym_addr_p6(build_id_, image_base_, "ui.control_pool");
    const uint64_t tt_create_addr   = sym_addr_p6(build_id_, image_base_, "ui.text_tooltip_create");
    const uint64_t add_tooltip_addr = sym_addr_p6(build_id_, image_base_, "ui.control_add_tooltip");
    const uint64_t ws_assign_addr   = sym_addr_p6(build_id_, image_base_, "runtime.wstring_assign");
    if (pool_addr == 0 || tt_create_addr == 0 || add_tooltip_addr == 0 || ws_assign_addr == 0) {
        return 0;
    }

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      pool_addr;
        uint64_t      tt_create_addr;
        uint64_t      add_tooltip_addr;
        void*         owner;
        std::wstring  wide;
        uint8_t       anchor_mode;
        float         max_width;
    } ctx{
        build_id_,
        image_base_,
        pool_addr,
        tt_create_addr,
        add_tooltip_addr,
        owner_ctrl,
        utf8_to_wide_p6(utf8_markup),
        anchor_mode,
        max_width,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->owner, 0x208u)) return -1;

        const size_t flags_off = off_or_p6(c->bid, "ui.control.flags", 0x1E8u);
        uint32_t flags = 0u;
        if (!read_mem_p6(c->owner, flags_off, flags)) return -1;
        // Bit 23 (0x800000) is set on tooltip controls themselves; Control::AddTooltip rejects attaching to them.
        if ((flags & 0x800000u) != 0u) return -2;

        auto apply_text_and_width = [&](void* tip) -> bool {
            if (!tip || !ptr_readable_p6(tip, 0x2A0u)) return false;
            if (c->max_width > 0.0f && ptr_readable_p6(static_cast<uint8_t*>(tip) + 0x278u, sizeof(float))) {
                std::memcpy(static_cast<uint8_t*>(tip) + 0x278u, &c->max_width, sizeof(float));
            }
            const size_t text_off = off_or_p6(c->bid, "ui.label.text_interface", 0x298u);
            void* sub = static_cast<uint8_t*>(tip) + text_off;
            void** svt = nullptr;
            if (!read_mem_p6(sub, 0, svt) || !svt || !ptr_readable_p6(svt, 3u * sizeof(void*)) || !svt[2]) {
                return false;
            }
            alignas(16) MsvcWString16 ws{};
            init_msvc_ws_p6(c->bid, c->base, ws, c->wide);
            // TextTooltip+0x298 vtable[2] is Label::SetText (0x18c2c10), which takes std::wstring by value
            // and tail-calls runtime.wstring_destroy (0x134500) on &ws before returning — do NOT double-free ws.
            using SetTextFn = void(NM_CALL*)(void*, const void*);
            reinterpret_cast<SetTextFn>(svt[2])(sub, &ws);
            return true;
        };

        // Reuse an existing TextTooltip (slab size 0x6B8 at +0x08) attached for this anchor_mode to avoid churn.
        constexpr size_t   kTooltipEntryStride = 24u;
        constexpr uint64_t kTextTooltipSize    = 0x6B8ull;
        const size_t tb_off = off_or_p6(c->bid, "ui.control.tooltips_begin", 0x1F8u);
        const size_t te_off = off_or_p6(c->bid, "ui.control.tooltips_end", 0x200u);
        uint8_t* begin = nullptr;
        uint8_t* end   = nullptr;
        if (read_mem_p6(c->owner, tb_off, begin) &&
            read_mem_p6(c->owner, te_off, end) &&
            begin && end && end >= begin) {
            const size_t count = std::min<size_t>(
                static_cast<size_t>(end - begin) / kTooltipEntryStride, 16u);
            for (size_t i = 0; i < count; ++i) {
                const uint8_t* entry = begin + i * kTooltipEntryStride;
                uint8_t entry_anchor = 0xFFu;
                if (!read_mem_p6(entry, 0x10u, entry_anchor) || entry_anchor != c->anchor_mode) {
                    continue;
                }
                void* existing_tip = nullptr;
                uint64_t slab_size = 0ull;
                if (read_mem_p6(entry, 0x00u, existing_tip) &&
                    existing_tip &&
                    read_mem_p6(existing_tip, 0x08u, slab_size) &&
                    slab_size == kTextTooltipSize) {
                    return apply_text_and_width(existing_tip) ? 0 : -5;
                }
            }
        }

        using PoolFn   = void*(NM_CALL*)();
        using CreateFn = void*(NM_CALL*)(void*);
        void* pool = reinterpret_cast<PoolFn>(static_cast<uintptr_t>(c->pool_addr))();
        if (!pool) return -3;
        void* tip = reinterpret_cast<CreateFn>(static_cast<uintptr_t>(c->tt_create_addr))(pool);
        if (!tip) return -4;
        if (!apply_text_and_width(tip)) return -5;

        // Ensure Control::HitTest mouse hit-testing (bit 19 / 0x80000 in Control+0x1e8) is enabled on owner_ctrl
        // so hover works even on Labels, Pictures, and Frames that did not set handles_mouse in .ui.
        if ((flags & 0x80000u) == 0u) {
            const uint32_t new_flags = flags | 0x80000u;
            std::memcpy(static_cast<uint8_t*>(c->owner) + flags_off, &new_flags, sizeof(new_flags));
        }

        const float offset_xy[2] = {0.0f, 0.0f};
        using AddTooltipFn = void(NM_CALL*)(void*, uint8_t, void*, const float*, uint8_t, uint8_t, uint8_t, uint8_t);
        reinterpret_cast<AddTooltipFn>(static_cast<uintptr_t>(c->add_tooltip_addr))(
            c->owner, c->anchor_mode, tip, offset_xy, 1u, 0u, 0u, 0u);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_control_set_text_tooltip(owner=%p, anchor=%u) failed (st=%d, rc=%lld, msg='%s')",
                    owner_ctrl, static_cast<unsigned>(anchor_mode), static_cast<int>(st),
                    static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    (void)max_width;
    return 0;
#endif
}

int32_t Phase6Services::ui_control_attach_tooltip(
    void*   owner_ctrl,
    void*   tooltip_ctrl,
    uint8_t anchor_mode) const {
    if (!owner_ctrl || !tooltip_ctrl || owner_ctrl == tooltip_ctrl || anchor_mode > 5u) return 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t add_tooltip_addr = sym_addr_p6(build_id_, image_base_, "ui.control_add_tooltip");
    if (add_tooltip_addr == 0) return 0;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      add_tooltip_addr;
        void*         owner;
        void*         tip;
        uint8_t       anchor_mode;
    } ctx{build_id_, add_tooltip_addr, owner_ctrl, tooltip_ctrl, anchor_mode};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->owner, 0x208u) || !ptr_readable_p6(c->tip, 0x208u)) return -1;

        const size_t flags_off = off_or_p6(c->bid, "ui.control.flags", 0x1E8u);
        uint32_t flags = 0u;
        if (!read_mem_p6(c->owner, flags_off, flags)) return -1;
        if ((flags & 0x800000u) != 0u) return -2;

        if ((flags & 0x80000u) == 0u) {
            const uint32_t new_flags = flags | 0x80000u;
            std::memcpy(static_cast<uint8_t*>(c->owner) + flags_off, &new_flags, sizeof(new_flags));
        }

        const float offset_xy[2] = {0.0f, 0.0f};
        using AddTooltipFn = void(NM_CALL*)(void*, uint8_t, void*, const float*, uint8_t, uint8_t, uint8_t, uint8_t);
        reinterpret_cast<AddTooltipFn>(static_cast<uintptr_t>(c->add_tooltip_addr))(
            c->owner, c->anchor_mode, c->tip, offset_xy, 1u, 0u, 0u, 0u);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_control_attach_tooltip(owner=%p, tip=%p, anchor=%u) failed (st=%d, rc=%lld, msg='%s')",
                    owner_ctrl, tooltip_ctrl, static_cast<unsigned>(anchor_mode), static_cast<int>(st),
                    static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    return 0;
#endif
}

int32_t Phase6Services::ui_control_set_header_tooltip(
    void*       owner_ctrl,
    const char* utf8_title,
    const char* utf8_body,
    uint8_t     header_style,
    uint8_t     anchor_mode,
    float       max_width) const {
    if (!owner_ctrl || anchor_mode > 5u) return 0;
    if (utf8_title == nullptr || utf8_title[0] == '\0') {
        return ui_control_remove_tooltip(owner_ctrl, anchor_mode);
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t pool_addr          = sym_addr_p6(build_id_, image_base_, "ui.control_pool");
    const uint64_t pool_alloc_addr    = sym_addr_p6(build_id_, image_base_, "ui.control_pool_get_alloc");
    const uint64_t popup_ctor_addr    = sym_addr_p6(build_id_, image_base_, "ui.headered_popup_ctor");
    const uint64_t popup_layout_addr  = sym_addr_p6(build_id_, image_base_, "ui.headered_popup_layout");
    const uint64_t set_images_addr    = sym_addr_p6(build_id_, image_base_, "ui.three_part_header_set_images");
    const uint64_t img_load_addr      = sym_addr_p6(build_id_, image_base_, "ui.image_handle_from_path");
    const uint64_t flow_create_addr   = sym_addr_p6(build_id_, image_base_, "ui.flow_layout_create");
    const uint64_t add_child_addr     = sym_addr_p6(build_id_, image_base_, "ui.add_child");
    const uint64_t label_create_addr  = sym_addr_p6(build_id_, image_base_, "ui.label_create_and_add");
    const uint64_t tt_create_addr     = sym_addr_p6(build_id_, image_base_, "ui.text_tooltip_create");
    const uint64_t set_anchor_addr    = sym_addr_p6(build_id_, image_base_, "ui.control_set_anchor");
    const uint64_t set_visible_addr   = sym_addr_p6(build_id_, image_base_, "ui.set_visible");
    const uint64_t style_colour_addr  = sym_addr_p6(build_id_, image_base_, "ui.text_style_colour");
    const uint64_t add_tooltip_addr   = sym_addr_p6(build_id_, image_base_, "ui.control_add_tooltip");
    const uint64_t ws_assign_addr     = sym_addr_p6(build_id_, image_base_, "runtime.wstring_assign");
    if (pool_addr == 0 || pool_alloc_addr == 0 || popup_ctor_addr == 0 || popup_layout_addr == 0 ||
        set_images_addr == 0 || img_load_addr == 0 || flow_create_addr == 0 || add_child_addr == 0 ||
        label_create_addr == 0 || tt_create_addr == 0 || set_anchor_addr == 0 || set_visible_addr == 0 ||
        style_colour_addr == 0 || add_tooltip_addr == 0 || ws_assign_addr == 0) {
        return 0;
    }

    const uint8_t clamped_style = (header_style <= 7u) ? header_style : 5u;

    struct UiImageHandleP6 {
        void* vtable;
        void* image;
    };
    static_assert(sizeof(UiImageHandleP6) == 16u, "UiImageHandleP6 size");

    struct ThreePartHeaderDescP6 {
        UiImageHandleP6 left;
        UiImageHandleP6 middle;
        UiImageHandleP6 right;
        uint8_t         vertical;
        uint8_t         pad31[3];
        float           scale_x;
        float           scale_y;
        uint32_t        pad3c;
    };
    static_assert(sizeof(ThreePartHeaderDescP6) == 0x40u, "ThreePartHeaderDescP6 size");
    static_assert(offsetof(ThreePartHeaderDescP6, vertical) == 0x30u, "vertical offset");
    static_assert(offsetof(ThreePartHeaderDescP6, scale_x) == 0x34u, "scale_x offset");
    static_assert(offsetof(ThreePartHeaderDescP6, scale_y) == 0x38u, "scale_y offset");

    struct ThreePartVariantDescP6 {
        ThreePartHeaderDescP6 three;
        uint8_t               variant_tag;
        uint8_t               pad41[7];
    };
    static_assert(offsetof(ThreePartVariantDescP6, variant_tag) == 0x40u, "variant_tag offset");

    struct WStringViewP6 {
        const wchar_t* data;
        size_t         length;
    };

    struct HeaderStyleSpec {
        const wchar_t* left_path;
        const wchar_t* mid_path;
        const wchar_t* right_path;
        const wchar_t* colour_style;
        uint32_t       fallback_argb;
        float          pad_x;
    };

    static constexpr HeaderStyleSpec kStyles[8] = {
        {L"Art/2DArt/UIImages/InGame/ItemsHeaderWhiteLeft",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderWhiteMiddle",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderWhiteRight",
         L"whiteitem", 0xFFC8C8C8u, 44.0f},
        {L"Art/2DArt/UIImages/InGame/ItemsHeaderMagicLeft",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderMagicMiddle",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderMagicRight",
         L"magicitem", 0xFF8888FFu, 44.0f},
        {L"Art/2DArt/UIImages/InGame/ItemsHeaderRareSingleLineLeft",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderRareSingleLineMiddle",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderRareSingleLineRight",
         L"rareitem", 0xFFFFFF77u, 44.0f},
        {L"Art/2DArt/UIImages/InGame/ItemsHeaderUniqueSingleLineLeft",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderUniqueSingleLineMiddle",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderUniqueSingleLineRight",
         L"uniqueitem", 0xFFAF6025u, 44.0f},
        {L"Art/2DArt/UIImages/InGame/ItemsHeaderGemLeft",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderGemMiddle",
         L"Art/2DArt/UIImages/InGame/ItemsHeaderGemRight",
         L"gemitem", 0xFF1BA29Bu, 44.0f},
        {L"Art/2DArt/UIImages/InGame/NormalPassiveHeaderLeft",
         L"Art/2DArt/UIImages/InGame/NormalPassiveHeaderMiddle",
         L"Art/2DArt/UIImages/InGame/NormalPassiveHeaderRight",
         L"skillpopuptitle", 0xFFE8D8B0u, 60.0f},
        {L"Art/2DArt/UIImages/InGame/NotablePassiveHeaderLeft",
         L"Art/2DArt/UIImages/InGame/NotablePassiveHeaderMiddle",
         L"Art/2DArt/UIImages/InGame/NotablePassiveHeaderRight",
         L"skillpopuptitle", 0xFFE8D8B0u, 72.0f},
        {L"Art/2DArt/UIImages/InGame/KeystonePassiveHeaderLeft",
         L"Art/2DArt/UIImages/InGame/KeystonePassiveHeaderMiddle",
         L"Art/2DArt/UIImages/InGame/KeystonePassiveHeaderRight",
         L"skillpopuptitle", 0xFFE8D8B0u, 82.0f},
    };

    std::wstring title_wide = utf8_to_wide_p6(utf8_title);
    if (title_wide.find(L'<') == std::wstring::npos) {
        for (wchar_t& ch : title_wide) {
            if (ch == L'{') ch = L'(';
            else if (ch == L'}') ch = L')';
        }
        title_wide = L"<bigger>{" + title_wide + L"}";
    }
    const std::wstring body_wide = (utf8_body != nullptr && utf8_body[0] != '\0')
        ? utf8_to_wide_p6(utf8_body)
        : std::wstring{};

    struct Ctx {
        nm_build_id_t         bid;
        uint64_t              base;
        uint64_t              pool_addr;
        uint64_t              pool_alloc_addr;
        uint64_t              popup_ctor_addr;
        uint64_t              popup_layout_addr;
        uint64_t              set_images_addr;
        uint64_t              img_load_addr;
        uint64_t              flow_create_addr;
        uint64_t              add_child_addr;
        uint64_t              label_create_addr;
        uint64_t              tt_create_addr;
        uint64_t              set_anchor_addr;
        uint64_t              set_visible_addr;
        uint64_t              style_colour_addr;
        uint64_t              add_tooltip_addr;
        const HeaderStyleSpec* spec;
        void*                 owner;
        std::wstring          title_wide;
        std::wstring          body_wide;
        uint8_t               header_style;
        uint8_t               anchor_mode;
        float                 max_width;
    } ctx{
        build_id_,
        image_base_,
        pool_addr,
        pool_alloc_addr,
        popup_ctor_addr,
        popup_layout_addr,
        set_images_addr,
        img_load_addr,
        flow_create_addr,
        add_child_addr,
        label_create_addr,
        tt_create_addr,
        set_anchor_addr,
        set_visible_addr,
        style_colour_addr,
        add_tooltip_addr,
        &kStyles[clamped_style],
        owner_ctrl,
        std::move(title_wide),
        body_wide,
        clamped_style,
        anchor_mode,
        (max_width > 0.0f) ? max_width : 460.0f,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->owner, 0x208u)) return -1;

        const size_t flags_off = off_or_p6(c->bid, "ui.control.flags", 0x1E8u);
        uint32_t flags = 0u;
        if (!read_mem_p6(c->owner, flags_off, flags)) return -1;
        if ((flags & 0x800000u) != 0u) return -2;

        using PoolFn           = void*(NM_CALL*)();
        using PoolGetAllocFn   = void*(NM_CALL*)(void*, size_t);
        using AllocVtableFn    = void*(NM_CALL*)(void*, size_t);
        using PopupCtorFn      = void*(NM_CALL*)(void*, ThreePartHeaderDescP6*);
        using PopupLayoutFn    = void(NM_CALL*)(void*);
        using SetImagesFn      = void(NM_CALL*)(void*, ThreePartVariantDescP6*);
        using ImageLoadFn      = void*(NM_CALL*)(UiImageHandleP6*, const wchar_t*);
        using FlowCreateFn     = void*(NM_CALL*)(void*);
        using AddChildFn       = void(NM_CALL*)(void*, uint64_t, void*);
        using LabelCreateAddFn = void*(NM_CALL*)(void*);
        using TextTipCreateFn  = void*(NM_CALL*)(void*);
        using SetAnchorFn      = void(NM_CALL*)(void*, uint8_t, float, uint8_t, float);
        using SetVisibleFn     = void(NM_CALL*)(void*, uint8_t);
        using StyleColourFn    = uint32_t(NM_CALL*)(const WStringViewP6*);
        using AddTooltipFn     = void(NM_CALL*)(void*, uint8_t, void*, const float*, uint8_t, uint8_t, uint8_t, uint8_t);

        auto lookup_colour = [&](const wchar_t* name, uint32_t fallback) -> uint32_t {
            WStringViewP6 sv{name, std::wcslen(name)};
            const uint32_t col = reinterpret_cast<StyleColourFn>(static_cast<uintptr_t>(c->style_colour_addr))(&sv);
            return (col != 0u) ? col : fallback;
        };

        auto load_three_part = [&](ThreePartHeaderDescP6& d) {
            std::memset(&d, 0, sizeof(d));
            auto load_fn = reinterpret_cast<ImageLoadFn>(static_cast<uintptr_t>(c->img_load_addr));
            load_fn(&d.left, c->spec->left_path);
            load_fn(&d.middle, c->spec->mid_path);
            load_fn(&d.right, c->spec->right_path);
            d.vertical = 0u;
            d.scale_x = 1.0f;
            d.scale_y = 1.0f;
        };

        auto set_anchor = [&](void* ctrl, uint8_t xa, float xo, uint8_t ya, float yo) {
            auto* b = static_cast<uint8_t*>(ctrl);
            b[0x158u] = xa;
            std::memcpy(b + 0x15Cu, &xo, sizeof(float));
            b[0x160u] = ya;
            std::memcpy(b + 0x164u, &yo, sizeof(float));
            reinterpret_cast<SetAnchorFn>(static_cast<uintptr_t>(c->set_anchor_addr))(ctrl, xa, xo, ya, yo);
        };

        auto set_auto_size = [&](void* ctrl, uint8_t enabled) {
            void* lay = static_cast<uint8_t*>(ctrl) + 0x220u;
            void** lvt = nullptr;
            if (read_mem_p6(lay, 0, lvt) && lvt && ptr_readable_p6(lvt, 3u * sizeof(void*)) && lvt[2]) {
                using SetAutoSizeFn = void(NM_CALL*)(void*, uint8_t);
                reinterpret_cast<SetAutoSizeFn>(lvt[2])(lay, enabled);
            }
        };

        auto set_padding = [&](void* ctrl, float l, float t, float r, float b) {
            void* lay = static_cast<uint8_t*>(ctrl) + 0x220u;
            void** lvt = nullptr;
            if (read_mem_p6(lay, 0, lvt) && lvt && ptr_readable_p6(lvt, 12u * sizeof(void*)) && lvt[11]) {
                alignas(16) const float pad[4] = {l, t, r, b};
                using SetPadFn = void(NM_CALL*)(void*, const float*);
                reinterpret_cast<SetPadFn>(lvt[11])(lay, pad);
            }
        };

        auto layout_update = [&](void* ctrl) {
            void* lay = static_cast<uint8_t*>(ctrl) + 0x220u;
            void** lvt = nullptr;
            if (read_mem_p6(lay, 0, lvt) && lvt && ptr_readable_p6(lvt, 9u * sizeof(void*)) && lvt[8]) {
                using LayUpdFn = void(NM_CALL*)(void*);
                reinterpret_cast<LayUpdFn>(lvt[8])(lay);
            }
        };

        auto set_label_fg = [&](void* label, uint32_t argb) {
            void* sub = static_cast<uint8_t*>(label) + 0x228u;
            void** svt = nullptr;
            if (read_mem_p6(sub, 0, svt) && svt && ptr_readable_p6(svt, 4u * sizeof(void*)) && svt[3]) {
                using SetFgFn = void(NM_CALL*)(void*, uint32_t);
                reinterpret_cast<SetFgFn>(svt[3])(sub, argb);
            }
        };

        auto set_label_align = [&](void* label, uint8_t align) {
            const size_t text_off = off_or_p6(c->bid, "ui.label.text_interface", 0x298u);
            void* sub = static_cast<uint8_t*>(label) + text_off;
            void** svt = nullptr;
            if (read_mem_p6(sub, 0, svt) && svt && ptr_readable_p6(svt, 4u * sizeof(void*)) && svt[3]) {
                using SetAlignFn = void(NM_CALL*)(void*, uint8_t);
                reinterpret_cast<SetAlignFn>(svt[3])(sub, align);
            }
        };

        auto set_label_max_width = [&](void* label, float max_w) {
            if (!ptr_readable_p6(static_cast<uint8_t*>(label) + 0x268u, 0x18u)) return;
            float cur_max = 0.0f;
            std::memcpy(&cur_max, static_cast<uint8_t*>(label) + 0x278u, sizeof(float));
            if (cur_max != max_w) {
                std::memcpy(static_cast<uint8_t*>(label) + 0x278u, &max_w, sizeof(float));
                void** vt = nullptr;
                if (read_mem_p6(label, 0, vt) && vt && ptr_readable_p6(vt, (0x320u / sizeof(void*)) + 1u) && vt[0x320u / sizeof(void*)]) {
                    using VoidFn = void(NM_CALL*)(void*);
                    reinterpret_cast<VoidFn>(vt[0x320u / sizeof(void*)])(label);
                }
                float cur_w = 0.0f;
                std::memcpy(&cur_w, static_cast<uint8_t*>(label) + 0x268u, sizeof(float));
                if (cur_w > max_w) {
                    std::memcpy(static_cast<uint8_t*>(label) + 0x268u, &max_w, sizeof(float));
                    if (vt && ptr_readable_p6(vt, (0x1A0u / sizeof(void*)) + 1u) && vt[0x1A0u / sizeof(void*)]) {
                        using VoidFn = void(NM_CALL*)(void*);
                        reinterpret_cast<VoidFn>(vt[0x1A0u / sizeof(void*)])(label);
                    }
                }
            }
        };

        auto set_label_text = [&](void* label, const std::wstring& text) -> bool {
            const size_t text_off = off_or_p6(c->bid, "ui.label.text_interface", 0x298u);
            void* sub = static_cast<uint8_t*>(label) + text_off;
            void** svt = nullptr;
            if (!read_mem_p6(sub, 0, svt) || !svt || !ptr_readable_p6(svt, 3u * sizeof(void*)) || !svt[2]) {
                return false;
            }
            alignas(16) MsvcWString16 ws{};
            init_msvc_ws_p6(c->bid, c->base, ws, text);
            using SetTextFn = void(NM_CALL*)(void*, const void*);
            reinterpret_cast<SetTextFn>(svt[2])(sub, &ws);
            return true;
        };

        auto first_child = [&](void* parent) -> void* {
            void** cb = nullptr;
            void** ce = nullptr;
            if (!read_mem_p6(parent, 0xC0u, cb) || !read_mem_p6(parent, 0xC8u, ce) || !cb || !ce || ce <= cb) {
                return nullptr;
            }
            void* ch = nullptr;
            return read_mem_p6(cb, 0, ch) ? ch : nullptr;
        };

        const uint32_t title_colour = lookup_colour(c->spec->colour_style, c->spec->fallback_argb);
        const uint32_t body_colour  = lookup_colour(L"default", 0xFF7F7F7Fu);

        constexpr size_t   kTooltipEntryStride = 24u;
        constexpr uint64_t kHeaderedPopupSize  = 0x258ull;
        constexpr uint16_t kHeaderedTagMask    = 0xFF00u;
        constexpr uint16_t kHeaderedTagBase    = 0x7700u;

        // Reuse an existing LECE HeaderedPopup attached at anchor_mode to eliminate churn & hover flicker.
        const size_t tb_off = off_or_p6(c->bid, "ui.control.tooltips_begin", 0x1F8u);
        const size_t te_off = off_or_p6(c->bid, "ui.control.tooltips_end", 0x200u);
        uint8_t* begin = nullptr;
        uint8_t* end   = nullptr;
        if (read_mem_p6(c->owner, tb_off, begin) &&
            read_mem_p6(c->owner, te_off, end) &&
            begin && end && end >= begin) {
            const size_t count = std::min<size_t>(
                static_cast<size_t>(end - begin) / kTooltipEntryStride, 16u);
            for (size_t i = 0; i < count; ++i) {
                const uint8_t* entry = begin + i * kTooltipEntryStride;
                uint8_t entry_anchor = 0xFFu;
                if (!read_mem_p6(entry, 0x10u, entry_anchor) || entry_anchor != c->anchor_mode) {
                    continue;
                }
                void* existing_tip = nullptr;
                uint64_t slab_size = 0ull;
                uint16_t tip_tag   = 0u;
                if (read_mem_p6(entry, 0x00u, existing_tip) &&
                    existing_tip &&
                    ptr_readable_p6(existing_tip, 0x240u) &&
                    read_mem_p6(existing_tip, 0x08u, slab_size) &&
                    slab_size == kHeaderedPopupSize &&
                    read_mem_p6(existing_tip, 0x1D8u, tip_tag) &&
                    (tip_tag & kHeaderedTagMask) == kHeaderedTagBase) {
                    void* header_ctrl = nullptr;
                    void* body_ctrl   = nullptr;
                    if (read_mem_p6(existing_tip, 0x230u, header_ctrl) &&
                        read_mem_p6(existing_tip, 0x238u, body_ctrl) &&
                        header_ctrl && body_ctrl) {
                        void* title_stack = first_child(header_ctrl);
                        void* title_label = title_stack ? first_child(title_stack) : nullptr;
                        void* body_label  = first_child(body_ctrl);
                        if (title_stack && title_label && body_label) {
                            if ((tip_tag & 0x0Fu) != c->header_style) {
                                ThreePartVariantDescP6 vdesc{};
                                load_three_part(vdesc.three);
                                vdesc.variant_tag = 0u;
                                reinterpret_cast<SetImagesFn>(static_cast<uintptr_t>(c->set_images_addr))(
                                    header_ctrl, &vdesc);
                                set_padding(title_stack, c->spec->pad_x, 0.0f, c->spec->pad_x, 0.0f);
                                const uint16_t new_tag = static_cast<uint16_t>(kHeaderedTagBase | c->header_style);
                                std::memcpy(static_cast<uint8_t*>(existing_tip) + 0x1D8u, &new_tag, sizeof(new_tag));
                            }
                            set_label_fg(title_label, title_colour);
                            if (!set_label_text(title_label, c->title_wide)) return -6;
                            set_label_max_width(body_label, c->max_width);
                            if (!set_label_text(body_label, c->body_wide)) return -7;
                            const uint32_t opaque_bg = 0xFA08090Du;
                            std::memcpy(static_cast<uint8_t*>(existing_tip) + 0x220u, &opaque_bg, sizeof(opaque_bg));
                            reinterpret_cast<SetVisibleFn>(static_cast<uintptr_t>(c->set_visible_addr))(
                                body_ctrl, c->body_wide.empty() ? 0u : 1u);
                            layout_update(title_stack);
                            reinterpret_cast<PopupLayoutFn>(static_cast<uintptr_t>(c->popup_layout_addr))(existing_tip);
                            return 0;
                        }
                    }
                }
            }
        }

        // Allocate a fresh 0x258 HeaderedPopup from PoE's ControlPool.
        void* pool = reinterpret_cast<PoolFn>(static_cast<uintptr_t>(c->pool_addr))();
        if (!pool) return -3;
        void* pool_inner = nullptr;
        if (!read_mem_p6(pool, 0, pool_inner) || !pool_inner) return -3;
        void* alloc = reinterpret_cast<PoolGetAllocFn>(static_cast<uintptr_t>(c->pool_alloc_addr))(
            pool_inner, static_cast<size_t>(kHeaderedPopupSize));
        if (!alloc) return -3;
        void** alloc_vt = nullptr;
        if (!read_mem_p6(alloc, 0, alloc_vt) || !alloc_vt || !ptr_readable_p6(alloc_vt, 2u * sizeof(void*)) || !alloc_vt[1]) {
            return -3;
        }
        void* mem = reinterpret_cast<AllocVtableFn>(alloc_vt[1])(alloc, static_cast<size_t>(kHeaderedPopupSize));
        if (!mem) return -4;

        ThreePartHeaderDescP6 hdesc{};
        load_three_part(hdesc);
        void* popup = reinterpret_cast<PopupCtorFn>(static_cast<uintptr_t>(c->popup_ctor_addr))(mem, &hdesc);
        if (!popup) return -4;
        std::memcpy(static_cast<uint8_t*>(popup) + 0x08u, &kHeaderedPopupSize, sizeof(kHeaderedPopupSize));
        const uint16_t popup_tag = static_cast<uint16_t>(kHeaderedTagBase | c->header_style);
        std::memcpy(static_cast<uint8_t*>(popup) + 0x1D8u, &popup_tag, sizeof(popup_tag));
        const uint32_t opaque_bg = 0xFA08090Du;
        std::memcpy(static_cast<uint8_t*>(popup) + 0x220u, &opaque_bg, sizeof(opaque_bg));

        void* header_ctrl = nullptr;
        void* body_ctrl   = nullptr;
        if (!read_mem_p6(popup, 0x230u, header_ctrl) || !header_ctrl ||
            !read_mem_p6(popup, 0x238u, body_ctrl) || !body_ctrl) {
            return -5;
        }

        auto set_label_font = [&](void* label, void* font_ptr) {
            if (!label || !font_ptr) return;
            void** vt = nullptr;
            if (read_mem_p6(label, 0, vt) && vt && ptr_readable_p6(vt, (0x138u / sizeof(void*)) + 1u) && vt[0x138u / sizeof(void*)]) {
                using SetFontFn = void(NM_CALL*)(void*, void*);
                reinterpret_cast<SetFontFn>(vt[0x138u / sizeof(void*)])(label, font_ptr);
            }
        };

        // Build header title container (FlowLayout centered inside ThreePartHeaderFrame, matching 0x1409b7748).
        static void* s_normal_font_donor = nullptr;
        if (!s_normal_font_donor) {
            s_normal_font_donor = reinterpret_cast<TextTipCreateFn>(static_cast<uintptr_t>(c->tt_create_addr))(pool);
        }
        void* normal_font = s_normal_font_donor ? (static_cast<uint8_t*>(s_normal_font_donor) + 0x170u) : nullptr;

        void* title_stack = reinterpret_cast<FlowCreateFn>(static_cast<uintptr_t>(c->flow_create_addr))(pool);
        if (!title_stack) return -5;
        void** hcb = nullptr;
        void** hce = nullptr;
        (void)read_mem_p6(header_ctrl, 0xC0u, hcb);
        (void)read_mem_p6(header_ctrl, 0xC8u, hce);
        const uint64_t header_child_count = (hcb && hce && hce >= hcb) ? static_cast<uint64_t>(hce - hcb) : 0ull;
        reinterpret_cast<AddChildFn>(static_cast<uintptr_t>(c->add_child_addr))(
            static_cast<uint8_t*>(header_ctrl) + 0xB8u, header_child_count, title_stack);
        set_padding(title_stack, c->spec->pad_x, 0.0f, c->spec->pad_x, 0.0f);
        set_auto_size(title_stack, 1u);
        set_anchor(title_stack, 5u, 0.0f, 5u, 0.0f);

        void* title_label = reinterpret_cast<LabelCreateAddFn>(static_cast<uintptr_t>(c->label_create_addr))(
            static_cast<uint8_t*>(title_stack) + 0xB8u);
        if (!title_label) return -6;
        set_label_font(title_label, normal_font);
        set_anchor(title_label, 5u, 0.0f, 5u, 0.0f);
        set_auto_size(title_label, 1u);
        set_label_align(title_label, 4u);
        set_label_fg(title_label, title_colour);
        if (!set_label_text(title_label, c->title_wide)) return -6;

        // Build body Label inside HeaderedPopup's body Frame (+0x238).
        void* body_label = reinterpret_cast<LabelCreateAddFn>(static_cast<uintptr_t>(c->label_create_addr))(
            static_cast<uint8_t*>(body_ctrl) + 0xB8u);
        if (!body_label) return -7;
        set_label_font(body_label, normal_font);
        set_auto_size(body_label, 1u);
        set_padding(body_label, 14.0f, 10.0f, 14.0f, 12.0f);
        set_label_fg(body_label, body_colour);
        set_label_max_width(body_label, c->max_width);
        if (!set_label_text(body_label, c->body_wide)) return -7;
        reinterpret_cast<SetVisibleFn>(static_cast<uintptr_t>(c->set_visible_addr))(
            body_ctrl, c->body_wide.empty() ? 0u : 1u);

        layout_update(title_stack);
        layout_update(body_ctrl);
        reinterpret_cast<PopupLayoutFn>(static_cast<uintptr_t>(c->popup_layout_addr))(popup);

        // Ensure hit-testing bit (0x80000) is enabled on owner_ctrl so hover always fires.
        if ((flags & 0x80000u) == 0u) {
            const uint32_t new_flags = flags | 0x80000u;
            std::memcpy(static_cast<uint8_t*>(c->owner) + flags_off, &new_flags, sizeof(new_flags));
        }

        const float offset_xy[2] = {0.0f, 0.0f};
        reinterpret_cast<AddTooltipFn>(static_cast<uintptr_t>(c->add_tooltip_addr))(
            c->owner, c->anchor_mode, popup, offset_xy, 1u, 0u, 0u, 0u);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_control_set_header_tooltip(owner=%p, style=%u, anchor=%u) failed (st=%d, rc=%lld, msg='%s')",
                    owner_ctrl, static_cast<unsigned>(clamped_style), static_cast<unsigned>(anchor_mode),
                    static_cast<int>(st), static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    (void)utf8_body;
    (void)header_style;
    (void)max_width;
    return 0;
#endif
}

int32_t Phase6Services::ui_control_set_item_tooltip(
    void*    owner_ctrl,
    uint32_t inv_id,
    uint32_t item_id,
    uint8_t  anchor_mode) const {
    if (!owner_ctrl || anchor_mode > 5u) return 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t cfg_init_addr       = sym_addr_p6(build_id_, image_base_, "ui.item_popup_config_init");
    const uint64_t popup_create_addr   = sym_addr_p6(build_id_, image_base_, "ui.item_popup_create");
    const uint64_t add_tooltip_addr    = sym_addr_p6(build_id_, image_base_, "ui.control_add_tooltip");
    const uint64_t remove_tooltip_addr = sym_addr_p6(build_id_, image_base_, "ui.control_remove_tooltip");
    const uint64_t base_comp_addr      = sym_addr_p6(build_id_, image_base_, "items.get_base_component");
    if (cfg_init_addr == 0 || popup_create_addr == 0 || add_tooltip_addr == 0) {
        return 0;
    }

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      cfg_init_addr;
        uint64_t      popup_create_addr;
        uint64_t      add_tooltip_addr;
        uint64_t      remove_tooltip_addr;
        uint64_t      base_comp_addr;
        void*         owner;
        uint32_t      inv_id;
        uint32_t      item_id;
        uint8_t       anchor_mode;
    } ctx{
        build_id_,
        image_base_,
        cfg_init_addr,
        popup_create_addr,
        add_tooltip_addr,
        remove_tooltip_addr,
        base_comp_addr,
        owner_ctrl,
        inv_id,
        item_id,
        anchor_mode,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->owner, 0x208u)) return -1;

        const size_t flags_off = off_or_p6(c->bid, "ui.control.flags", 0x1E8u);
        uint32_t flags = 0u;
        if (!read_mem_p6(c->owner, flags_off, flags)) return -1;
        // Bit 23 (0x800000) is set on tooltip controls themselves; Control::AddTooltip rejects attaching to them.
        if ((flags & 0x800000u) != 0u) return -2;

        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) return -3;

        SharedPtrRaw inv_sp{};
        if (!lookup_inventory_p6(c->bid, c->base, lp.instance_client, c->inv_id, inv_sp) || !inv_sp.ptr) {
            return -4;
        }

        void* item_entity = nullptr;
        const size_t map_off = off_or_p6(c->bid, "items.inventory.slot_map", 0x188u);
        visit_inventory_slots(inv_sp.ptr, map_off, [&](uint32_t id, void* entity, int32_t /*x*/, int32_t /*y*/) {
            if (id == c->item_id && entity && ptr_readable_p6(entity, 0x10u)) {
                item_entity = entity;
                return false;
            }
            return true;
        });
        release_shared_ptr_p6(inv_sp);

        if (!item_entity) return -5;

        // ui.item_popup_create dereferences items.get_base_component(item_entity)+0x10 unconditionally.
        if (c->base_comp_addr != 0) {
            using GetBaseFn = void*(NM_CALL*)(void*);
            if (!reinterpret_cast<GetBaseFn>(static_cast<uintptr_t>(c->base_comp_addr))(item_entity)) {
                return -6;
            }
        }

        // Construct ItemPopupConfig (0xA8 bytes) on stack matching 0x1401f7c94..0x1401f7d0e.
        // MSVC x64 ABI passes structs > 8 bytes by value as a hidden pointer in R9, and the callee
        // (ui.item_popup_create at 0x1416bbe10) calls ItemPopupConfig::~ItemPopupConfig (0x14016c850)
        // on R9 at 0x1416bbfda before returning. Do NOT destroy cfg after item_popup_create returns.
        alignas(16) uint8_t cfg[0xA8] = {};
        using CfgInitFn = void*(NM_CALL*)(void*);
        reinterpret_cast<CfgInitFn>(static_cast<uintptr_t>(c->cfg_init_addr))(cfg);
        cfg[0] |= 0x02u; // bit 1 set (matches stock caller at 0x1401f7cd5)

        using ItemPopupCreateFn = void*(NM_CALL*)(void*, void*, void*, void*);
        void* popup = reinterpret_cast<ItemPopupCreateFn>(static_cast<uintptr_t>(c->popup_create_addr))(
            lp.instance_client, item_entity, nullptr, cfg);
        if (!popup) return -7;

        // Ensure Control::HitTest mouse hit-testing (bit 19 / 0x80000 in Control+0x1e8) is enabled on owner_ctrl
        // so hover works even on Labels, Pictures, and Frames that did not set handles_mouse in .ui.
        if ((flags & 0x80000u) == 0u) {
            const uint32_t new_flags = flags | 0x80000u;
            std::memcpy(static_cast<uint8_t*>(c->owner) + flags_off, &new_flags, sizeof(new_flags));
        }

        if (c->remove_tooltip_addr != 0) {
            using RemoveTooltipFn = void(NM_CALL*)(void*, uint8_t, uint8_t);
            reinterpret_cast<RemoveTooltipFn>(static_cast<uintptr_t>(c->remove_tooltip_addr))(
                c->owner, c->anchor_mode, 1u);
        }

        const float offset_xy[2] = {0.0f, 0.0f};
        using AddTooltipFn = void(NM_CALL*)(void*, uint8_t, void*, const float*, uint8_t, uint8_t, uint8_t, uint8_t);
        reinterpret_cast<AddTooltipFn>(static_cast<uintptr_t>(c->add_tooltip_addr))(
            c->owner, c->anchor_mode, popup, offset_xy, 1u, 0u, 0u, 0u);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_control_set_item_tooltip(owner=%p, inv=%u, item=%u, anchor=%u) failed (st=%d, rc=%lld, msg='%s')",
                    owner_ctrl, inv_id, item_id, static_cast<unsigned>(anchor_mode),
                    static_cast<int>(st), static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    (void)inv_id;
    (void)item_id;
    return 0;
#endif
}

int32_t Phase6Services::ui_control_remove_tooltip(void* owner_ctrl, uint8_t anchor_mode) const {
    if (!owner_ctrl || anchor_mode > 5u) return 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t fn_remove = sym_addr_p6(build_id_, image_base_, "ui.control_remove_tooltip");
    if (fn_remove == 0) return 0;

    struct Ctx {
        uint64_t fn_remove;
        void*    owner;
        uint8_t  anchor_mode;
    } ctx{fn_remove, owner_ctrl, anchor_mode};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->owner, 0x208u)) return -1;
        using RemoveTooltipFn = void(NM_CALL*)(void*, uint8_t, uint8_t);
        reinterpret_cast<RemoveTooltipFn>(static_cast<uintptr_t>(c->fn_remove))(c->owner, c->anchor_mode, 1u);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_control_remove_tooltip(owner=%p, anchor=%u) failed (st=%d, rc=%lld, msg='%s')",
                    owner_ctrl, static_cast<unsigned>(anchor_mode), static_cast<int>(st),
                    static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    return 0;
#endif
}

int32_t Phase6Services::ui_button_set_flashing(void* button_ctrl, int32_t enabled) const {
    if (!button_ctrl) return 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return 0;
    const uint64_t fn_flash = sym_addr_p6(build_id_, image_base_, "ui.button_set_flashing");
    if (fn_flash == 0) return 0;

    struct Ctx {
        uint64_t base;
        uint64_t fn_flash;
        void*    ctrl;
        uint8_t  enabled;
    } ctx{image_base_, fn_flash, button_ctrl, static_cast<uint8_t>(enabled ? 1u : 0u)};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_p6(c->ctrl, 0x2C8u)) return -1;
        uint64_t vt = 0ull;
        if (!read_mem_p6(c->ctrl, 0x00u, vt) || vt < c->base ||
            !ptr_readable_p6(reinterpret_cast<const void*>(static_cast<uintptr_t>(vt)), 0x180u)) {
            return -2;
        }
        uint64_t slab_size = 0ull;
        if (read_mem_p6(c->ctrl, 0x08u, slab_size) && slab_size != 0ull && slab_size < 0x2C8ull) {
            return -2;
        }
        using SetFlashingFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<SetFlashingFn>(static_cast<uintptr_t>(c->fn_flash))(c->ctrl, c->enabled);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_button_set_flashing(btn=%p, enabled=%d) failed (st=%d, rc=%lld, msg='%s')",
                    button_ctrl, enabled, static_cast<int>(st), static_cast<long long>(rc), ex.message);
        return 0;
    }
    return 1;
#else
    (void)enabled;
    return 0;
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

void* Phase6Services::find_source_cell(const void* inventory, size_t map_offset, nm_item_snapshot_t& item) noexcept {
    item.item_id = 0;
    if (item.grid_x < 0 || item.grid_y < 0) return nullptr;
    void* source = nullptr;
    visit_inventory_slots(inventory, map_offset, [&](uint32_t id, void* entity, int32_t x, int32_t y) {
        if (x != item.grid_x || y != item.grid_y || !ptr_readable_p6(entity, 0x10u)) return true;
        source = entity;
        item.item_id = id;
        return false;
    });
    return source;
}

#if defined(_WIN32)
void* Phase6Services::resolve_use_source_unguarded(nm_build_id_t bid, uint64_t base, void* instance_client, nm_item_snapshot_t& item) {
    if (!item.inventory_id || item.grid_x < 0 || item.grid_y < 0) return nullptr;
    SharedPtrRaw inventory{};
    if (!lookup_inventory_p6(bid, base, instance_client, item.inventory_id, inventory)) return nullptr;
    void* entity = find_source_cell(inventory.ptr, off_or_p6(bid, "items.inventory.slot_map", 0x188u), item);
    release_shared_ptr_p6(inventory);
    return entity;
}
#endif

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
        visit_inventory_slots(sp.ptr, map_off, [c](uint32_t id, void* entity, int32_t x, int32_t y) {
            if (c->count < c->cap) {
                nm_item_snapshot_t& dst = c->out_buf[c->count++];
                dst = {};
                dst.inventory_id = c->inv_id;
                dst.item_id = id;
                dst.grid_x = x;
                dst.grid_y = y;
                Phase1Services::populate_item_snapshot_unguarded(c->bid, c->base, entity, dst);
            }
            ++c->total;
            return true;
        });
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

        // Persist selected filter name into Options ConfigStore [UI] item_filter / hard_mode_item_filter
        // (verified at 0x1930b80 -> 0x1931410 -> 0x19191b0 -> 0x190cf60/0x192a340) before calling filter_select_apply(mgr, 0).
        const uint64_t fn_get_cfg = sym_addr_p6(c->bid, c->base, "items.options_get_config_store");
        const uint64_t fn_set_str = sym_addr_p6(c->bid, c->base, "items.config_store_set_string");
        if (fn_get_cfg == 0 || fn_set_str == 0) return -3;

        using GetCfgFn = void**(NM_CALL*)(void*);
        void** cfg_slot = reinterpret_cast<GetCfgFn>(static_cast<uintptr_t>(fn_get_cfg))(opt);
        void* cfg = nullptr;
        if (!cfg_slot || !read_mem_p6(cfg_slot, 0, cfg) || !cfg) return -1;

        const std::wstring matched_w = utf8_to_wide_p6(read_msvc_ws16_safe(matched + 0x20u).c_str());
        static const uint16_t kSectionUi[] = {'U', 'I', 0};
        static const uint16_t kKeyNormal[] = {'i','t','e','m','_','f','i','l','t','e','r', 0};
        static const uint16_t kKeyHard[]   = {'h','a','r','d','_','m','o','d','e','_','i','t','e','m','_','f','i','l','t','e','r', 0};
        const WStringView16 sec_v{kSectionUi, 2u};
        const WStringView16 key_v{(entry_kind == 2u) ? kKeyHard : kKeyNormal, (entry_kind == 2u) ? 21u : 11u};
        const WStringView16 val_v{reinterpret_cast<const uint16_t*>(matched_w.c_str()), matched_w.size()};
        using SetStrFn = void(NM_CALL*)(void*, const WStringView16*, const WStringView16*, const WStringView16*);
        reinterpret_cast<SetStrFn>(static_cast<uintptr_t>(fn_set_str))(cfg, &sec_v, &key_v, &val_v);

        using ApplyFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<ApplyFn>(static_cast<uintptr_t>(c->fn_apply))(mgr, 0u);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -3) return NM_ERR_SYMBOL_NOT_FOUND;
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

        // Place parsed ItemFilter at ctrl_buf+0x10 so vtable_filter_ctrl_block[0](ctrl_buf) destroys
        // BOTH ~MsvcWString (+0x30) and ~vector<ItemFilterRule> (+0x18) with zero heap leak!
        alignas(16) uint8_t ctrl_buf[0x60] = {};
        uint8_t* parsed_filter = ctrl_buf + 0x10u;
        alignas(16) MsvcWString16 err_out{};
        std::memset(&err_out, 0, sizeof(err_out));
        err_out.cap = 7u;

        // Verified at 0xe13a00: ItemFilter* Parse(ItemFilter* out, const std::wstring* text, uint32_t kind, std::wstring* errOut)
        using ParseFn = void*(NM_CALL*)(void*, const void*, uint32_t, void*);
        reinterpret_cast<ParseFn>(static_cast<uintptr_t>(c->fn_parse))(parsed_filter, &text_ws, 1u, &err_out);

        // Verified at 0xe15970: bool Match(const ItemFilter* filter, ItemFilterStyle* outStyle, Entity* itemEntity)
        alignas(16) uint8_t style_buf[0x40] = {};
        using MatchFn = uint8_t(NM_CALL*)(const void*, void*, void*);
        (void)reinterpret_cast<MatchFn>(static_cast<uintptr_t>(c->fn_match))(parsed_filter, style_buf, item_ent);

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
        const uint64_t ctrl_vt_addr = sym_addr_p6(c->bid, c->base, "items.vtable_filter_ctrl_block");
        bool destroyed_full = false;
        if (ctrl_vt_addr != 0) {
            auto** cvt = reinterpret_cast<void**>(static_cast<uintptr_t>(ctrl_vt_addr));
            if (ptr_readable_p6(cvt, sizeof(void*)) && cvt[0]) {
                using DestroyCtrlFn = void(NM_CALL*)(void*);
                reinterpret_cast<DestroyCtrlFn>(cvt[0])(ctrl_buf);
                destroyed_full = true;
            }
        }
        if (!destroyed_full) {
            destroy_msvc_ws_p6(c->bid, c->base, *reinterpret_cast<MsvcWString16*>(parsed_filter + 0x20u));
        }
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

// ============================================================================
// Stage 2 Batch 1: Deep Item Inspection (Slots 201..203)
// ============================================================================

nm_status_t Phase6Services::parse_magic_properties_mods(
    const void*    magic_props,
    uint32_t       mod_kind_mask,
    uint8_t        fractured_count,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total) noexcept {
    if (!magic_props || !out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;

    // MagicProperties vector offsets (verified on BOTH ModsComponent+0x38 and ObjectMagicProperties+0xc8):
    //   +0x88 implicit, +0xa0 explicit, +0xb8 enchant, +0xd0 scourge, +0xe8 hidden
    struct KindSpec {
        uint32_t kind;
        uint32_t mask_bit;
        size_t   begin_off;
        size_t   end_off;
    };
    static constexpr KindSpec kKinds[] = {
        {NM_ITEM_MOD_IMPLICIT, NM_ITEM_MOD_MASK_IMPLICIT, 0x88u, 0x90u},
        {NM_ITEM_MOD_EXPLICIT, NM_ITEM_MOD_MASK_EXPLICIT, 0xA0u, 0xA8u},
        {NM_ITEM_MOD_ENCHANT,  NM_ITEM_MOD_MASK_ENCHANT,  0xB8u, 0xC0u},
        {NM_ITEM_MOD_SCOURGE,  NM_ITEM_MOD_MASK_SCOURGE,  0xD0u, 0xD8u},
        {NM_ITEM_MOD_HIDDEN,   NM_ITEM_MOD_MASK_HIDDEN,   0xE8u, 0xF0u},
    };
    constexpr size_t kModRecordStride = 0x38u;
    const uint32_t eff_mask = (mod_kind_mask == 0u) ? 0x1Fu : mod_kind_mask;
    const uint32_t eff_cap = (out_buf != nullptr) ? capacity : 0u;
    uint32_t written = 0;
    uint32_t total = 0;

    for (const auto& ks : kKinds) {
        if ((eff_mask & ks.mask_bit) == 0u) continue;
        const uint8_t* vbegin = nullptr;
        const uint8_t* vend = nullptr;
        if (!read_mem_p6(magic_props, ks.begin_off, vbegin) ||
            !read_mem_p6(magic_props, ks.end_off, vend) ||
            !vbegin || !vend || vend <= vbegin) {
            continue;
        }
        const size_t byte_len = static_cast<size_t>(vend - vbegin);
        if ((byte_len % kModRecordStride) != 0u) continue;
        const size_t n = std::min<size_t>(byte_len / kModRecordStride, 64u);
        if (!ptr_readable_p6(vbegin, n * kModRecordStride)) continue;

        for (size_t i = 0; i < n; ++i) {
            const uint8_t* rec = vbegin + i * kModRecordStride;
            if (written < eff_cap) {
                auto& dst = out_buf[written++];
                std::memset(&dst, 0, sizeof(dst));
                dst.struct_size = sizeof(dst);
                dst.mod_kind = ks.kind;
                dst.is_fractured = (ks.kind == NM_ITEM_MOD_EXPLICIT && i < fractured_count) ? 1u : 0u;

                const int32_t* val_b = nullptr;
                const int32_t* val_e = nullptr;
                if (read_mem_p6(rec, 0x00u, val_b) && read_mem_p6(rec, 0x08u, val_e) &&
                    val_b && val_e && val_e > val_b) {
                    const size_t vn = std::min<size_t>(static_cast<size_t>(val_e - val_b), 8u);
                    if (ptr_readable_p6(val_b, vn * sizeof(int32_t))) {
                        std::memcpy(dst.values, val_b, vn * sizeof(int32_t));
                        dst.value_count = static_cast<uint32_t>(vn);
                    }
                }

                const uint8_t* row = nullptr;
                if (read_mem_p6(rec, 0x28u, row) && row) {
                    const uint16_t* id_ptr = nullptr;
                    const uint16_t* name_ptr = nullptr;
                    if (read_mem_p6(row, 0x00u, id_ptr) && id_ptr) {
                        copy_utf8_fixed_p6(dst.id, sizeof(dst.id), read_c_wstr16_safe(id_ptr));
                    }
                    (void)read_mem_p6(row, 0x08u, dst.hash16);
                    (void)read_mem_p6(row, 0x5Eu, dst.domain);
                    if (read_mem_p6(row, 0x62u, name_ptr) && name_ptr) {
                        copy_utf8_fixed_p6(dst.name, sizeof(dst.name), read_c_wstr16_safe(name_ptr));
                    }
                    (void)read_mem_p6(row, 0x6Au, dst.generation_type);
                    (void)read_mem_p6(row, 0x265u, dst.hash32);
                    dst.is_crafted = (dst.domain == 9) ? 1u : 0u;
                }
            }
            ++total;
        }
    }

    *out_count = written;
    *out_total = total;
    return NM_OK;
}

nm_status_t Phase6Services::parse_sockets_component(
    const void*        sockets_comp,
    nm_item_sockets_t* out_sockets) noexcept {
    if (!sockets_comp || !out_sockets) return NM_ERR_INVALID_ARG;
    std::memset(out_sockets, 0, sizeof(*out_sockets));
    out_sockets->struct_size = sizeof(*out_sockets);

    int32_t raw_colors[6] = {};
    if (!read_mem_p6(sockets_comp, 0x10u, raw_colors)) return NM_ERR_GAME_EXCEPTION;
    uint32_t color_cnt = 0;
    for (int i = 0; i < 6; ++i) {
        if (raw_colors[i] > 0 && raw_colors[i] <= 255) {
            out_sockets->colors[i] = static_cast<uint8_t>(raw_colors[i]);
            ++color_cnt;
        }
    }

    const uint8_t* lbegin = nullptr;
    const uint8_t* lend = nullptr;
    uint32_t link_sum = 0;
    if (read_mem_p6(sockets_comp, 0x28u, lbegin) && read_mem_p6(sockets_comp, 0x30u, lend) &&
        lbegin && lend && lend > lbegin) {
        const size_t gn = std::min<size_t>(static_cast<size_t>(lend - lbegin), 6u);
        if (ptr_readable_p6(lbegin, gn)) {
            for (size_t i = 0; i < gn; ++i) {
                out_sockets->link_groups[i] = lbegin[i];
                link_sum += lbegin[i];
            }
            out_sockets->link_group_count = static_cast<uint32_t>(gn);
        }
    }
    out_sockets->socket_count = std::min<uint32_t>(std::max(color_cnt, link_sum), 6u);

    void* gems[6] = {};
    if (read_mem_p6(sockets_comp, 0x48u, gems)) {
        std::memcpy(out_sockets->socketed_gems, gems, sizeof(gems));
    }
    uint8_t hidden = 0;
    if (read_mem_p6(sockets_comp, 0x78u, hidden)) {
        out_sockets->hidden_sockets = hidden ? 1u : 0u;
    }
    return NM_OK;
}

nm_status_t Phase6Services::item_get_details(void* item_entity, nm_item_details_t* out_details) const {
    if (!item_entity || !out_details) return NM_ERR_INVALID_ARG;
    std::memset(out_details, 0, sizeof(*out_details));
    out_details->struct_size = sizeof(*out_details);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t      bid;
        uint64_t           base;
        void*              ent;
        nm_item_details_t* out;
    } ctx{build_id_, image_base_, item_entity, out_details};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        auto* o = c->out;

        if (void* base_comp = get_comp_p6(c->bid, c->base, "items.get_base_component", c->ent)) {
            void* bs = nullptr;
            if (read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.static_data", 0x10u), bs) && bs) {
                (void)read_mem_p6(bs, off_or_p6(c->bid, "items.base_static.base_hash32", 0x8Cu), o->base_hash32);
            }
            uint8_t ilvl_fb = 0;
            if (read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.item_level_fallback", 0xC5u), ilvl_fb)) {
                o->item_level = ilvl_fb;
            }
            (void)read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.influences_mask", 0xC6u), o->influences_mask);
            uint8_t flags = 0;
            if (read_mem_p6(base_comp, off_or_p6(c->bid, "items.base_comp.flags", 0xC7u), flags)) {
                o->corrupted = (flags & 0x01u) ? 1u : 0u;
                o->account_bound = (flags & 0x08u) ? 1u : 0u;
            }
        }

        if (void* mods_comp = get_comp_p6(c->bid, c->base, "items.get_mods_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_MODS;
            uint8_t deser = 1;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.deserialised", 0x2E2u), deser) && deser == 0u) {
                const uint64_t fn_deser = sym_addr_p6(c->bid, c->base, "items.mods_ensure_deserialised");
                if (fn_deser != 0) {
                    using DeserFn = void(NM_CALL*)(void*);
                    reinterpret_cast<DeserFn>(static_cast<uintptr_t>(fn_deser))(mods_comp);
                }
            }
            uint8_t idf = 0;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.identified", 0xB0u), idf)) o->identified = idf ? 1u : 0u;
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.fractured_count", 0xB2u), o->fractured_count);
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.rarity", 0xB4u), o->rarity);
            int32_t ilvl = 0;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.item_level", 0x2B8u), ilvl) && ilvl > 0) {
                o->item_level = static_cast<uint32_t>(ilvl);
            }
            (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.req_level", 0x2BCu), o->req_level);
            uint8_t ms = 0, cu = 0, mir = 0, spl = 0, foil = 0, syn = 0;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.memory_strands", 0x2DBu), ms)) o->memory_strands = ms;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.cannot_use", 0x2DEu), cu)) o->cannot_use = cu ? 1u : 0u;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.mirrored", 0x2DFu), mir)) o->mirrored = mir ? 1u : 0u;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.split", 0x2E0u), spl)) o->split = spl ? 1u : 0u;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.foil", 0x2E3u), foil)) o->foil = foil ? 1u : 0u;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.synthesised", 0x2E5u), syn)) o->synthesised = syn ? 1u : 0u;

            // Assemble item name from WordsRowRef vector (Mods+0x38) or custom_name (Mods+0x50).
            std::string full_name;
            const uint8_t* wb = nullptr;
            const uint8_t* we = nullptr;
            if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.name_words_begin", 0x38u), wb) &&
                read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.name_words_end", 0x40u), we) &&
                wb && we && we > wb) {
                const size_t wn = std::min<size_t>(static_cast<size_t>(we - wb) / 0x10u, 12u);
                if (ptr_readable_p6(wb, wn * 0x10u)) {
                    for (size_t i = 0; i < wn; ++i) {
                        const uint8_t* wrow = nullptr;
                        const uint16_t* wtxt = nullptr;
                        if (read_mem_p6(wb + i * 0x10u, 0, wrow) && wrow && read_mem_p6(wrow, 0x04u, wtxt) && wtxt) {
                            const std::string piece = read_c_wstr16_safe(wtxt);
                            if (!piece.empty()) {
                                if (!full_name.empty()) full_name.push_back(' ');
                                full_name += piece;
                            }
                        }
                    }
                }
            }
            if (full_name.empty()) {
                full_name = read_msvc_ws16_safe(
                    static_cast<const uint8_t*>(mods_comp) + off_or_p6(c->bid, "items.mods_comp.custom_name", 0x50u));
            }
            copy_utf8_fixed_p6(o->item_name, sizeof(o->item_name), full_name);

            // Detect Exarch (0x1c) / Eater (0x1d) Eldritch implicit generation types -> influences_mask bits 6 & 7.
            nm_item_mod_t imp[16] = {};
            uint32_t icnt = 0, itot = 0;
            if (Phase6Services::parse_magic_properties_mods(
                    static_cast<const uint8_t*>(mods_comp) + 0x38u,
                    NM_ITEM_MOD_MASK_IMPLICIT, 0u, imp, 16u, &icnt, &itot) == NM_OK) {
                for (uint32_t i = 0; i < icnt; ++i) {
                    if (imp[i].generation_type == 0x1C) o->influences_mask |= 0x40u;
                    if (imp[i].generation_type == 0x1D) o->influences_mask |= 0x80u;
                }
            }
        }

        if (void* qual = get_comp_p6(c->bid, c->base, "items.get_quality_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_QUALITY;
            (void)read_mem_p6(qual, off_or_p6(c->bid, "items.quality_comp.quality", 0x18u), o->quality);
        }
        if (get_comp_p6(c->bid, c->base, "items.get_sockets_component", c->ent) != nullptr) {
            o->has_flags |= NM_ITEM_HAS_SOCKETS;
        }
        if (void* gem = get_comp_p6(c->bid, c->base, "items.get_skill_gem_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_GEM;
            (void)read_mem_p6(gem, off_or_p6(c->bid, "items.skill_gem_comp.flags", 0x10u), o->gem_flags);
            (void)read_mem_p6(gem, off_or_p6(c->bid, "items.skill_gem_comp.experience", 0x28u), o->gem_experience);
            (void)read_mem_p6(gem, off_or_p6(c->bid, "items.skill_gem_comp.level", 0x2Cu), o->gem_level);
            void* gstatic = nullptr;
            if (read_mem_p6(gem, off_or_p6(c->bid, "items.skill_gem_comp.static_data", 0x20u), gstatic) && gstatic) {
                (void)read_mem_p6(gstatic, 0x28u, o->gem_max_level);
            }
        }
        if (void* mp = get_comp_p6(c->bid, c->base, "items.get_map_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_MAP;
            const uint64_t fn_tier = sym_addr_p6(c->bid, c->base, "items.map_get_tier");
            if (fn_tier != 0) {
                using TierFn = int32_t(NM_CALL*)(void*);
                o->map_tier = reinterpret_cast<TierFn>(static_cast<uintptr_t>(fn_tier))(mp);
            } else {
                uint8_t has_ov = 0, ov = 0;
                (void)read_mem_p6(mp, off_or_p6(c->bid, "items.map_comp.has_tier_override", 0x19u), has_ov);
                if (has_ov && read_mem_p6(mp, off_or_p6(c->bid, "items.map_comp.tier_override", 0x18u), ov)) {
                    o->map_tier = ov;
                } else {
                    void* mstatic = nullptr;
                    uint32_t bt = 0;
                    if (read_mem_p6(mp, off_or_p6(c->bid, "items.map_comp.static_data", 0x10u), mstatic) &&
                        mstatic && read_mem_p6(mstatic, 0x40u, bt)) {
                        o->map_tier = static_cast<int32_t>(bt);
                    }
                }
            }
        } else if (void* mk = get_comp_p6(c->bid, c->base, "items.get_map_key_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_MAP;
            void* mks = nullptr;
            void* mkr = nullptr;
            uint32_t mt = 0;
            if (read_mem_p6(mk, off_or_p6(c->bid, "items.map_key_comp.static_data", 0x10u), mks) && mks &&
                read_mem_p6(mks, 0x10u, mkr) && mkr && read_mem_p6(mkr, 0x10u, mt)) {
                o->map_tier = static_cast<int32_t>(mt);
            }
        }

        auto call_i32_1arg = [&](std::string_view sym, void* obj) -> int32_t {
            const uint64_t f = sym_addr_p6(c->bid, c->base, sym);
            if (f == 0 || !obj) return 0;
            using Fn = int32_t(NM_CALL*)(void*);
            return reinterpret_cast<Fn>(static_cast<uintptr_t>(f))(obj);
        };
        auto call_i32_flag0 = [&](std::string_view sym, void* obj) -> int32_t {
            const uint64_t f = sym_addr_p6(c->bid, c->base, sym);
            if (f == 0 || !obj) return 0;
            using Fn = int32_t(NM_CALL*)(void*, int32_t);
            return reinterpret_cast<Fn>(static_cast<uintptr_t>(f))(obj, 0);
        };
        if (void* arm = get_comp_p6(c->bid, c->base, "items.get_armour_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_ARMOUR;
            o->armour        = call_i32_flag0("items.armour_get_armour", arm);
            o->evasion       = call_i32_flag0("items.armour_get_evasion", arm);
            o->energy_shield = call_i32_flag0("items.armour_get_energy_shield", arm);
            o->ward          = call_i32_flag0("items.armour_get_ward", arm);
        }
        if (void* shield = lookup_component_by_name_p6(c->bid, c->base, c->ent, "Shield")) {
            o->block_chance = call_i32_1arg("items.shield_get_block", shield);
        }
        if (void* weap = get_comp_p6(c->bid, c->base, "items.get_weapon_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_WEAPON;
            void* wdata = static_cast<uint8_t*>(weap) + off_or_p6(c->bid, "items.weapon_comp.weapon_data", 0x10u);
            o->phys_min       = call_i32_flag0("items.weapon_get_phys_min", wdata);
            o->phys_max       = call_i32_flag0("items.weapon_get_phys_max", wdata);
            o->fire_min       = call_i32_flag0("items.weapon_get_fire_min", wdata);
            o->fire_max       = call_i32_flag0("items.weapon_get_fire_max", wdata);
            o->cold_min       = call_i32_flag0("items.weapon_get_cold_min", wdata);
            o->cold_max       = call_i32_flag0("items.weapon_get_cold_max", wdata);
            o->lightning_min  = call_i32_flag0("items.weapon_get_lightning_min", wdata);
            o->lightning_max  = call_i32_flag0("items.weapon_get_lightning_max", wdata);
            o->chaos_min      = call_i32_flag0("items.weapon_get_chaos_min", wdata);
            o->chaos_max      = call_i32_flag0("items.weapon_get_chaos_max", wdata);
            o->crit_chance    = call_i32_1arg("items.weapon_get_crit_chance", wdata);
            o->attack_time_ms = call_i32_1arg("items.weapon_get_attack_time_ms", wdata);
            o->weapon_range   = call_i32_1arg("items.weapon_get_range", wdata);
            if (o->weapon_range == 0) {
                void* wstatic = nullptr;
                if (read_mem_p6(weap, off_or_p6(c->bid, "items.weapon_comp.static_data", 0x20u), wstatic) && wstatic) {
                    (void)read_mem_p6(wstatic, 0x18u, o->weapon_range);
                }
            }
        }
        if (void* chg = get_comp_p6(c->bid, c->base, "items.get_charges_component", c->ent)) {
            o->has_flags |= NM_ITEM_HAS_CHARGES;
            (void)read_mem_p6(chg, off_or_p6(c->bid, "items.charges_comp.current", 0x18u), o->current_charges);
            o->max_charges = call_i32_flag0("items.charges_get_max", chg);
            const uint64_t fn_cpu = sym_addr_p6(c->bid, c->base, "items.charges_get_per_use");
            if (fn_cpu != 0) {
                using PerUseFn = int32_t(NM_CALL*)(void*, int32_t, uint8_t);
                o->charges_per_use = reinterpret_cast<PerUseFn>(static_cast<uintptr_t>(fn_cpu))(chg, 0, 0u);
            }
        }
        return 0;
    };
    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, nullptr, &ex);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::item_list_mods(
    void*          item_entity,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total) const {
    if (!item_entity || !out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        void*          ent;
        uint32_t       mask;
        nm_item_mod_t* out_buf;
        uint32_t       cap;
        uint32_t       cnt = 0;
        uint32_t       tot = 0;
    } ctx{build_id_, image_base_, item_entity, mod_kind_mask, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* mods_comp = get_comp_p6(c->bid, c->base, "items.get_mods_component", c->ent);
        if (!mods_comp) return 0;
        uint8_t deser = 1;
        if (read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.deserialised", 0x2E2u), deser) && deser == 0u) {
            const uint64_t fn_deser = sym_addr_p6(c->bid, c->base, "items.mods_ensure_deserialised");
            if (fn_deser != 0) {
                using DeserFn = void(NM_CALL*)(void*);
                reinterpret_cast<DeserFn>(static_cast<uintptr_t>(fn_deser))(mods_comp);
            }
        }
        uint8_t frac = 0;
        (void)read_mem_p6(mods_comp, off_or_p6(c->bid, "items.mods_comp.fractured_count", 0xB2u), frac);
        (void)Phase6Services::parse_magic_properties_mods(
            static_cast<const uint8_t*>(mods_comp) + 0x38u,
            c->mask, frac, c->out_buf, c->cap, &c->cnt, &c->tot);
        return 0;
    };
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, nullptr, &ex);
    if (st != NM_OK) return st;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)mod_kind_mask; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::item_get_sockets(void* item_entity, nm_item_sockets_t* out_sockets) const {
    if (!item_entity || !out_sockets) return NM_ERR_INVALID_ARG;
    std::memset(out_sockets, 0, sizeof(*out_sockets));
    out_sockets->struct_size = sizeof(*out_sockets);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t      bid;
        uint64_t           base;
        void*              ent;
        nm_item_sockets_t* out;
        nm_status_t        status = NM_OK;
    } ctx{build_id_, image_base_, item_entity, out_sockets, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* sock = get_comp_p6(c->bid, c->base, "items.get_sockets_component", c->ent);
        if (!sock) {
            c->status = NM_ERR_NOT_FOUND;
            return -1;
        }
        c->status = Phase6Services::parse_sockets_component(sock, c->out);
        return (c->status == NM_OK) ? 0 : -2;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st != NM_OK) ? st : ctx.status;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Stage 2 Batch 2: Active Buffs / Debuffs / Flasks (Slots 204..205)
// ============================================================================

bool Phase6Services::parse_buff_record(
    const void*     buff_ptr,
    float           remaining_override,
    int32_t         charges_override,
    nm_buff_info_t* out_buff) noexcept {
    if (!buff_ptr || !out_buff) return false;
    uint8_t flags = 0;
    if (!read_mem_p6(buff_ptr, 0xD0u, flags)) return false;
    if ((flags & 0x10u) != 0u) return false; // REMOVED/INACTIVE

    std::memset(out_buff, 0, sizeof(*out_buff));
    out_buff->struct_size = sizeof(*out_buff);
    out_buff->flags = flags;
    (void)read_mem_p6(buff_ptr, 0x18u, out_buff->duration);
    (void)read_mem_p6(buff_ptr, 0x1Cu, out_buff->time_left);
    if (std::isfinite(remaining_override) && remaining_override >= 0.0f) {
        out_buff->time_left = remaining_override;
    }
    (void)read_mem_p6(buff_ptr, 0x20u, out_buff->time_rate);
    (void)read_mem_p6(buff_ptr, 0x28u, out_buff->source_entity_id);
    (void)read_mem_p6(buff_ptr, 0x3Eu, out_buff->skill_id);
    int16_t raw_charges = 0;
    (void)read_mem_p6(buff_ptr, 0x40u, raw_charges);
    out_buff->charges = (charges_override >= 0) ? charges_override : static_cast<int32_t>(raw_charges);
    (void)read_mem_p6(buff_ptr, 0x42u, out_buff->flask_slot);
    (void)read_mem_p6(buff_ptr, 0x9Cu, out_buff->instance_id);
    (void)read_mem_p6(buff_ptr, 0x118u, out_buff->display_mode);

    const uint8_t* def_row = nullptr;
    if (read_mem_p6(buff_ptr, 0x08u, def_row) && def_row) {
        const uint16_t* id_ptr = nullptr;
        const uint16_t* name_ptr = nullptr;
        if (read_mem_p6(def_row, 0x00u, id_ptr) && id_ptr) {
            copy_utf8_fixed_p6(out_buff->id, sizeof(out_buff->id), read_c_wstr16_safe(id_ptr));
        }
        uint8_t inv = 0, rem = 0;
        if (read_mem_p6(def_row, 0x10u, inv)) out_buff->is_invisible = inv ? 1u : 0u;
        if (read_mem_p6(def_row, 0x11u, rem)) out_buff->is_removable = rem ? 1u : 0u;
        if (read_mem_p6(def_row, 0x12u, name_ptr) && name_ptr) {
            copy_utf8_fixed_p6(out_buff->name, sizeof(out_buff->name), read_c_wstr16_safe(name_ptr));
        }
        int32_t cat = 0;
        if (read_mem_p6(def_row, 0x67u, cat)) {
            out_buff->buff_category = cat;
            out_buff->is_debuff = (cat == 2 || cat == 5 || cat == 11 || cat == 14) ? 1u : 0u;
            out_buff->is_flask  = (cat == 4 || cat == 17) ? 1u : 0u;
        }
    }
    return true;
}

nm_status_t Phase6Services::world_list_entity_buffs(
    uint32_t        entity_id,
    nm_buff_info_t* out_buf,
    uint32_t        capacity,
    uint32_t*       out_count,
    uint32_t*       out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t   bid;
        uint64_t        base;
        uint32_t        eid;
        nm_buff_info_t* out_buf;
        uint32_t        cap;
        uint32_t        cnt = 0;
        uint32_t        tot = 0;
    } ctx{build_id_, image_base_, entity_id, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* buffs = get_comp_p6(c->bid, c->base, "components.get_buffs", ent);
        if (!buffs) return 0;

        void** begin = nullptr;
        void** end = nullptr;
        if (!read_mem_p6(buffs, off_or_p6(c->bid, "components.buffs.active_begin", 0x160u), begin) ||
            !read_mem_p6(buffs, off_or_p6(c->bid, "components.buffs.active_end", 0x168u), end) ||
            !begin || !end || end <= begin) {
            return 0;
        }
        const size_t n = std::min<size_t>(static_cast<size_t>(end - begin), 256u);
        if (!ptr_readable_p6(begin, n * sizeof(void*))) return 0;

        const uint32_t eff_cap = (c->out_buf != nullptr) ? c->cap : 0u;
        for (size_t i = 0; i < n; ++i) {
            nm_buff_info_t info{};
            if (!read_buff_live_p6(c->bid, c->base, buffs, begin[i], info)) continue;
            if (c->cnt < eff_cap) {
                c->out_buf[c->cnt++] = info;
            }
            ++c->tot;
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)entity_id; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_set_buff_callback(nm_buff_event_callback_t cb, void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        g_buff_cb = cb;
        g_buff_ud = cb ? user_data : nullptr;
    }
    g_has_buff_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

// ============================================================================
// Stage 2 Batch 3: Player Identity, Lifecycle & Actor/Skills (Slots 206..210)
// ============================================================================

void Phase6Services::decode_player_class_byte(
    uint8_t  class_byte,
    uint8_t& out_class_id,
    uint8_t& out_ascendancy_id) noexcept {
    out_class_id = static_cast<uint8_t>(class_byte & 0x1Fu);
    out_ascendancy_id = static_cast<uint8_t>((class_byte >> 6) | ((class_byte >> 3) & 0x04u));
}

nm_status_t Phase6Services::parse_deployed_objects_buffer(
    const uint8_t*        vec_begin,
    const uint8_t*        vec_end,
    nm_deployed_object_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) noexcept {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
    if (!vec_begin && !vec_end) return NM_OK;
    if (!vec_begin || !vec_end || vec_end < vec_begin) return NM_ERR_GAME_EXCEPTION;
    constexpr size_t kStride = 0x0Cu;
    const size_t byte_len = static_cast<size_t>(vec_end - vec_begin);
    if ((byte_len % kStride) != 0u) return NM_ERR_GAME_EXCEPTION;
    const size_t n = std::min<size_t>(byte_len / kStride, 256u);
    if (n > 0 && !ptr_readable_p6(vec_begin, n * kStride)) return NM_ERR_GAME_EXCEPTION;

    const uint32_t eff_cap = (out_buf != nullptr) ? capacity : 0u;
    uint32_t written = 0;
    for (size_t i = 0; i < n; ++i) {
        if (written < eff_cap) {
            const uint8_t* e = vec_begin + i * kStride;
            auto& dst = out_buf[written++];
            std::memset(&dst, 0, sizeof(dst));
            (void)read_mem_p6(e, 0x00u, dst.entity_id);
            (void)read_mem_p6(e, 0x04u, dst.object_type_id);
            (void)read_mem_p6(e, 0x08u, dst.skill_id);
        }
    }
    *out_count = written;
    *out_total = static_cast<uint32_t>(n);
    return NM_OK;
}

nm_status_t Phase6Services::world_get_player_identity(
    uint32_t              entity_id,
    nm_player_identity_t* out_identity) const {
    if (!out_identity) return NM_ERR_INVALID_ARG;
    std::memset(out_identity, 0, sizeof(*out_identity));
    out_identity->struct_size = sizeof(*out_identity);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t         bid;
        uint64_t              base;
        uint32_t              eid;
        nm_player_identity_t* out;
    } ctx{build_id_, image_base_, entity_id, out_identity};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* player = get_comp_p6(c->bid, c->base, "components.get_player", ent);
        if (!player) return -2;

        auto* o = c->out;
        (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.id", 0x88u), o->entity_id);
        (void)read_mem_p6(player, off_or_p6(c->bid, "components.player.allocation_key", 0x188u), o->allocation_key);
        (void)read_mem_p6(player, off_or_p6(c->bid, "components.player.experience", 0x18Cu), o->experience);
        (void)read_mem_p6(player, off_or_p6(c->bid, "components.player.portrait_frame", 0x1A8u), o->portrait_frame);
        (void)read_mem_p6(player, off_or_p6(c->bid, "components.player.portrait_id", 0x1AAu), o->portrait_id);
        (void)read_mem_p6(player, off_or_p6(c->bid, "components.player.level", 0x1ACu), o->level);
        const std::string cname = read_msvc_ws16_safe(
            static_cast<const uint8_t*>(player) + off_or_p6(c->bid, "components.player.character_name", 0x168u));
        copy_utf8_fixed_p6(o->character_name, sizeof(o->character_name), cname);

        if (void* pclass = get_comp_p6(c->bid, c->base, "components.get_player_class", ent)) {
            uint8_t cb = 0;
            if (read_mem_p6(pclass, off_or_p6(c->bid, "components.player_class.class_byte", 0x158u), cb)) {
                Phase6Services::decode_player_class_byte(cb, o->class_id, o->ascendancy_id);
            }
        }
        if (void* life = get_comp_p6(c->bid, c->base, "components.get_life", ent)) {
            uint8_t die_p = 0;
            int32_t cur_hp = 1;
            (void)read_mem_p6(life, off_or_p6(c->bid, "components.life.die_processed", 0x269u), die_p);
            (void)read_mem_p6(life, off_or_p6(c->bid, "components.life.cur_hp", 0x1A8u), cur_hp);
            if (die_p != 0u || cur_hp <= 0) o->is_dead = 1u;
        }
        if (void* actor = get_comp_p6(c->bid, c->base, "components.get_actor", ent)) {
            uint8_t aflags = 0;
            if (read_mem_p6(actor, off_or_p6(c->bid, "components.actor.flags", 0x218u), aflags) && (aflags & 0x40u) != 0u) {
                o->is_dead = 1u;
            }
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

nm_status_t Phase6Services::world_set_player_lifecycle_callback(
    nm_player_lifecycle_callback_t cb,
    void*                          user_data) {
    {
        std::lock_guard<std::mutex> lock(g_p6_cb_mutex);
        g_player_lc_cb = cb;
        g_player_lc_ud = cb ? user_data : nullptr;
    }
    g_has_player_lc_cb.store(cb != nullptr, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase6Services::world_get_actor_state(uint32_t entity_id, nm_actor_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t     bid;
        uint64_t          base;
        uint32_t          eid;
        nm_actor_state_t* out;
    } ctx{build_id_, image_base_, entity_id, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* actor = get_comp_p6(c->bid, c->base, "components.get_actor", ent);
        if (!actor) return -2;

        auto* o = c->out;
        (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.id", 0x88u), o->entity_id);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.flags", 0x218u), o->flags);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.flags2", 0x219u), o->flags2);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.current_animation_id", 0x248u), o->current_animation_id);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.prev_animation_id", 0x274u), o->prev_animation_id);

        void* cur_act = nullptr;
        if (read_mem_p6(actor, off_or_p6(c->bid, "components.actor.current_action", 0x1B0u), cur_act) && cur_act) {
            (void)read_mem_p6(cur_act, 0x118u, o->current_skill_id);
            (void)read_mem_p6(cur_act, 0x11Au, o->current_action_seq);
            (void)read_mem_p6(cur_act, 0x122u, o->current_action_flags);
            void* target = nullptr;
            if (read_mem_p6(cur_act, 0x128u, target) && target) {
                (void)read_mem_p6(target, off_or_p6(c->bid, "world.entity.id", 0x88u), o->current_target_entity_id);
            }
            (void)read_mem_p6(cur_act, 0x130u, o->current_target_grid_x);
            (void)read_mem_p6(cur_act, 0x134u, o->current_target_grid_y);
        }
        void* q_act = nullptr;
        if (read_mem_p6(actor, off_or_p6(c->bid, "components.actor.queued_action", 0x1B8u), q_act) && q_act) {
            (void)read_mem_p6(q_act, 0x118u, o->queued_skill_id);
        }
        const uint8_t* sb = nullptr;
        const uint8_t* se = nullptr;
        if (read_mem_p6(actor, off_or_p6(c->bid, "components.actor.skills_begin", 0x6F0u), sb) &&
            read_mem_p6(actor, off_or_p6(c->bid, "components.actor.skills_end", 0x6F8u), se) &&
            sb && se && se >= sb) {
            o->skill_count = static_cast<uint32_t>((se - sb) / 0x10u);
        }
        const uint8_t* db = nullptr;
        const uint8_t* de = nullptr;
        if (read_mem_p6(actor, off_or_p6(c->bid, "components.actor.deployed_objects_begin", 0x740u), db) &&
            read_mem_p6(actor, off_or_p6(c->bid, "components.actor.deployed_objects_end", 0x748u), de) &&
            db && de && de >= db) {
            o->deployed_count = static_cast<uint32_t>((de - db) / 0x0Cu);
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

nm_status_t Phase6Services::world_list_actor_skills(
    uint32_t          entity_id,
    nm_actor_skill_t* out_buf,
    uint32_t          capacity,
    uint32_t*         out_count,
    uint32_t*         out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t     bid;
        uint64_t          base;
        uint32_t          eid;
        nm_actor_skill_t* out_buf;
        uint32_t          cap;
        uint32_t          cnt = 0;
        uint32_t          tot = 0;
    } ctx{build_id_, image_base_, entity_id, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* actor = get_comp_p6(c->bid, c->base, "components.get_actor", ent);
        if (!actor) return 0;

        const uint8_t* sb = nullptr;
        const uint8_t* se = nullptr;
        if (!read_mem_p6(actor, off_or_p6(c->bid, "components.actor.skills_begin", 0x6F0u), sb) ||
            !read_mem_p6(actor, off_or_p6(c->bid, "components.actor.skills_end", 0x6F8u), se) ||
            !sb || !se || se <= sb) {
            return 0;
        }
        const size_t sn = std::min<size_t>(static_cast<size_t>(se - sb) / 0x10u, 128u);
        if (!ptr_readable_p6(sb, sn * 0x10u)) return 0;

        const uint8_t* cb = nullptr;
        const uint8_t* ce = nullptr;
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.cooldowns_begin", 0x708u), cb);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.cooldowns_end", 0x710u), ce);
        const size_t cn = (cb && ce && ce > cb) ? std::min<size_t>(static_cast<size_t>(ce - cb) / 0x48u, 128u) : 0u;
        const bool cd_ok = (cn > 0u && ptr_readable_p6(cb, cn * 0x48u));

        const uint8_t* vb = nullptr;
        const uint8_t* ve = nullptr;
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.vaal_souls_begin", 0x720u), vb);
        (void)read_mem_p6(actor, off_or_p6(c->bid, "components.actor.vaal_souls_end", 0x728u), ve);
        const size_t vn = (vb && ve && ve > vb) ? std::min<size_t>(static_cast<size_t>(ve - vb) / 0x20u, 64u) : 0u;
        const bool vaal_ok = (vn > 0u && ptr_readable_p6(vb, vn * 0x20u));

        const uint32_t eff_cap = (c->out_buf != nullptr) ? c->cap : 0u;
        for (size_t i = 0; i < sn; ++i) {
            void* skill = nullptr;
            if (!read_mem_p6(sb + i * 0x10u, 0, skill) || !skill) continue;

            if (c->cnt < eff_cap) {
                auto& dst = c->out_buf[c->cnt++];
                std::memset(&dst, 0, sizeof(dst));
                dst.struct_size = sizeof(dst);
                (void)read_mem_p6(skill, 0x40u, dst.skill_id);
                (void)read_mem_p6(skill, 0x42u, dst.action_type_id);
                (void)read_mem_p6(skill, 0xC8u, dst.base_cooldown_ms);
                int32_t uses_vaal = 0;
                (void)read_mem_p6(skill, 0xECu, uses_vaal);
                dst.is_vaal = (uses_vaal != 0) ? 1u : 0u;

                void* active_skill_row = nullptr;
                void* ge_ref = nullptr;
                if (read_mem_p6(skill, 0x48u, ge_ref) && ge_ref) {
                    void* ge_row = nullptr;
                    if (read_mem_p6(ge_ref, 0x00u, ge_row) && ge_row) {
                        (void)read_mem_p6(ge_row, 0x63u, active_skill_row);
                        const uint16_t* id_ptr = nullptr;
                        if (active_skill_row && read_mem_p6(active_skill_row, 0x00u, id_ptr) && id_ptr) {
                            copy_utf8_fixed_p6(dst.internal_id, sizeof(dst.internal_id), read_c_wstr16_safe(id_ptr));
                        } else if (read_mem_p6(ge_row, 0x00u, id_ptr) && id_ptr) {
                            copy_utf8_fixed_p6(dst.internal_id, sizeof(dst.internal_id), read_c_wstr16_safe(id_ptr));
                        }
                    }
                }

                if (cd_ok) {
                    for (size_t j = 0; j < cn; ++j) {
                        const uint8_t* cd = cb + j * 0x48u;
                        uint16_t cd_sid = 0;
                        if (!read_mem_p6(cd, 0x3Cu, cd_sid) || cd_sid != dst.skill_id) continue;
                        (void)read_mem_p6(cd, 0x30u, dst.max_uses);
                        (void)read_mem_p6(cd, 0x34u, dst.cooldown_ms);
                        const uint8_t* ub = nullptr;
                        const uint8_t* ue = nullptr;
                        if (read_mem_p6(cd, 0x10u, ub) && read_mem_p6(cd, 0x18u, ue) && ub && ue && ue > ub) {
                            dst.active_uses = static_cast<int32_t>((ue - ub) / 0x10u);
                            (void)read_mem_p6(ub, 0x00u, dst.next_charge_remaining_sec);
                            (void)read_mem_p6(ub, 0x04u, dst.next_charge_total_sec);
                        }
                        if (dst.max_uses > 0 && dst.active_uses >= dst.max_uses) {
                            dst.on_cooldown = 1u;
                        }
                        break;
                    }
                }

                if (vaal_ok && active_skill_row != nullptr) {
                    for (size_t j = 0; j < vn; ++j) {
                        const uint8_t* ve_ptr = vb + j * 0x20u;
                        void* row = nullptr;
                        if (!read_mem_p6(ve_ptr, 0x00u, row) || row != active_skill_row) continue;
                        (void)read_mem_p6(ve_ptr, 0x10u, dst.vaal_souls_capacity);
                        (void)read_mem_p6(ve_ptr, 0x14u, dst.vaal_souls_current);
                        break;
                    }
                }
            }
            ++c->tot;
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)entity_id; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_list_deployed_objects(
    uint32_t              entity_id,
    nm_deployed_object_t* out_buf,
    uint32_t              capacity,
    uint32_t*             out_count,
    uint32_t*             out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t         bid;
        uint64_t              base;
        uint32_t              eid;
        nm_deployed_object_t* out_buf;
        uint32_t              cap;
        uint32_t              cnt = 0;
        uint32_t              tot = 0;
        nm_status_t           status = NM_OK;
    } ctx{build_id_, image_base_, entity_id, out_buf, capacity, 0, 0, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) { c->status = NM_ERR_NOT_FOUND; return -2; }
        void* actor = get_comp_p6(c->bid, c->base, "components.get_actor", ent);
        if (!actor) return 0;
        const uint8_t* db = nullptr;
        const uint8_t* de = nullptr;
        if (!read_mem_p6(actor, off_or_p6(c->bid, "components.actor.deployed_objects_begin", 0x740u), db) ||
            !read_mem_p6(actor, off_or_p6(c->bid, "components.actor.deployed_objects_end", 0x748u), de)) {
            return 0;
        }
        c->status = Phase6Services::parse_deployed_objects_buffer(db, de, c->out_buf, c->cap, &c->cnt, &c->tot);
        return (c->status == NM_OK) ? 0 : -3;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return ctx.status;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)entity_id; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

// ============================================================================
// Stage 2 Batch 4: Terrain/Minimap, Passive/Atlas Tree, Monster Mods & GroundEffect
// ============================================================================

uint8_t Phase6Services::unpack_terrain_walkability_nibble(
    const uint8_t* data,
    size_t         data_len,
    int32_t        row_stride_bytes,
    int32_t        cell_x,
    int32_t        cell_y) noexcept {
    if (!data || row_stride_bytes <= 0 || cell_x < 0 || cell_y < 0) return 0u;
    const size_t byte_off =
        static_cast<size_t>(cell_y) * static_cast<size_t>(row_stride_bytes) +
        static_cast<size_t>(cell_x >> 1);
    if (byte_off >= data_len) return 0u;
    const uint8_t b = data[byte_off];
    return (cell_x & 1) ? static_cast<uint8_t>((b >> 4) & 0x0Fu) : static_cast<uint8_t>(b & 0x0Fu);
}

nm_status_t Phase6Services::world_get_terrain_info(nm_terrain_info_t* out_info) const {
    if (!out_info) return NM_ERR_INVALID_ARG;
    std::memset(out_info, 0, sizeof(*out_info));
    out_info->struct_size = sizeof(*out_info);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t      bid;
        uint64_t           base;
        nm_terrain_info_t* out;
    } ctx{build_id_, image_base_, out_info};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        auto* o = c->out;
        (void)read_mem_p6(lp.client_world, off_or_p6(c->bid, "world.client_world.tile_hash", 0x114u), o->tile_hash);
        const uint8_t* grid =
            static_cast<const uint8_t*>(lp.client_world) + off_or_p6(c->bid, "world.client_world.terrain_grid", 0xBF0u);
        int64_t tx = 0, ty = 0;
        (void)read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.tiles_x", 0x18u), tx);
        (void)read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.tiles_y", 0x20u), ty);
        if (tx > 0 && tx < 4096) o->tiles_x = static_cast<uint32_t>(tx);
        if (ty > 0 && ty < 4096) o->tiles_y = static_cast<uint32_t>(ty);
        o->cells_x = o->tiles_x * 23u;
        o->cells_y = o->tiles_y * 23u;
        int32_t stride = 0;
        if (read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.row_stride_bytes", 0x100u), stride) && stride > 0) {
            o->row_stride_bytes = static_cast<uint32_t>(stride);
        }
        (void)read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.height_step", 0x104u), o->height_step);
        const uint8_t* l0b = nullptr;
        const uint8_t* l0e = nullptr;
        if (read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.walk_layer0_begin", 0xD0u), l0b) &&
            read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.walk_layer0_end", 0xD8u), l0e) &&
            l0b && l0e && l0e >= l0b) {
            o->layer0_byte_len = static_cast<uint32_t>(l0e - l0b);
        }
        const uint8_t* l1b = nullptr;
        const uint8_t* l1e = nullptr;
        if (read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.walk_layer1_begin", 0xE8u), l1b) &&
            read_mem_p6(grid, off_or_p6(c->bid, "world.terrain_grid.walk_layer1_end", 0xF0u), l1e) &&
            l1b && l1e && l1e >= l1b) {
            o->layer1_byte_len = static_cast<uint32_t>(l1e - l1b);
        }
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

nm_status_t Phase6Services::world_read_terrain_walkability(
    uint32_t  layer,
    uint8_t*  out_buf,
    uint32_t  capacity,
    uint32_t* out_len) const {
    if (layer >= 2u || !out_len) return NM_ERR_INVALID_ARG;
    *out_len = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      layer;
        uint8_t*      out_buf;
        uint32_t      cap;
        uint32_t      len = 0;
        nm_status_t   status = NM_OK;
    } ctx{build_id_, image_base_, layer, out_buf, capacity, 0, NM_OK};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }
        const uint8_t* grid =
            static_cast<const uint8_t*>(lp.client_world) + off_or_p6(c->bid, "world.client_world.terrain_grid", 0xBF0u);
        const size_t b_off = (c->layer == 0u)
            ? off_or_p6(c->bid, "world.terrain_grid.walk_layer0_begin", 0xD0u)
            : off_or_p6(c->bid, "world.terrain_grid.walk_layer1_begin", 0xE8u);
        const size_t e_off = (c->layer == 0u)
            ? off_or_p6(c->bid, "world.terrain_grid.walk_layer0_end", 0xD8u)
            : off_or_p6(c->bid, "world.terrain_grid.walk_layer1_end", 0xF0u);
        const uint8_t* lb = nullptr;
        const uint8_t* le = nullptr;
        if (!read_mem_p6(grid, b_off, lb) || !read_mem_p6(grid, e_off, le) || !lb || !le || le < lb) {
            return 0;
        }
        const size_t blen = static_cast<size_t>(le - lb);
        if (blen > 32u * 1024u * 1024u) { c->status = NM_ERR_GAME_EXCEPTION; return -2; }
        c->len = static_cast<uint32_t>(blen);
        if (blen == 0u) return 0;
        if (!c->out_buf || c->cap < c->len) {
            c->status = NM_ERR_BUFFER_TOO_SMALL;
            return -3;
        }
        if (!ptr_readable_p6(lb, blen)) { c->status = NM_ERR_GAME_EXCEPTION; return -2; }
        std::memcpy(c->out_buf, lb, blen);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    *out_len = ctx.len;
    return ctx.status;
#else
    (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_get_terrain_height(
    float   coord_x,
    float   coord_y,
    int32_t is_grid_coords,
    float*  out_height) const {
    if (!out_height || !std::isfinite(coord_x) || !std::isfinite(coord_y)) return NM_ERR_INVALID_ARG;
    *out_height = 0.0f;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_addr = sym_addr_p6(
        build_id_, image_base_,
        is_grid_coords ? "world.terrain_get_cell_height" : "world.terrain_get_bilinear_height");
    if (fn_addr == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_addr;
        float         x;
        float         y;
        int32_t       is_grid;
        float         height = 0.0f;
    } ctx{build_id_, image_base_, fn_addr, coord_x, coord_y, is_grid_coords, 0.0f};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* grid = static_cast<uint8_t*>(lp.client_world) + off_or_p6(c->bid, "world.client_world.terrain_grid", 0xBF0u);
        if (c->is_grid) {
            const int32_t xy[2] = {static_cast<int32_t>(c->x), static_cast<int32_t>(c->y)};
            using CellFn = float(NM_CALL*)(void*, const int32_t*);
            c->height = reinterpret_cast<CellFn>(static_cast<uintptr_t>(c->fn_addr))(grid, xy);
        } else {
            // Verified at 0x1d88270 -> 0x0f0db0: float TerrainGrid::GetBilinearHeight(void* grid, const float xy[2])
            const float xy[2] = {c->x, c->y};
            using BilinFn = float(NM_CALL*)(void*, const float*);
            c->height = reinterpret_cast<BilinFn>(static_cast<uintptr_t>(c->fn_addr))(grid, xy);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return NM_ERR_NOT_INITIALIZED;
    *out_height = ctx.height;
    return NM_OK;
#else
    (void)is_grid_coords;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_list_minimap_icons(
    nm_minimap_icon_t* out_buf,
    uint32_t           capacity,
    uint32_t*          out_count,
    uint32_t*          out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t      bid;
        uint64_t           base;
        nm_minimap_icon_t* out_buf;
        uint32_t           cap;
        uint32_t           cnt = 0;
        uint32_t           tot = 0;
    } ctx{build_id_, image_base_, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        const size_t em_off     = off_or_p6(c->bid, "world.client_world.entity_manager", 0xA18u);
        const auto* em          = static_cast<const uint8_t*>(lp.client_world) + em_off;
        const size_t awake_off  = off_or_p6(c->bid, "world.entity_mgr.awake_map", 0x10u);
        const size_t asleep_off = off_or_p6(c->bid, "world.entity_mgr.asleep_map", 0x20u);

        std::vector<void*> raw_entities;
        raw_entities.reserve(256u);
        void* awake_head = nullptr;
        if (read_mem_p6(em, awake_off, awake_head) && awake_head) {
            (void)Phase2Services::traverse_rb_tree_entities(awake_head, raw_entities, 16384u);
        }
        void* asleep_head = nullptr;
        if (read_mem_p6(em, asleep_off, asleep_head) && asleep_head) {
            (void)Phase2Services::traverse_rb_tree_entities(asleep_head, raw_entities, 16384u);
        }

        const uint32_t eff_cap = (c->out_buf != nullptr) ? c->cap : 0u;
        for (void* ent : raw_entities) {
            if (!ent) continue;
            if (void* micon = get_comp_p6(c->bid, c->base, "components.get_minimap_icon", ent)) {
                if (c->cnt < eff_cap) {
                    auto& dst = c->out_buf[c->cnt++];
                    std::memset(&dst, 0, sizeof(dst));
                    dst.struct_size = sizeof(dst);
                    (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.id", 0x88u), dst.entity_id);
                    uint8_t hid = 0, ov = 0;
                    if (read_mem_p6(micon, off_or_p6(c->bid, "components.minimap_icon.is_hidden", 0x3Cu), hid)) {
                        dst.is_hidden = hid ? 1u : 0u;
                    }
                    if (read_mem_p6(micon, off_or_p6(c->bid, "components.minimap_icon.has_vis_override", 0x3Du), ov)) {
                        dst.has_vis_override = ov ? 1u : 0u;
                    }
                    const uint8_t* irow = nullptr;
                    if (read_mem_p6(micon, off_or_p6(c->bid, "components.minimap_icon.icon_row", 0x20u), irow) && irow) {
                        const uint16_t* id_ptr = nullptr;
                        if (read_mem_p6(irow, 0x00u, id_ptr) && id_ptr) {
                            copy_utf8_fixed_p6(dst.icon_id, sizeof(dst.icon_id), read_c_wstr16_safe(id_ptr));
                        }
                        (void)read_mem_p6(irow, 0x08u, dst.minimap_radius);
                        (void)read_mem_p6(irow, 0x0Cu, dst.largemap_radius);
                    }
                    void* pos = nullptr;
                    (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.positioned", 0x98u), pos);
                    if (!pos) pos = get_comp_p6(c->bid, c->base, "components.get_positioned", ent);
                    if (pos) {
                        (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.grid_x", 0x294u), dst.grid_x);
                        (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.grid_y", 0x298u), dst.grid_y);
                        (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.world_x", 0x2B8u), dst.world_x);
                        (void)read_mem_p6(pos, off_or_p6(c->bid, "components.positioned.world_y", 0x2BCu), dst.world_y);
                    }
                }
                ++c->tot;
            }
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return NM_ERR_NOT_INITIALIZED;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::passive_get_tree_state(int32_t is_atlas, nm_passive_tree_state_t* out_state) const {
    if (!out_state) return NM_ERR_INVALID_ARG;
    std::memset(out_state, 0, sizeof(*out_state));
    out_state->struct_size = sizeof(*out_state);
    out_state->is_atlas = is_atlas ? 1u : 0u;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t            bid;
        uint64_t                 base;
        int32_t                  is_atlas;
        nm_passive_tree_state_t* out;
    } ctx{build_id_, image_base_, is_atlas, out_state};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) return -1;
        auto* o = c->out;

        if (!c->is_atlas) {
            void* cp = nullptr;
            if (!read_mem_p6(lp.instance_client, off_or_p6(c->bid, "world.instance_client.char_passive_state", 0xC2E0u), cp) || !cp) {
                return -2;
            }
            const uint16_t* ab = nullptr;
            const uint16_t* ae = nullptr;
            if (read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.allocated_begin", 0x180u), ab) &&
                read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.allocated_end", 0x188u), ae) && ab && ae && ae >= ab) {
                o->allocated_count = static_cast<uint32_t>(ae - ab);
            }
            const uint16_t* cb = nullptr;
            const uint16_t* ce = nullptr;
            if (read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.cluster_begin", 0x1C8u), cb) &&
                read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.cluster_end", 0x1D0u), ce) && cb && ce && ce >= cb) {
                o->cluster_count = static_cast<uint32_t>(ce - cb);
            }
            uint8_t class_byte = 0;
            if (read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.class_byte", 0x268u), class_byte)) {
                Phase6Services::decode_player_class_byte(class_byte, o->class_id, o->ascendancy_id);
            }
            (void)read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.level", 0x26Cu), o->level);
            (void)read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.refund_points", 0x270u), o->refund_points);
            (void)read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.ascendancy_points_total", 0x27Cu), o->ascendancy_total);
            (void)read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.ascendancy_allocated", 0x280u), o->ascendancy_allocated);

            const uint64_t fn_unspent = sym_addr_p6(c->bid, c->base, "world.passive_char_unspent_points");
            if (fn_unspent != 0) {
                using Fn = uint32_t(NM_CALL*)(void*);
                o->unspent_points = reinterpret_cast<Fn>(static_cast<uintptr_t>(fn_unspent))(cp);
            }
            const uint64_t fn_asc = sym_addr_p6(c->bid, c->base, "world.passive_char_unspent_ascendancy");
            if (fn_asc != 0) {
                using Fn = uint32_t(NM_CALL*)(void*);
                o->unspent_ascendancy = reinterpret_cast<Fn>(static_cast<uintptr_t>(fn_asc))(cp);
            }
        } else {
            uint8_t preset = 0;
            (void)read_mem_p6(lp.instance_client, off_or_p6(c->bid, "world.instance_client.active_atlas_preset", 0xC2F0u), preset);
            if (preset >= 3u) preset = 0u;
            o->atlas_preset_index = preset;
            const size_t presets_off = off_or_p6(c->bid, "world.instance_client.atlas_presets", 0xC2F8u);
            void* ap = nullptr;
            if (!read_mem_p6(lp.instance_client, presets_off + static_cast<size_t>(preset) * 0x10u, ap) || !ap) {
                return -2;
            }
            const uint16_t* ab = nullptr;
            const uint16_t* ae = nullptr;
            if (read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.allocated_begin", 0x178u), ab) &&
                read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.allocated_end", 0x180u), ae) && ab && ae && ae >= ab) {
                o->allocated_count = static_cast<uint32_t>(ae - ab);
            }
            (void)read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.refund_points", 0x468u), o->refund_points);
            const uint64_t fn_unspent = sym_addr_p6(c->bid, c->base, "world.passive_atlas_unspent_points");
            if (fn_unspent != 0) {
                using Fn = uint32_t(NM_CALL*)(void*);
                o->unspent_points = reinterpret_cast<Fn>(static_cast<uintptr_t>(fn_unspent))(ap);
            } else {
                uint32_t bp = 0, ep = 0;
                (void)read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.base_points", 0x46Cu), bp);
                (void)read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.extra_points", 0x470u), ep);
                const uint32_t total_pts = bp + ep;
                o->unspent_points = (total_pts >= o->allocated_count) ? (total_pts - o->allocated_count) : 0u;
            }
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

nm_status_t Phase6Services::passive_list_allocated(
    int32_t   is_atlas,
    int32_t   include_clusters,
    uint16_t* out_node_ids,
    uint32_t  capacity,
    uint32_t* out_count,
    uint32_t* out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        int32_t       is_atlas;
        int32_t       include_clusters;
        uint16_t*     out_ids;
        uint32_t      cap;
        uint32_t      cnt = 0;
        uint32_t      tot = 0;
    } ctx{build_id_, image_base_, is_atlas, include_clusters, out_node_ids, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.instance_client) return -1;

        auto append_vec = [&](const uint16_t* b, const uint16_t* e) {
            if (!b || !e || e <= b) return;
            const size_t n = std::min<size_t>(static_cast<size_t>(e - b), 4096u);
            if (!ptr_readable_p6(b, n * sizeof(uint16_t))) return;
            const uint32_t eff_cap = (c->out_ids != nullptr) ? c->cap : 0u;
            for (size_t i = 0; i < n; ++i) {
                if (c->cnt < eff_cap) c->out_ids[c->cnt++] = b[i];
                ++c->tot;
            }
        };

        if (!c->is_atlas) {
            void* cp = nullptr;
            if (!read_mem_p6(lp.instance_client, off_or_p6(c->bid, "world.instance_client.char_passive_state", 0xC2E0u), cp) || !cp) {
                return -2;
            }
            const uint16_t* ab = nullptr;
            const uint16_t* ae = nullptr;
            if (read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.allocated_begin", 0x180u), ab) &&
                read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.allocated_end", 0x188u), ae)) {
                append_vec(ab, ae);
            }
            if (c->include_clusters) {
                const uint16_t* cb = nullptr;
                const uint16_t* ce = nullptr;
                if (read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.cluster_begin", 0x1C8u), cb) &&
                    read_mem_p6(cp, off_or_p6(c->bid, "world.char_passive.cluster_end", 0x1D0u), ce)) {
                    append_vec(cb, ce);
                }
            }
        } else {
            uint8_t preset = 0;
            (void)read_mem_p6(lp.instance_client, off_or_p6(c->bid, "world.instance_client.active_atlas_preset", 0xC2F0u), preset);
            if (preset >= 3u) preset = 0u;
            void* ap = nullptr;
            const size_t presets_off = off_or_p6(c->bid, "world.instance_client.atlas_presets", 0xC2F8u);
            if (!read_mem_p6(lp.instance_client, presets_off + static_cast<size_t>(preset) * 0x10u, ap) || !ap) {
                return -2;
            }
            const uint16_t* ab = nullptr;
            const uint16_t* ae = nullptr;
            if (read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.allocated_begin", 0x178u), ab) &&
                read_mem_p6(ap, off_or_p6(c->bid, "world.atlas_passive.allocated_end", 0x180u), ae)) {
                append_vec(ab, ae);
            }
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)is_atlas; (void)include_clusters; (void)out_node_ids; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::passive_set_search_text(int32_t is_atlas, const char* query_utf8) const {
    if (!query_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t fn_apply = sym_addr_p6(build_id_, image_base_, "ui.passive_header_apply_search");
    const uint64_t fn_assign = sym_addr_p6(build_id_, image_base_, "runtime.wstring_assign");
    if (fn_apply == 0 || fn_assign == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      fn_apply;
        uint64_t      fn_assign;
        int32_t       is_atlas;
        std::wstring  query_w;
    } ctx{build_id_, image_base_, fn_apply, fn_assign, is_atlas, utf8_to_wide_p6(query_utf8)};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        const size_t panel_off = c->is_atlas
            ? off_or_p6(c->bid, "ui.ingame_ui.atlas_passive_panel", 0x668u)
            : off_or_p6(c->bid, "ui.ingame_ui.passive_panel", 0x650u);
        void* shell = nullptr;
        if (!read_mem_p6(lp.ingame_ui, panel_off, shell) || !shell) return -2;
        void* header = nullptr;
        if (!read_mem_p6(shell, off_or_p6(c->bid, "ui.passive_shell.header_widget", 0x440u), header) || !header) return -2;

        const size_t search_off = off_or_p6(c->bid, "ui.passive_header.search_text", 0x338u);
        if (!ptr_readable_p6(static_cast<uint8_t*>(header) + search_off, sizeof(MsvcWString16))) return -2;
        using AssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        reinterpret_cast<AssignFn>(static_cast<uintptr_t>(c->fn_assign))(
            static_cast<uint8_t*>(header) + search_off, c->query_w.c_str(), static_cast<uint64_t>(c->query_w.size()));

        using ApplyFn = void(NM_CALL*)(void*);
        reinterpret_cast<ApplyFn>(static_cast<uintptr_t>(c->fn_apply))(header);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_FOUND;
#else
    (void)is_atlas;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_list_monster_mods(
    uint32_t       entity_id,
    uint32_t       mod_kind_mask,
    nm_item_mod_t* out_buf,
    uint32_t       capacity,
    uint32_t*      out_count,
    uint32_t*      out_total) const {
    if (!out_count || !out_total) return NM_ERR_INVALID_ARG;
    *out_count = 0;
    *out_total = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t  bid;
        uint64_t       base;
        uint32_t       eid;
        uint32_t       mask;
        nm_item_mod_t* out_buf;
        uint32_t       cap;
        uint32_t       cnt = 0;
        uint32_t       tot = 0;
    } ctx{build_id_, image_base_, entity_id, mod_kind_mask, out_buf, capacity, 0, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* omp = get_comp_p6(c->bid, c->base, "components.get_magic_properties", ent);
        if (!omp) return 0;
        const size_t mp_off = off_or_p6(c->bid, "components.magic_props.embedded", 0xC8u);
        (void)Phase6Services::parse_magic_properties_mods(
            static_cast<const uint8_t*>(omp) + mp_off,
            c->mask, 0u, c->out_buf, c->cap, &c->cnt, &c->tot);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2) return NM_ERR_NOT_FOUND;
    *out_count = ctx.cnt;
    *out_total = ctx.tot;
    return NM_OK;
#else
    (void)entity_id; (void)mod_kind_mask; (void)out_buf; (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase6Services::world_get_ground_effect(uint32_t entity_id, nm_ground_effect_t* out_effect) const {
    if (!out_effect) return NM_ERR_INVALID_ARG;
    std::memset(out_effect, 0, sizeof(*out_effect));
    out_effect->struct_size = sizeof(*out_effect);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t       bid;
        uint64_t            base;
        uint32_t            eid;
        nm_ground_effect_t* out;
    } ctx{build_id_, image_base_, entity_id, out_effect};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.client_world) return -1;
        void* ent = resolve_entity_p6(c->bid, c->base, lp.client_world, c->eid);
        if (!ent) return -2;
        void* ge = get_comp_p6(c->bid, c->base, "components.get_ground_effect", ent);
        if (!ge) return -2;

        auto* o = c->out;
        (void)read_mem_p6(ent, off_or_p6(c->bid, "world.entity.id", 0x88u), o->entity_id);
        (void)read_mem_p6(ge, off_or_p6(c->bid, "components.ground_effect.row", 0x28u), o->ground_effect_row);
        (void)read_mem_p6(ge, off_or_p6(c->bid, "components.ground_effect.effect_kind", 0x38u), o->effect_kind);
        (void)read_mem_p6(ge, off_or_p6(c->bid, "components.ground_effect.scale", 0x44u), o->scale);
        uint8_t hid = 0;
        if (read_mem_p6(ge, off_or_p6(c->bid, "components.ground_effect.hidden_flag", 0x48u), hid)) {
            o->is_hidden = hid ? 1u : 0u;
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

// ============================================================================
// Stage 2 Batch 5: Missing InGameUI P2 Panels & Read-Only Stock Packet Observer
// ============================================================================

nm_status_t Phase6Services::screens_get_p2_panels(nm_screens_panels_p2_t* out_panels) const {
    if (!out_panels) return NM_ERR_INVALID_ARG;
    std::memset(out_panels, 0, sizeof(*out_panels));
    out_panels->struct_size = sizeof(*out_panels);
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    struct Ctx {
        nm_build_id_t           bid;
        uint64_t                base;
        nm_screens_panels_p2_t* out;
    } ctx{build_id_, image_base_, out_panels};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        LivePointersP6 lp = resolve_live_pointers_p6(c->bid, c->base);
        if (!lp.ingame_ui) return -1;
        auto* hud = lp.ingame_ui;
        auto* o = c->out;

        auto read_panel = [&](const char* off_name, size_t fallback, void*& dst, uint32_t flag_bit) {
            void* p = nullptr;
            if (read_mem_p6(hud, off_or_p6(c->bid, off_name, fallback), p) && p) {
                dst = p;
                if (ctrl_is_visible_p6(c->bid, c->base, p)) {
                    o->visible_p2_panels |= flag_bit;
                }
            }
        };
        read_panel("ui.ingame_ui.death_screen",        0xB78u, o->death_screen,        NM_PANEL_P2_DEATH_SCREEN);
        read_panel("ui.ingame_ui.character_panel",     0x670u, o->character_panel,     NM_PANEL_P2_CHARACTER_PANEL);
        read_panel("ui.ingame_ui.hideout_map_device",  0x908u, o->hideout_map_device,  NM_PANEL_P2_HIDEOUT_MAP_DEVICE);
        read_panel("ui.ingame_ui.map_receptacle",      0x7D8u, o->map_receptacle,      NM_PANEL_P2_MAP_RECEPTACLE);
        read_panel("ui.ingame_ui.crafting_bench",      0x880u, o->crafting_bench,      NM_PANEL_P2_CRAFTING_BENCH);
        read_panel("ui.ingame_ui.dynamic_craft_bench", 0xA88u, o->dynamic_craft_bench, NM_PANEL_P2_DYNAMIC_CRAFT_BENCH);
        read_panel("ui.ingame_ui.trade_market",        0xB50u, o->trade_market,        NM_PANEL_P2_TRADE_MARKET);
        read_panel("ui.ingame_ui.currency_exchange",   0xA78u, o->currency_exchange,   NM_PANEL_P2_CURRENCY_EXCHANGE);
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

nm_status_t Phase6Services::net_register_packet_observer(
    uint32_t                      flags_mask,
    nm_packet_observer_callback_t cb,
    void*                         user_data,
    uint64_t*                     out_token) {
    if (!cb || !out_token || (flags_mask & NM_PKT_OBS_ALL) == 0u) return NM_ERR_INVALID_ARG;
    const uint32_t masked = flags_mask & NM_PKT_OBS_ALL;
    uint64_t token = 0;
    uint32_t combined = 0;
    {
        std::lock_guard<std::mutex> lock(g_pkt_obs_mutex);
        token = g_pkt_obs_next_token++;
        g_pkt_obs_entries.push_back(PacketObserverEntry{token, masked, cb, user_data});
        for (const auto& e : g_pkt_obs_entries) combined |= e.flags;
    }
    g_pkt_obs_flags_mask.store(combined, std::memory_order_release);
    *out_token = token;
    return NM_OK;
}

nm_status_t Phase6Services::net_unregister_packet_observer(uint64_t token) {
    if (token == 0u) return NM_ERR_INVALID_ARG;
    bool removed = false;
    uint32_t combined = 0;
    {
        std::lock_guard<std::mutex> lock(g_pkt_obs_mutex);
        for (auto it = g_pkt_obs_entries.begin(); it != g_pkt_obs_entries.end(); ++it) {
            if (it->token == token) {
                g_pkt_obs_entries.erase(it);
                removed = true;
                break;
            }
        }
        for (const auto& e : g_pkt_obs_entries) combined |= e.flags;
    }
    g_pkt_obs_flags_mask.store(combined, std::memory_order_release);
    return removed ? NM_OK : NM_ERR_NOT_FOUND;
}

bool Phase6Services::extract_ring_buffer_packet(
    const uint8_t*        ring_begin,
    size_t                ring_cap,
    size_t                start_off,
    size_t                wire_len,
    uint16_t              hint_opcode,
    uint16_t*             out_opcode,
    std::vector<uint8_t>& out_payload) {
    out_payload.clear();
    if (!ring_begin || ring_cap == 0u || wire_len == 0u || wire_len > ring_cap || wire_len > 65536u) {
        return false;
    }
    const size_t start = start_off % ring_cap;
    std::vector<uint8_t> raw(wire_len);
    const size_t first = std::min(wire_len, ring_cap - start);
    if (!ptr_readable_p6(ring_begin + start, first)) return false;
    std::memcpy(raw.data(), ring_begin + start, first);
    const size_t rem = wire_len - first;
    if (rem > 0u) {
        if (!ptr_readable_p6(ring_begin, rem)) return false;
        std::memcpy(raw.data() + first, ring_begin, rem);
    }
    uint16_t op = hint_opcode;
    size_t payload_off = 0u;
    if (wire_len >= 2u) {
        const uint16_t be_op = static_cast<uint16_t>((static_cast<uint16_t>(raw[0]) << 8) | raw[1]);
        if (hint_opcode == 0u || be_op == hint_opcode) {
            op = be_op;
            payload_off = 2u;
        }
    }
    if (out_opcode) *out_opcode = op;
    if (wire_len > payload_off) {
        out_payload.assign(raw.begin() + static_cast<std::ptrdiff_t>(payload_off), raw.end());
    }
    return true;
}

bool Phase6Services::has_packet_observers(uint32_t flag_bit) noexcept {
    return (g_pkt_obs_flags_mask.load(std::memory_order_acquire) & flag_bit) != 0u;
}

void Phase6Services::notify_s2c_ruleset_observed(uint32_t ruleset_id, const uint8_t* payload, uint32_t len) noexcept {
    fire_packet_observed_guarded(
        NM_PKT_OBS_RULESET_S2C, NM_PKT_DIR_S2C, NM_OPCODE_RULESET_S2C, ruleset_id, payload, len);
}

void Phase6Services::notify_s2c_raw_ring_observed(
    const uint8_t* ring_begin,
    size_t         ring_cap,
    size_t         start_off,
    size_t         wire_len,
    uint16_t       hint_opcode) noexcept {
    if (!has_packet_observers(NM_PKT_OBS_S2C_RAW)) return;
    std::vector<uint8_t> payload;
    uint16_t op = 0;
    if (!extract_ring_buffer_packet(ring_begin, ring_cap, start_off, wire_len, hint_opcode, &op, payload)) {
        return;
    }
    fire_packet_observed_guarded(
        NM_PKT_OBS_S2C_RAW, NM_PKT_DIR_S2C, op, 0u,
        payload.empty() ? nullptr : payload.data(), static_cast<uint32_t>(payload.size()));
}

void Phase6Services::dispatch_buff_event(
    int32_t               event_kind,
    uint32_t              entity_id,
    uint16_t              instance_id,
    const nm_buff_info_t* buff_or_null) {
    fire_buff_event_guarded(event_kind, entity_id, instance_id, buff_or_null);
}

void Phase6Services::dispatch_player_lifecycle(
    int32_t  event_kind,
    uint32_t entity_id,
    uint32_t param0,
    uint32_t param1) {
    fire_player_lifecycle_guarded(event_kind, entity_id, param0, param1);
}

void Phase6Services::dispatch_packet_observed(
    int32_t        direction,
    uint16_t       opcode,
    uint32_t       ruleset_id,
    const uint8_t* payload,
    uint32_t       payload_len) {
    uint32_t match = 0u;
    if (direction == NM_PKT_DIR_S2C) {
        match = (opcode == NM_OPCODE_RULESET_S2C && ruleset_id != 0u) ? NM_PKT_OBS_RULESET_S2C : NM_PKT_OBS_S2C_RAW;
    } else {
        match = (opcode == NM_OPCODE_RULESET_C2S && ruleset_id != 0u) ? NM_PKT_OBS_RULESET_C2S : NM_PKT_OBS_C2S_RAW;
    }
    fire_packet_observed_guarded(match, direction, opcode, ruleset_id, payload, payload_len);
}

int32_t Phase6Services::find_component_index_in_flat_table(
    const void* table_begin,
    const void* table_end,
    const char* comp_name) noexcept {
    if (!table_begin || !table_end || !comp_name || comp_name[0] == '\0') return -1;
    const auto* b = static_cast<const uint8_t*>(table_begin);
    const auto* e = static_cast<const uint8_t*>(table_end);
    if (e <= b) return -1;
    constexpr size_t kEntryStride = 16u;
    const size_t byte_len = static_cast<size_t>(e - b);
    if ((byte_len % kEntryStride) != 0u) return -1;
    const size_t n = std::min<size_t>(byte_len / kEntryStride, 512u);
    if (!ptr_readable_p6(b, n * kEntryStride)) return -1;

    const size_t target_len = std::strlen(comp_name);
    for (size_t i = 0; i < n; ++i) {
        const uint8_t* entry = b + i * kEntryStride;
        const char* name_ptr = nullptr;
        int32_t comp_idx = -1;
        if (!read_mem_p6(entry, 0x00u, name_ptr) || !name_ptr) continue;
        if (!read_mem_p6(entry, 0x08u, comp_idx) || comp_idx < 0) continue;
        if (!ptr_readable_p6(name_ptr, target_len + 1u)) continue;
        if (std::memcmp(name_ptr, comp_name, target_len) == 0 && name_ptr[target_len] == '\0') {
            return comp_idx;
        }
    }
    return -1;
}

} // namespace nativemods
