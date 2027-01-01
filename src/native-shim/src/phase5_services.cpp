#include "readable_cache.hpp"
#include "phase5_services.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "phase2_services.hpp"
#include "phase4_services.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <deque>
#include <limits>
#include <mutex>
#include <string>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

// --- ABI 0.6.0 prefix layout static_asserts (strict 0.5.0 prefix + 6 Phase 5 tail slots) ---
static_assert(NM_ABI_VERSION >= 0x00000600u, "NM_ABI_VERSION must be >= 0.6.0");
static_assert(sizeof(nm_abi_table_t) >= 1168u, "nm_abi_table_t must preserve 0.6.0 prefix (8 + 145*8)");
static_assert(offsetof(nm_abi_table_t, ui_unregister_custom_control_kind) == 8u + 138u * 8u, "ABI 0.5.0 prefix preserved");
static_assert(offsetof(nm_abi_table_t, stack_set_u32_wire_enabled) == 8u + 139u * 8u, "ABI 0.6.0 starts at slot 139");
static_assert(offsetof(nm_abi_table_t, stack_set_format_millions_enabled) == 8u + 140u * 8u, "Slot 140 format millions");
static_assert(offsetof(nm_abi_table_t, stack_set_entity_override) == 8u + 141u * 8u, "Slot 141 stack entity override");
static_assert(offsetof(nm_abi_table_t, ui_set_compact_sockets_enabled) == 8u + 142u * 8u, "Slot 142 compact sockets");
static_assert(offsetof(nm_abi_table_t, world_play_effect) == 8u + 143u * 8u, "Slot 143 world play effect");
static_assert(offsetof(nm_abi_table_t, world_create_client_object_ex) == 8u + 144u * 8u, "ABI 0.6.0 ends at slot 144");
static_assert(offsetof(nm_abi_table_t, world_play_effect_ex) == 8u + 233u * 8u, "ABI 0.11.0 starts at slot 233");
static_assert(offsetof(nm_abi_table_t, world_effect_set_transform) == 8u + 234u * 8u, "Slot 234 effect set transform");
static_assert(offsetof(nm_abi_table_t, world_effect_set_param) == 8u + 235u * 8u, "Slot 235 effect set param");
static_assert(offsetof(nm_abi_table_t, world_effect_stop) == 8u + 236u * 8u, "Slot 236 effect stop");
static_assert(offsetof(nm_abi_table_t, world_preload_effect) == 8u + 237u * 8u, "Slot 237 preload effect");
static_assert(offsetof(nm_abi_table_t, set_shader_diag_callback) == 8u + 238u * 8u, "Slot 238 shader diag callback");
static_assert(offsetof(nm_abi_table_t, world_get_bone_world_position) == 8u + 239u * 8u, "ABI 0.11.0 ends at slot 239");
static_assert(sizeof(nm_effect_placement_t) == 40u, "nm_effect_placement_t must be 40 bytes");

namespace {

std::atomic<nm_build_id_t>  g_p5_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>       g_p5_image_base{0};
std::atomic<GameAllocator*> g_p5_allocator{nullptr};

std::atomic<bool> g_u32_stack_wire_enabled{false};
std::atomic<bool> g_format_millions_enabled{false};
std::atomic<bool> g_compact_sockets_enabled{false};
std::atomic<bool> g_compact_sockets_ever_enabled{false};
std::atomic<Phase5Services*> g_p5_self{nullptr};

constexpr size_t kMaxTrackedEphemeralEffects = 512u;
std::mutex           g_effect_handles_mutex;
std::deque<uint64_t> g_ephemeral_effect_handles;

bool ptr_readable_p5(const void* p, size_t len) noexcept {
    return nativemods::ptr_readable_cached(p, len);
}

template <typename T>
bool read_mem_p5(const void* base, size_t offset, T& out) noexcept {
    if (!base) return false;
    const auto* addr = static_cast<const uint8_t*>(base) + offset;
    if (!ptr_readable_p5(addr, sizeof(T))) return false;
    std::memcpy(&out, addr, sizeof(T));
    return true;
}

#if defined(_WIN32)

struct WStringViewP5 {
    const wchar_t* ptr;
    uint64_t       len;
};

struct MsvcWStringP5 {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcWStringP5) == 32u, "MSVC std::wstring must be 32 bytes");

size_t off_or_p5(nm_build_id_t bid, std::string_view name, size_t fallback) noexcept {
    if (bid != NM_BUILD_UNKNOWN && bid != NM_BUILD_SYNTHETIC) {
        if (const EmbeddedOffset* o = find_offset(bid, name)) {
            return o->offset;
        }
    }
    return fallback;
}

uint64_t sym_addr_p5(nm_build_id_t bid, uint64_t base, std::string_view name) noexcept {
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return 0;
    const EmbeddedSymbol* s = find_symbol(bid, name);
    if (!s || s->rva == 0 || s->status == NM_SYM_STATUS_UNVERIFIED) return 0;
    return base + s->rva;
}

std::wstring utf8_to_wide_p5(const char* s) {
    if (!s || s[0] == '\0') return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, w.data(), n);
    return w;
}

void* acquire_effect_ot_handle_unguarded(nm_build_id_t bid, uint64_t base, bool permanent = false) {
    const uint64_t fn_rm_inst = sym_addr_p5(bid, base, "world.resource_mgr_instance");
    const uint64_t fn_rm_get  = sym_addr_p5(bid, base, "world.resource_mgr_get_ot");
    if (fn_rm_inst == 0u || fn_rm_get == 0u) return nullptr;
    using RmInstFn  = void*(NM_CALL*)();
    using RmGetOtFn = void*(NM_CALL*)(void*, const WStringViewP5*, const WStringViewP5*);
    void* rm = reinterpret_cast<RmInstFn>(static_cast<uintptr_t>(fn_rm_inst))();
    if (!rm) return nullptr;
    // Matches EffectTask::ctor (0x208e210): "normal" -> Metadata/Effects/Effect,
    // "permanent" -> Metadata/Effects/PermanentEffect.
    static constexpr wchar_t kEffectOt[]          = L"Metadata/Effects/Effect";
    static constexpr wchar_t kPermanentEffectOt[] = L"Metadata/Effects/PermanentEffect";
    void* ot_handle = nullptr;
    if (permanent) {
        WStringViewP5 wsv_perm{kPermanentEffectOt, (sizeof(kPermanentEffectOt) / sizeof(wchar_t)) - 1u};
        ot_handle = reinterpret_cast<RmGetOtFn>(static_cast<uintptr_t>(fn_rm_get))(rm, &wsv_perm, &wsv_perm);
    }
    if (!ot_handle) {
        WStringViewP5 wsv{kEffectOt, (sizeof(kEffectOt) / sizeof(wchar_t)) - 1u};
        ot_handle = reinterpret_cast<RmGetOtFn>(static_cast<uintptr_t>(fn_rm_get))(rm, &wsv, &wsv);
    }
    // get_ot already took the one +0x3C pin that ~EffectTask releases.
    return ot_handle;
}

// Initialize EffectTask payload (offset +0x08..+0xA8) to match EffectTask::ctor (0x208e210) defaults:
// literal GealLocation/GealFloat fields (dirty=1, expr=-1), scale, rotation, anim_id=-1 (default), speed=1.0f.
void init_effect_task_payload_defaults(uint8_t* payload, float scale, float rotation_rad) noexcept {
    struct GealFloatRaw {
        uint8_t dirty;
        uint8_t pad[3];
        int32_t expr;
        float   value;
    };
    static_assert(sizeof(GealFloatRaw) == 12u, "GealFloatRaw must be 12 bytes");

    payload[0x04u] = 1u;
    const int32_t no_expr = -1;
    std::memcpy(payload + 0x08u, &no_expr, sizeof(no_expr));

    const GealFloatRaw zero_f{1u, {}, -1, 0.0f};
    const GealFloatRaw scale_f{1u, {}, -1, (scale > 0.0f) ? scale : 1.0f};
    const GealFloatRaw rot_f{1u, {}, -1, rotation_rad};
    const GealFloatRaw speed_f{1u, {}, -1, 1.0f};
    const int32_t default_anim_id = -1;

    std::memcpy(payload + 0x14u, &zero_f, sizeof(zero_f));
    std::memcpy(payload + 0x20u, &zero_f, sizeof(zero_f));
    std::memcpy(payload + 0x68u, &scale_f, sizeof(scale_f));
    std::memcpy(payload + 0x74u, &zero_f, sizeof(zero_f));
    std::memcpy(payload + 0x80u, &rot_f, sizeof(rot_f));
    std::memcpy(payload + 0x8Cu, &default_anim_id, sizeof(default_anim_id));
    std::memcpy(payload + 0x90u, &speed_f, sizeof(speed_f));
}

void* resolve_client_world_unguarded(nm_build_id_t bid, uint64_t base) {
    void* ingame_state = nullptr;
    const uint64_t ss_global = sym_addr_p5(bid, base, "frame.state_stack_global");
    if (ss_global != 0) {
        void* ss = nullptr;
        if (read_mem_p5(reinterpret_cast<const void*>(static_cast<uintptr_t>(ss_global)), 0, ss) && ss) {
            const uint64_t vt_ingame = sym_addr_p5(bid, base, "frame.vtable_ingame_state");
            const size_t begin_off = off_or_p5(bid, "frame.state_stack.active_begin", 0x08u);
            const size_t end_off   = off_or_p5(bid, "frame.state_stack.active_end", 0x10u);
            const size_t sid_off   = off_or_p5(bid, "frame.state.state_id", 0x209u);

            uint8_t* vec_begin = nullptr;
            uint8_t* vec_end = nullptr;
            if (read_mem_p5(ss, begin_off, vec_begin) && read_mem_p5(ss, end_off, vec_end) &&
                vec_begin && vec_end && vec_end >= vec_begin) {
                const size_t count = static_cast<size_t>(vec_end - vec_begin) / 0x10u;
                if (count > 0 && count <= 64 && ptr_readable_p5(vec_begin, count * 0x10u)) {
                    for (size_t i = count; i > 0; --i) {
                        void* st = nullptr;
                        if (!read_mem_p5(vec_begin + (i - 1) * 0x10u, 0, st) || !st) continue;
                        uint64_t vt = 0;
                        uint8_t sid = 0xFFu;
                        (void)read_mem_p5(st, 0, vt);
                        (void)read_mem_p5(st, sid_off, sid);
                        if ((vt_ingame != 0 && vt == vt_ingame) || sid == 4u) {
                            ingame_state = st;
                            break;
                        }
                    }
                }
            }
        }
    }

    void* world = nullptr;
    if (ingame_state) {
        (void)read_mem_p5(ingame_state, off_or_p5(bid, "frame.ingame_state.world", 0x218u), world);
    }
    if (!world) {
        const uint64_t fn_ic = sym_addr_p5(bid, base, "world.get_instance_client");
        if (fn_ic != 0) {
            using GetIcFn = void*(NM_CALL*)();
            void* ic = reinterpret_cast<GetIcFn>(static_cast<uintptr_t>(fn_ic))();
            if (ic) {
                (void)read_mem_p5(ic, off_or_p5(bid, "network.instance_client.world", 0xC278u), world);
            }
        }
    }
    return world;
}

void* resolve_entity_unguarded(nm_build_id_t bid, void* client_world, uint32_t entity_id) {
    if (!client_world) return nullptr;
    if (entity_id == 0u) {
        void* lp = nullptr;
        (void)read_mem_p5(client_world, off_or_p5(bid, "world.client_world.local_player", 0x970u), lp);
        return lp;
    }
    const size_t em_off     = off_or_p5(bid, "world.client_world.entity_manager", 0xA18u);
    const auto*  em         = static_cast<const uint8_t*>(client_world) + em_off;
    const size_t awake_off  = off_or_p5(bid, "world.entity_mgr.awake_map", 0x10u);
    const size_t asleep_off = off_or_p5(bid, "world.entity_mgr.asleep_map", 0x20u);

    void* awake_head = nullptr;
    if (read_mem_p5(em, awake_off, awake_head) && awake_head) {
        if (void* ent = Phase2Services::find_entity_in_rb_tree(awake_head, entity_id)) {
            return ent;
        }
    }
    void* asleep_head = nullptr;
    if (read_mem_p5(em, asleep_off, asleep_head) && asleep_head) {
        if (void* ent = Phase2Services::find_entity_in_rb_tree(asleep_head, entity_id)) {
            return ent;
        }
    }
    return nullptr;
}

void* call_get_component_p5_unguarded(nm_build_id_t bid, uint64_t base, const char* sym_name, void* entity) {
    if (!entity) return nullptr;
    const uint64_t fn_addr = sym_addr_p5(bid, base, sym_name);
    if (fn_addr == 0) return nullptr;
    using GetCompFn = void*(NM_CALL*)(void*);
    return reinterpret_cast<GetCompFn>(static_cast<uintptr_t>(fn_addr))(entity);
}

// Reads item_w, item_h, socket_count, and unscaled raw_cell_side from a live SocketOverlay*.
// Returns false if entity/sockets are not yet bound (e.g. ItemView calling SetCellSide before binding +0x430/+0x438).
bool inspect_socket_overlay_unguarded(
    nm_build_id_t bid,
    uint64_t      base,
    void*         overlay,
    uint8_t&      out_item_w,
    uint8_t&      out_item_h,
    uint32_t&     out_socket_count,
    float&        out_raw_cell_side) {
    out_item_w = 0;
    out_item_h = 0;
    out_socket_count = 0;
    out_raw_cell_side = 0.0f;

    if (!overlay || !ptr_readable_p5(overlay, 0x440u)) return false;

    void* entity = nullptr;
    void* sockets_comp = nullptr;
    if (!read_mem_p5(overlay, off_or_p5(bid, "ui.socket_overlay.entity", 0x430u), entity) || !entity) return false;
    if (!read_mem_p5(overlay, off_or_p5(bid, "ui.socket_overlay.sockets_comp", 0x438u), sockets_comp) || !sockets_comp) return false;

    void* base_comp = call_get_component_p5_unguarded(bid, base, "items.get_base_component", entity);
    if (!base_comp) return false;
    void* base_static = nullptr;
    if (!read_mem_p5(base_comp, off_or_p5(bid, "items.base_comp.static_data", 0x10u), base_static) || !base_static) return false;

    uint8_t w = 0;
    uint8_t h = 0;
    if (!read_mem_p5(base_static, off_or_p5(bid, "items.base_static.width", 0x10u), w)) return false;
    if (!read_mem_p5(base_static, off_or_p5(bid, "items.base_static.height", 0x11u), h)) return false;
    if (w == 0 || h == 0) return false;

    const uint64_t fn_count = sym_addr_p5(bid, base, "items.sockets_get_count");
    if (fn_count == 0) return false;
    using GetSocketCountFn = uint32_t(NM_CALL*)(const void*);
    const uint32_t n = reinterpret_cast<GetSocketCountFn>(static_cast<uintptr_t>(fn_count))(sockets_comp);

    // Anti-double-scaling: read unscaled cell_side from parent InventoryItemView (+0x588) or ItemView (+0x35c).
    void* parent = nullptr;
    if (read_mem_p5(overlay, off_or_p5(bid, "ui.control.parent", 0x1E0u), parent) && parent) {
        uint64_t parent_vt = 0;
        if (read_mem_p5(parent, 0, parent_vt) && parent_vt != 0) {
            const uint64_t vt_inv_view  = sym_addr_p5(bid, base, "items.vtable_inv_item_view");
            const uint64_t vt_item_view = sym_addr_p5(bid, base, "ui.vtable_item_view");
            if (vt_inv_view != 0 && parent_vt == vt_inv_view) {
                (void)read_mem_p5(parent, off_or_p5(bid, "ui.inv_item_view.cell_side", 0x588u), out_raw_cell_side);
            } else if (vt_item_view != 0 && parent_vt == vt_item_view) {
                (void)read_mem_p5(parent, off_or_p5(bid, "ui.item_view.cell_side", 0x35Cu), out_raw_cell_side);
            }
        }
    }

    out_item_w = w;
    out_item_h = h;
    out_socket_count = n;
    return true;
}

// --- Live TargetChain Hooks ---

void NM_CALL hook_stack_deserialise_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_u32_stack_wire_enabled.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p5_build_id.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC) return;

    struct Ctx {
        nm_build_id_t bid;
        void*         stack_comp;
        void*         stream;
        bool          handled = false;
    } c{
        bid,
        reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0])),
        reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[1])),
        false,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        if (!p->stack_comp || !p->stream) return 0;
        const size_t size_off = off_or_p5(p->bid, "items.stack.size", 0x18u);
        if (!ptr_readable_p5(p->stack_comp, size_off + sizeof(uint32_t))) return 0;
        if (!ptr_readable_p5(p->stream, sizeof(Phase5Services::StackWireStream))) return 0;

        auto* s = static_cast<Phase5Services::StackWireStream*>(p->stream);
        if (!s->data || s->pos > s->size) return 0;
        const uint64_t rem = s->size - s->pos;
        if (rem < 2u || !ptr_readable_p5(s->data + s->pos, static_cast<size_t>(std::min<uint64_t>(rem, 6u)))) {
            return 0;
        }
        p->handled = Phase5Services::try_deserialise_u32_stack_wire(true, p->stack_comp, size_off, s);
        return 0;
    };

    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &c, nullptr, &ex) == NM_OK && c.handled) {
        ctx->skip_original = 1u;
    }
}

void NM_CALL hook_format_stack_count_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx || !g_format_millions_enabled.load(std::memory_order_acquire)) return;

    const uint32_t count = static_cast<uint32_t>(ctx->args[1] & 0xFFFFFFFFull);
    if (count < 1000000u) return;

    std::string formatted;
    if (!Phase5Services::format_stack_count_millions(count, formatted)) return;
    if (formatted.empty() || formatted.size() > 7u) return;

    struct Ctx {
        void*       out_ws;
        const char* ascii;
        size_t      len;
        bool        ok = false;
    } c{
        reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0])),
        formatted.c_str(),
        formatted.size(),
        false,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        if (!p->out_ws || !ptr_readable_p5(p->out_ws, sizeof(MsvcWStringP5))) return 0;
        // Max formatted uint32_t ("4294.9M") is 7 ASCII chars, which ALWAYS fits in MSVC std::wstring SSO (cap=7).
        auto* ws = static_cast<MsvcWStringP5*>(p->out_ws);
        std::memset(ws, 0, sizeof(*ws));
        for (size_t i = 0; i < p->len; ++i) {
            ws->buf[i] = static_cast<wchar_t>(static_cast<unsigned char>(p->ascii[i]));
        }
        ws->buf[p->len] = L'\0';
        ws->size = static_cast<uint64_t>(p->len);
        ws->cap = 7ull;
        p->ok = true;
        return 0;
    };

    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &c, nullptr, &ex) == NM_OK && c.ok) {
        ctx->return_value = ctx->args[0];
        ctx->skip_original = 1u;
    }
}

void NM_CALL hook_socket_overlay_set_cell_side_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx) return;
    const bool enabled = g_compact_sockets_enabled.load(std::memory_order_acquire);
    if (!enabled && !g_compact_sockets_ever_enabled.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p5_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p5_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         overlay;
        bool          enabled;
        uint64_t      xmm1_bits;
    } c{
        bid,
        base,
        reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0])),
        enabled,
        ctx->float_args[1],
    };

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        uint8_t item_w = 0;
        uint8_t item_h = 0;
        uint32_t socket_count = 0;
        float raw_cell = 0.0f;
        if (!inspect_socket_overlay_unguarded(p->bid, p->base, p->overlay, item_w, item_h, socket_count, raw_cell)) {
            return 0;
        }
        const size_t cols_off = off_or_p5(p->bid, "ui.socket_overlay.cols", 0x420u);
        uint32_t cols = item_w;
        (void)read_mem_p5(p->overlay, cols_off, cols);

        const uint32_t old_cols = cols;
        (void)Phase5Services::apply_socket_overlay_set_cell_side_pre(
            p->enabled, item_w, item_h, socket_count, raw_cell, cols, p->xmm1_bits);

        if (cols != old_cols) {
            std::memcpy(static_cast<uint8_t*>(p->overlay) + cols_off, &cols, sizeof(cols));
        }
        return 0;
    };

    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &c, nullptr, &ex) == NM_OK) {
        ctx->float_args[1] = c.xmm1_bits;
    }
}

void NM_CALL hook_socket_overlay_rebuild_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx) return;
    const bool enabled = g_compact_sockets_enabled.load(std::memory_order_acquire);
    if (!enabled && !g_compact_sockets_ever_enabled.load(std::memory_order_acquire)) return;

    const nm_build_id_t bid = g_p5_build_id.load(std::memory_order_acquire);
    const uint64_t base = g_p5_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_UNKNOWN || bid == NM_BUILD_SYNTHETIC || base == 0) return;

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         overlay;
        bool          enabled;
    } c{
        bid,
        base,
        reinterpret_cast<void*>(static_cast<uintptr_t>(ctx->args[0])),
        enabled,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* p = static_cast<Ctx*>(raw);
        uint8_t item_w = 0;
        uint8_t item_h = 0;
        uint32_t socket_count = 0;
        float raw_cell = 0.0f;
        if (!inspect_socket_overlay_unguarded(p->bid, p->base, p->overlay, item_w, item_h, socket_count, raw_cell)) {
            return 0;
        }
        if (raw_cell <= 0.0f) return 0;

        const size_t cols_off = off_or_p5(p->bid, "ui.socket_overlay.cols", 0x420u);
        const size_t cell_off = off_or_p5(p->bid, "ui.socket_overlay.cell_side", 0x424u);
        uint32_t cols = item_w;
        float cell_side = raw_cell;
        (void)read_mem_p5(p->overlay, cols_off, cols);
        (void)read_mem_p5(p->overlay, cell_off, cell_side);

        const uint32_t old_cols = cols;
        const float old_cell = cell_side;
        (void)Phase5Services::apply_socket_overlay_rebuild_pre(
            p->enabled, item_w, item_h, socket_count, raw_cell, cols, cell_side);

        if (cols != old_cols) {
            std::memcpy(static_cast<uint8_t*>(p->overlay) + cols_off, &cols, sizeof(cols));
        }
        if (std::fabs(cell_side - old_cell) > 1e-4f) {
            std::memcpy(static_cast<uint8_t*>(p->overlay) + cell_off, &cell_side, sizeof(cell_side));
        }
        return 0;
    };

    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &c, nullptr, &ex);
}

void NM_CALL hook_ingame_state_leave_reset_p5(nm_hook_context_t* /*ctx*/, void* /*ud*/) {
    // Auto-reset opt-in u32 stack wire sentinel on disconnect / leaving in-game state
    // so subsequent sessions default cleanly to vanilla u16 wire format until handshake opt-in.
    g_u32_stack_wire_enabled.store(false, std::memory_order_release);
    std::lock_guard<std::mutex> lock(g_effect_handles_mutex);
    g_ephemeral_effect_handles.clear();
    if (Phase5Services* self = g_p5_self.load(std::memory_order_acquire)) {
        self->invalidate_all_effect_handles_no_destroy();
    }
}

void NM_CALL hook_entity_mgr_remove_fx_pre(nm_hook_context_t* ctx, void* /*ud*/) {
    if (!ctx) return;
    Phase5Services* self = g_p5_self.load(std::memory_order_acquire);
    if (!self || !self->has_active_effect_handles()) return;
    const uint64_t ent_ptr = ctx->args[1];
    if (ent_ptr == 0u) return;
    self->invalidate_effect_handles_for_entity(ent_ptr);
}

#endif // _WIN32

} // namespace

Phase5Services::~Phase5Services() {
    Phase5Services* expected = this;
    (void)g_p5_self.compare_exchange_strong(
        expected, nullptr, std::memory_order_acq_rel, std::memory_order_acquire);
}

void Phase5Services::install_live_hooks(
    nm_build_id_t   build_id,
    uint64_t        image_base,
    HookEngine&     hooks,
    GameAllocator&  allocator,
    Phase4Services& phase4) {
    build_id_ = build_id;
    image_base_ = image_base;
    allocator_ = &allocator;
    phase4_ = &phase4;
    g_p5_build_id.store(build_id, std::memory_order_release);
    g_p5_image_base.store(image_base, std::memory_order_release);
    g_p5_allocator.store(&allocator, std::memory_order_release);
    g_p5_self.store(this, std::memory_order_release);

#if defined(_WIN32)
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

    auto arm_chain = [&](const char* sym_name, nm_hook_phase_t phase, nm_hook_chain_callback_t cb) -> bool {
        const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
        if (!sym || sym->rva == 0 || sym->status == NM_SYM_STATUS_UNVERIFIED) return false;
        const uint64_t addr = image_base + sym->rva;
        if (!ptr_readable_p5(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 24)) return false;

        nm_hook_handle_t handle = NM_HOOK_INVALID;
        const nm_status_t st = hooks.install_inline_chain(addr, sym->expected_bytes_hex, phase, 0, cb, nullptr, &handle);
        if (st == NM_OK && handle != NM_HOOK_INVALID) {
            installed_handles_.push_back(handle);
            return true;
        }
        logger_logf("WARN", "[PHASE5] Failed to arm chain hook '%s' at 0x%llX (st=%d)",
                    sym_name, static_cast<unsigned long long>(addr), static_cast<int>(st));
        return false;
    };

    const bool ok_stack_deser = arm_chain("items.stack_deserialise",         NM_HOOK_PHASE_PRE, &hook_stack_deserialise_pre);
    const bool ok_fmt_count   = arm_chain("ui.format_stack_count",           NM_HOOK_PHASE_PRE, &hook_format_stack_count_pre);
    const bool ok_sock_cell   = arm_chain("ui.socket_overlay_set_cell_side", NM_HOOK_PHASE_PRE, &hook_socket_overlay_set_cell_side_pre);
    const bool ok_sock_rebd   = arm_chain("ui.socket_overlay_rebuild",       NM_HOOK_PHASE_PRE, &hook_socket_overlay_rebuild_pre);
    const bool ok_ig_leave = arm_chain(
        "frame.ingame_state_leave", NM_HOOK_PHASE_PRE, &hook_ingame_state_leave_reset_p5);
    const bool ok_ent_remove = arm_chain(
        "world.entity_mgr_remove", NM_HOOK_PHASE_PRE, &hook_entity_mgr_remove_fx_pre);

    logger_logf(
        "INFO",
        "[PHASE5] Armed live hooks (stack_deser=%s fmt_count=%s sock_cell=%s "
        "sock_rebuild=%s ig_leave=%s ent_remove=%s)",
                ok_stack_deser ? "OK" : "SKIP",
                ok_fmt_count   ? "OK" : "SKIP",
                ok_sock_cell   ? "OK" : "SKIP",
                ok_sock_rebd   ? "OK" : "SKIP",
                ok_ig_leave    ? "OK" : "SKIP",
                ok_ent_remove  ? "OK" : "SKIP");
#else
    (void)hooks;
#endif
}

bool Phase5Services::reset(HookEngine* hooks) {
    if (hooks && !hooks->remove_registered(installed_handles_)) return false;
    installed_handles_.clear();

    g_u32_stack_wire_enabled.store(false, std::memory_order_release);
    g_format_millions_enabled.store(false, std::memory_order_release);
    g_compact_sockets_enabled.store(false, std::memory_order_release);
    g_compact_sockets_ever_enabled.store(false, std::memory_order_release);

    {
        std::lock_guard<std::mutex> lock(g_effect_handles_mutex);
        g_ephemeral_effect_handles.clear();
    }
    clear_effect_handles();

    build_id_ = NM_BUILD_UNKNOWN;
    image_base_ = 0;
    allocator_ = nullptr;
    phase4_ = nullptr;
    g_p5_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_p5_image_base.store(0, std::memory_order_release);
    g_p5_allocator.store(nullptr, std::memory_order_release);
    Phase5Services* expected = this;
    g_p5_self.compare_exchange_strong(expected, nullptr, std::memory_order_release);
    return true;
}

// ============================================================================
// ABI 0.6.0 Service Entry Points (slots 139..144)
// ============================================================================

nm_status_t Phase5Services::stack_set_u32_wire_enabled(int32_t enabled) {
    g_u32_stack_wire_enabled.store(enabled != 0, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase5Services::stack_set_format_millions_enabled(int32_t enabled) {
    g_format_millions_enabled.store(enabled != 0, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase5Services::stack_set_entity_override(uint32_t entity_id, uint32_t stack_size) const {
    if (entity_id == 0u || stack_size == 0u) return NM_ERR_INVALID_ARG;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || build_id_ == NM_BUILD_UNKNOWN || image_base_ == 0) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        uint32_t      stack_size;
    } ctx{build_id_, image_base_, entity_id, stack_size};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* world = resolve_client_world_unguarded(c->bid, c->base);
        if (!world) return -1;

        void* ent = resolve_entity_unguarded(c->bid, world, c->entity_id);
        if (!ent) return -2;

        void* stack_comp = call_get_component_p5_unguarded(c->bid, c->base, "items.get_stack_component", ent);
        if (!stack_comp) {
            // Also support WorldItem ground entities by dereferencing WorldItem+0x28 ItemEntity*.
            void* wi = call_get_component_p5_unguarded(c->bid, c->base, "components.get_world_item", ent);
            if (wi) {
                void* inner_item = nullptr;
                if (read_mem_p5(wi, off_or_p5(c->bid, "items.world_item.item_entity", 0x28u), inner_item) && inner_item) {
                    stack_comp = call_get_component_p5_unguarded(c->bid, c->base, "items.get_stack_component", inner_item);
                }
            }
        }
        if (!stack_comp) return -3;

        const size_t size_off = off_or_p5(c->bid, "items.stack.size", 0x18u);
        if (!ptr_readable_p5(stack_comp, size_off + sizeof(uint32_t))) return -4;
        return Phase5Services::apply_stack_override_to_component(stack_comp, size_off, c->stack_size) ? 0 : -4;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || rc == -3) return NM_ERR_NOT_FOUND;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase5Services::ui_set_compact_sockets_enabled(int32_t enabled) {
    const bool flag = (enabled != 0);
    if (flag) {
        g_compact_sockets_ever_enabled.store(true, std::memory_order_release);
    }
    g_compact_sockets_enabled.store(flag, std::memory_order_release);
    return NM_OK;
}

nm_status_t Phase5Services::world_create_client_object_ex(
    const char* metadata_utf8,
    float       x,
    float       y,
    float       z,
    float       rotation_rad,
    float       scale,
    uint64_t*   out_handle) {
    if (!metadata_utf8 || metadata_utf8[0] == '\0' || !out_handle) return NM_ERR_INVALID_ARG;
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) ||
        !std::isfinite(rotation_rad) || !std::isfinite(scale) || scale < 0.0f) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    std::string canonical_key;
    std::string ot_file_path;
    if (!Phase2Services::canonicalize_object_type_path(metadata_utf8, canonical_key, ot_file_path)) {
        return NM_ERR_INVALID_ARG;
    }

    const float effective_scale = (scale > 0.0f) ? scale : 1.0f;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || build_id_ == NM_BUILD_UNKNOWN || image_base_ == 0 || !allocator_) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    const std::wstring meta_w = utf8_to_wide_p5(canonical_key.c_str());
    const std::wstring ot_file_w = utf8_to_wide_p5(ot_file_path.c_str());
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
        float          rotation_rad;
        float          scale;
        void*          created = nullptr;
        nm_status_t    status = NM_ERR_GAME_EXCEPTION;
    } ctx{
        build_id_, image_base_,
        meta_w.c_str(), static_cast<uint64_t>(meta_w.size()),
        ot_file_w.c_str(), static_cast<uint64_t>(ot_file_w.size()),
        in_overlay,
        x, y, z, rotation_rad, effective_scale, nullptr, NM_ERR_GAME_EXCEPTION,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        void* world = resolve_client_world_unguarded(c->bid, c->base);
        if (!world) {
            c->status = NM_ERR_NOT_INITIALIZED;
            return -1;
        }

        const uint64_t fn_rm_inst   = sym_addr_p5(c->bid, c->base, "world.resource_mgr_instance");
        const uint64_t fn_rm_get    = sym_addr_p5(c->bid, c->base, "world.resource_mgr_get_ot");
        const uint64_t fn_ctor      = sym_addr_p5(c->bid, c->base, "world.create_client_object");
        const uint64_t fn_alloc     = sym_addr_p5(c->bid, c->base, "allocator.alloc");
        const uint64_t fn_free      = sym_addr_p5(c->bid, c->base, "allocator.free");
        const uint64_t fn_fs_holder = sym_addr_p5(c->bid, c->base, "files.filesystem_holder_get");
        const uint64_t fn_fs_exists = sym_addr_p5(c->bid, c->base, "files.exists_query");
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
            if (!holder || !read_mem_p5(holder, 0x08u, fs) || !fs) {
                c->status = NM_ERR_NOT_INITIALIZED;
                return -1;
            }
            WStringViewP5 ot_wsv{c->ot_file_ptr, c->ot_file_len};
            using FsExistsFn = uint8_t(NM_CALL*)(void*, const WStringViewP5*);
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

        WStringViewP5 wsv{c->meta_ptr, c->meta_len};
        using RmGetOtFn = void*(NM_CALL*)(void*, const WStringViewP5*, const WStringViewP5*);
        void* ot_slot = reinterpret_cast<RmGetOtFn>(static_cast<uintptr_t>(fn_rm_get))(rm, &wsv, &wsv);
        if (!ot_slot) {
            c->status = NM_ERR_NOT_FOUND;
            return -3;
        }
        if (!Phase2Services::validate_object_type_slot(ot_slot)) {
            c->status = NM_ERR_INVALID_ARG;
            return -6;
        }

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
            mem, &slot_handle, world, 0u, 1u);
        if (!ent) {
            if (fn_free != 0) {
                auto raw_free = reinterpret_cast<GameAllocator::RawFreeFn>(static_cast<uintptr_t>(fn_free));
                raw_free(mem);
            }
            c->status = NM_ERR_GAME_EXCEPTION;
            return -5;
        }

        void* pos = nullptr;
        (void)read_mem_p5(ent, off_or_p5(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) {
            pos = call_get_component_p5_unguarded(c->bid, c->base, "components.get_positioned", ent);
        }
        void* render = call_get_component_p5_unguarded(c->bid, c->base, "components.get_render", ent);
        if (pos && !ptr_readable_p5(pos, 0x2C0u)) pos = nullptr;
        if (render && !ptr_readable_p5(render, 0x140u)) render = nullptr;

        (void)Phase5Services::apply_client_object_transform(
            pos,
            off_or_p5(c->bid, "components.positioned.grid_x", 0x294u),
            off_or_p5(c->bid, "components.positioned.grid_y", 0x298u),
            off_or_p5(c->bid, "components.positioned.rotation", 0x29Cu),
            off_or_p5(c->bid, "components.positioned.world_x", 0x2B8u),
            off_or_p5(c->bid, "components.positioned.world_y", 0x2BCu),
            off_or_p5(c->bid, "components.positioned.world_z", 0x2B4u),
            render,
            off_or_p5(c->bid, "components.render.world_pos", 0x120u),
            off_or_p5(c->bid, "components.render.bounds", 0x12Cu),
            c->x, c->y, c->z, c->rotation_rad, c->scale);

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
    (void)effective_scale;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase5Services::world_play_effect(uint32_t target_entity_id, const char* effect_path_utf8) {
    if (!effect_path_utf8 || effect_path_utf8[0] == '\0') return NM_ERR_INVALID_ARG;

    const std::string normalized = normalize_effect_path(effect_path_utf8);
    if (normalized.empty()) return NM_ERR_INVALID_ARG;

    // Validate metadata/asset paths up front:
    //  - .ao paths route through world.effect_task_vtable (NEVER ResourceManager::GetObjectType!).
    //  - .ot / extensionless paths route through world_create_client_object_ex (strict .ot-only guard).
    //  - Other asset extensions (.epk, .pet, .act, .dds, .ogg, etc.) are rejected with NM_ERR_INVALID_ARG.
    const bool is_metadata_path = looks_like_metadata_path(normalized);
    const bool is_ao_effect = is_metadata_path && is_effect_asset_path(normalized);
    std::string canonical_key;
    std::string ot_file_path;
    if (is_metadata_path && !is_ao_effect &&
        !Phase2Services::canonicalize_object_type_path(effect_path_utf8, canonical_key, ot_file_path)) {
        return NM_ERR_INVALID_ARG;
    }

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || build_id_ == NM_BUILD_UNKNOWN || image_base_ == 0) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    // 0. Dedicated .ao effect path via world.effect_task_vtable (NEVER calls create_client_object!).
    if (is_ao_effect) {
        const std::wstring eff_w = utf8_to_wide_p5(normalized.c_str());
        if (eff_w.empty()) return NM_ERR_INVALID_ARG;

        const bool in_overlay = (nm_has_file_overlay(normalized.c_str(), nullptr) == NM_OK);

        struct EffectTaskRaw {
            uint64_t vtable;
            uint8_t  payload[0xA0];
        };
        static_assert(sizeof(EffectTaskRaw) == 0xA8u, "EffectTaskRaw must be 0xA8 bytes");

        struct MsvcWStringRaw {
            union {
                wchar_t  buf[8];
                wchar_t* ptr;
            };
            uint64_t size;
            uint64_t cap;
        };
        static_assert(sizeof(MsvcWStringRaw) == 32u, "MsvcWStringRaw must be 32 bytes");

        struct GealValRaw {
            uint8_t data[0x20];
            int8_t  tag;
            uint8_t pad[7];
        };
        static_assert(sizeof(GealValRaw) == 0x28u, "GealValRaw must be 0x28 bytes");

        struct GealValVecRaw {
            GealValRaw* begin;
            GealValRaw* end;
            GealValRaw* cap;
            GealValRaw  inline0;
        };
        static_assert(sizeof(GealValVecRaw) == 0x40u, "GealValVecRaw must be 0x40 bytes");

        struct AoEffectCtx {
            nm_build_id_t       bid;
            uint64_t            base;
            uint32_t            req_entity_id;
            const wchar_t*      eff_ptr;
            uint64_t            eff_len;
            bool                in_overlay;
            void**              vtbl = nullptr;
            uint64_t            fn_vec_dtor = 0u;
            bool                task_ready = false;
            bool                exec_ran = false;
            alignas(16) EffectTaskRaw  task{};
            alignas(16) GealValRaw     target_val{};
            alignas(16) GealValVecRaw  out_vec{};
            nm_status_t         status = NM_ERR_GAME_EXCEPTION;
        } ectx{};
        ectx.bid = build_id_;
        ectx.base = image_base_;
        ectx.req_entity_id = target_entity_id;
        ectx.eff_ptr = eff_w.c_str();
        ectx.eff_len = static_cast<uint64_t>(eff_w.size());
        ectx.in_overlay = in_overlay;
        std::memset(&ectx.task, 0, sizeof(ectx.task));
        std::memset(&ectx.target_val, 0, sizeof(ectx.target_val));
        std::memset(&ectx.out_vec, 0, sizeof(ectx.out_vec));
        ectx.out_vec.begin = &ectx.out_vec.inline0;
        ectx.out_vec.end   = &ectx.out_vec.inline0;
        ectx.out_vec.cap   = &ectx.out_vec.inline0 + 1;
        ectx.out_vec.inline0.tag = -1;

        auto prep_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<AoEffectCtx*>(raw);
            void* world = resolve_client_world_unguarded(c->bid, c->base);
            if (!world) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }
            void* ent = resolve_entity_unguarded(c->bid, world, c->req_entity_id);
            if (!ent) { c->status = NM_ERR_NOT_FOUND; return -2; }

            const uint64_t vt_addr      = sym_addr_p5(c->bid, c->base, "world.effect_task_vtable");
            const uint64_t fn_assign    = sym_addr_p5(c->bid, c->base, "runtime.wstring_assign");
            const uint64_t fn_vec_dtor  = sym_addr_p5(c->bid, c->base, "geal.value_vec_dtor");
            const uint64_t fn_fs_holder = sym_addr_p5(c->bid, c->base, "files.filesystem_holder_get");
            const uint64_t fn_fs_exists = sym_addr_p5(c->bid, c->base, "files.exists_query");
            if (vt_addr == 0 || fn_assign == 0) {
                c->status = NM_ERR_SYMBOL_NOT_FOUND;
                return -3;
            }

            if (!c->in_overlay) {
                if (fn_fs_holder == 0 || fn_fs_exists == 0) {
                    c->status = NM_ERR_SYMBOL_NOT_FOUND;
                    return -3;
                }
                using HolderGetFn = void*(NM_CALL*)();
                void* holder = reinterpret_cast<HolderGetFn>(static_cast<uintptr_t>(fn_fs_holder))();
                void* fs = nullptr;
                if (!holder || !read_mem_p5(holder, 0x08u, fs) || !fs) {
                    c->status = NM_ERR_NOT_INITIALIZED;
                    return -1;
                }
                WStringViewP5 wsv{c->eff_ptr, c->eff_len};
                using FsExistsFn = uint8_t(NM_CALL*)(void*, const WStringViewP5*);
                if (reinterpret_cast<FsExistsFn>(static_cast<uintptr_t>(fn_fs_exists))(fs, &wsv) == 0u) {
                    c->status = NM_ERR_NOT_FOUND;
                    return -2;
                }
            }

            auto** vtbl = reinterpret_cast<void**>(static_cast<uintptr_t>(vt_addr));
            if (!ptr_readable_p5(vtbl, 5 * sizeof(void*)) || !vtbl[2] || !vtbl[4]) {
                c->status = NM_ERR_SYMBOL_NOT_FOUND;
                return -3;
            }

            void* effect_ot = acquire_effect_ot_handle_unguarded(c->bid, c->base);
            if (!effect_ot) {
                c->status = NM_ERR_NOT_FOUND;
                return -4;
            }

            c->vtbl = vtbl;
            c->fn_vec_dtor = fn_vec_dtor;
            c->task.vtable = vt_addr;
            init_effect_task_payload_defaults(c->task.payload, 1.0f, 0.0f);
            std::memcpy(c->task.payload + 0x60u, &effect_ot, sizeof(effect_ot));
            auto* path_ws = reinterpret_cast<MsvcWStringRaw*>(c->task.payload + 0x40u);
            path_ws->cap = 7u;
            // Mark ready before fn_assign so vtbl[4] always releases effect_ot on fault.
            c->task_ready = true;
            using WAssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
            reinterpret_cast<WAssignFn>(static_cast<uintptr_t>(fn_assign))(
                path_ws, c->eff_ptr, c->eff_len);

            std::memcpy(c->target_val.data, &ent, sizeof(ent));
            c->target_val.tag = 1;
            c->status = NM_OK;
            return 0;
        };

        auto exec_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<AoEffectCtx*>(raw);
            c->exec_ran = true;
            using ExecTaskFn = void*(NM_CALL*)(void*, void*, void*);
            reinterpret_cast<ExecTaskFn>(c->vtbl[2])(&c->task, &c->out_vec, &c->target_val);
            return 0;
        };

        auto cleanup_vec_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<AoEffectCtx*>(raw);
            using VecDtorFn = void(NM_CALL*)(void*);
            reinterpret_cast<VecDtorFn>(static_cast<uintptr_t>(c->fn_vec_dtor))(&c->out_vec);
            return 0;
        };

        auto cleanup_task_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<AoEffectCtx*>(raw);
            using DtorTaskFn = void(NM_CALL*)(void*, uint8_t);
            reinterpret_cast<DtorTaskFn>(c->vtbl[4])(&c->task, 0u);
            return 0;
        };

        int64_t erc = 0;
        nm_exception_info_t eex{};
        nm_status_t final_st = invoke_guarded(prep_fn, &ectx, &erc, &eex);
        if (final_st == NM_OK) {
            final_st = ectx.status;
        }
        if (final_st == NM_OK) {
            final_st = invoke_guarded(exec_fn, &ectx, &erc, &eex);
        }
        if (ectx.exec_ran && ectx.fn_vec_dtor != 0u) {
            (void)invoke_guarded(cleanup_vec_fn, &ectx, &erc, &eex);
        }
        if (ectx.task_ready && ectx.vtbl && ectx.vtbl[4]) {
            (void)invoke_guarded(cleanup_task_fn, &ectx, &erc, &eex);
        }
        return final_st;
    }

    // Resolve target entity (0 => local player) and its live world coordinates inside invoke_guarded.
    struct TargetCtx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      req_entity_id;
        uint32_t      resolved_entity_id = 0;
        float         wx = 0.0f;
        float         wy = 0.0f;
        float         wz = 0.0f;
        float         rot = 0.0f;
    } tctx{build_id_, image_base_, target_entity_id, 0, 0.0f, 0.0f, 0.0f, 0.0f};

    auto resolve_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<TargetCtx*>(raw);
        void* world = resolve_client_world_unguarded(c->bid, c->base);
        if (!world) return -1;

        void* ent = resolve_entity_unguarded(c->bid, world, c->req_entity_id);
        if (!ent) return -2;

        (void)read_mem_p5(ent, off_or_p5(c->bid, "world.entity.id", 0x88u), c->resolved_entity_id);

        void* pos = nullptr;
        (void)read_mem_p5(ent, off_or_p5(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) {
            pos = call_get_component_p5_unguarded(c->bid, c->base, "components.get_positioned", ent);
        }
        if (!pos || !ptr_readable_p5(pos, 0x2C0u)) return -3;

        (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.world_x", 0x2B8u), c->wx);
        (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.world_y", 0x2BCu), c->wy);
        (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.rotation", 0x29Cu), c->rot);

        int32_t grid_z = 0x7FFFFFFF;
        (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.grid_z", 0x290u), grid_z);
        if (grid_z != 0x7FFFFFFF) {
            (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.world_z", 0x2B4u), c->wz);
        } else {
            const uint64_t fn_z = sym_addr_p5(c->bid, c->base, "world.positioned_get_world_z");
            if (fn_z != 0) {
                using GetZFn = float(NM_CALL*)(void*);
                c->wz = reinterpret_cast<GetZFn>(static_cast<uintptr_t>(fn_z))(pos);
            } else {
                (void)read_mem_p5(pos, off_or_p5(c->bid, "components.positioned.world_z", 0x2B4u), c->wz);
            }
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(resolve_fn, &tctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || rc == -3) return NM_ERR_NOT_FOUND;

    // 1. If the caller supplied a bare GEAL entity function name (no path separators / dots), try GEAL invocation first.
    if (!is_metadata_path && phase4_ != nullptr && tctx.resolved_entity_id != 0u) {
        size_t out_len = 0;
        const nm_status_t geal_st = phase4_->geal_invoke_function(
            tctx.resolved_entity_id, normalized.c_str(), "[]", nullptr, 0, &out_len);
        if (geal_st == NM_OK) {
            return NM_OK;
        }
    }

    // 2. Spawn client-side VFX object at the target entity's world coordinates (using canonical extensionless .ot key).
    uint64_t spawned = 0;
    const char* spawn_path = is_metadata_path ? canonical_key.c_str() : normalized.c_str();
    const nm_status_t spawn_st = world_create_client_object_ex(
        spawn_path, tctx.wx, tctx.wy, tctx.wz, tctx.rot, 1.0f, &spawned);
    if (spawn_st != NM_OK) {
        return spawn_st;
    }

    // Bound ephemeral effect objects so repeated plays never leak unbounded entities.
    uint64_t evicted = 0;
    {
        std::lock_guard<std::mutex> lock(g_effect_handles_mutex);
        g_ephemeral_effect_handles.push_back(spawned);
        if (g_ephemeral_effect_handles.size() > kMaxTrackedEphemeralEffects) {
            evicted = g_ephemeral_effect_handles.front();
            g_ephemeral_effect_handles.pop_front();
        }
    }
    if (evicted != 0) {
        struct EvictCtx {
            nm_build_id_t bid;
            uint64_t      base;
            void*         ent;
        } ectx{build_id_, image_base_, reinterpret_cast<void*>(static_cast<uintptr_t>(evicted))};
        auto evict_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<EvictCtx*>(raw);
            if (!ptr_readable_p5(c->ent, 0x90u)) return 0;
            const uint64_t fn_rm = sym_addr_p5(c->bid, c->base, "world.entity_mark_for_removal");
            if (fn_rm != 0) {
                using MarkRmFn = void(NM_CALL*)(void*);
                reinterpret_cast<MarkRmFn>(static_cast<uintptr_t>(fn_rm))(c->ent);
            }
            return 0;
        };
        nm_exception_info_t ev_ex{};
        (void)invoke_guarded(evict_fn, &ectx, nullptr, &ev_ex);

        static std::atomic<uint32_t> s_ephemeral_warns{0};
        if (s_ephemeral_warns.fetch_add(1u, std::memory_order_relaxed) < 8u) {
            try {
                logger_logf("WARN", "[PHASE5] Ephemeral effect pool exceeded %zu; evicting oldest handle 0x%llx.",
                            kMaxTrackedEphemeralEffects, static_cast<unsigned long long>(evicted));
            } catch (...) {
            }
        }
    }
    return NM_OK;
#else
    (void)target_entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

bool Phase5Services::is_u32_wire_enabled() const noexcept {
    return g_u32_stack_wire_enabled.load(std::memory_order_acquire);
}

bool Phase5Services::is_format_millions_enabled() const noexcept {
    return g_format_millions_enabled.load(std::memory_order_acquire);
}

bool Phase5Services::is_compact_sockets_enabled() const noexcept {
    return g_compact_sockets_enabled.load(std::memory_order_acquire);
}

// ============================================================================
// Pure Deterministic Cross-Platform Helpers
// ============================================================================

bool Phase5Services::try_deserialise_u32_stack_wire(
    bool             wire_enabled,
    void*            stack_comp,
    size_t           stack_size_offset,
    StackWireStream* stream) noexcept {
    if (!wire_enabled || !stack_comp || !stream || !stream->data) return false;
    if (stream->pos > stream->size) return false;

    const uint64_t remaining = stream->size - stream->pos;
    if (remaining < 2u) return false;

    uint16_t sentinel = 0;
    std::memcpy(&sentinel, stream->data + stream->pos, sizeof(sentinel));
    if (sentinel != 0xFFFFu) {
        return false; // Standard <= 65534 vanilla wire path
    }

    // Short-buffer guard: 0xFFFF sentinel requires 4 trailing LE u32 bytes (6 bytes total).
    if (remaining < 6u) {
        return false;
    }

    uint32_t value = 0;
    std::memcpy(&value, stream->data + stream->pos + 2u, sizeof(value));
    std::memcpy(static_cast<uint8_t*>(stack_comp) + stack_size_offset, &value, sizeof(value));
    stream->pos += 6u;
    return true;
}

bool Phase5Services::format_stack_count_millions(uint32_t count, std::string& out_utf8) {
    if (count < 1000000u) return false;
    const uint32_t tenths = count / 100000u; // floor(count / 1e6 * 10)
    const uint32_t whole = tenths / 10u;
    const uint32_t frac = tenths % 10u;

    char buf[16] = {};
    if (frac == 0u) {
        std::snprintf(buf, sizeof(buf), "%uM", whole);
    } else {
        std::snprintf(buf, sizeof(buf), "%u.%uM", whole, frac);
    }
    out_utf8.assign(buf);
    return true;
}

bool Phase5Services::apply_stack_override_to_component(
    void*    stack_comp,
    size_t   stack_size_offset,
    uint32_t stack_size) noexcept {
    if (!stack_comp || stack_size == 0u) return false;
    std::memcpy(static_cast<uint8_t*>(stack_comp) + stack_size_offset, &stack_size, sizeof(stack_size));
    return true;
}

Phase5Services::CompactSocketLayout Phase5Services::compute_compact_socket_layout(
    uint8_t  item_w,
    uint8_t  item_h,
    uint32_t socket_count) noexcept {
    CompactSocketLayout out{};
    if (item_w == 0 || item_h == 0) {
        out.cols = 1;
        out.rows = 1;
        out.scale = 1.0f;
        out.compacted = false;
        return out;
    }

    const uint32_t capacity = static_cast<uint32_t>(item_w) * static_cast<uint32_t>(item_h);
    if (socket_count <= capacity) {
        out.cols = static_cast<uint32_t>(item_w);
        out.rows = static_cast<uint32_t>(item_h);
        out.scale = 1.0f;
        out.compacted = false;
        return out;
    }

    uint32_t best_c = 1;
    uint32_t best_r = socket_count;
    float best_scale = -1.0f;
    const uint32_t max_c = std::min<uint32_t>(socket_count, 6u);
    for (uint32_t c = 1; c <= max_c; ++c) {
        const uint32_t r = (socket_count + c - 1u) / c;
        const float sx = static_cast<float>(item_w) / static_cast<float>(c);
        const float sy = static_cast<float>(item_h) / static_cast<float>(r);
        const float scale = (sx < sy) ? sx : sy;
        // Maximize icon scale; on tie prefer larger c (e.g. 2x2 w/ 5-6 -> c=3,r=2; 1x3 w/ 6 -> c=2,r=3).
        if (scale > best_scale + 1e-6f || (std::fabs(scale - best_scale) <= 1e-6f && c > best_c)) {
            best_scale = scale;
            best_c = c;
            best_r = r;
        }
    }

    out.cols = best_c;
    out.rows = best_r;
    out.scale = best_scale;
    out.compacted = true;
    return out;
}

float Phase5Services::unpack_xmm_f32(uint64_t raw_bits) noexcept {
    const uint32_t lo = static_cast<uint32_t>(raw_bits & 0xFFFFFFFFull);
    float value = 0.0f;
    std::memcpy(&value, &lo, sizeof(value));
    return value;
}

uint64_t Phase5Services::pack_xmm_f32(float value) noexcept {
    uint32_t lo = 0;
    std::memcpy(&lo, &value, sizeof(lo));
    return static_cast<uint64_t>(lo);
}

bool Phase5Services::apply_socket_overlay_rebuild_pre(
    bool      compact_enabled,
    uint8_t   item_w,
    uint8_t   item_h,
    uint32_t  socket_count,
    float     raw_cell_side,
    uint32_t& overlay_cols,
    float&    overlay_cell_side) noexcept {
    if (item_w == 0 || item_h == 0 || raw_cell_side <= 0.0f) return false;

    const CompactSocketLayout layout = compute_compact_socket_layout(item_w, item_h, socket_count);
    if (!compact_enabled || !layout.compacted) {
        // Restore stock cols & unscaled cell_side if previously compacted (#163 note #2).
        overlay_cols = static_cast<uint32_t>(item_w);
        overlay_cell_side = raw_cell_side;
        return false;
    }

    overlay_cols = layout.cols;
    overlay_cell_side = raw_cell_side * layout.scale;
    return true;
}

bool Phase5Services::apply_socket_overlay_set_cell_side_pre(
    bool      compact_enabled,
    uint8_t   item_w,
    uint8_t   item_h,
    uint32_t  socket_count,
    float     raw_cell_side,
    uint32_t& overlay_cols,
    uint64_t& xmm1_bits) noexcept {
    if (item_w == 0 || item_h == 0) return false;

    const float base_cell = (raw_cell_side > 0.0f) ? raw_cell_side : unpack_xmm_f32(xmm1_bits);
    if (base_cell <= 0.0f || !std::isfinite(base_cell)) return false;

    const CompactSocketLayout layout = compute_compact_socket_layout(item_w, item_h, socket_count);
    if (!compact_enabled || !layout.compacted) {
        // Restore stock cols & pass unscaled float packed in low 32 bits of xmm1 (#163 notes #1 & #2).
        overlay_cols = static_cast<uint32_t>(item_w);
        xmm1_bits = pack_xmm_f32(base_cell);
        return false;
    }

    overlay_cols = layout.cols;
    xmm1_bits = pack_xmm_f32(base_cell * layout.scale);
    return true;
}

bool Phase5Services::apply_client_object_transform(
    void*  positioned_comp,
    size_t grid_x_off,
    size_t grid_y_off,
    size_t rot_off,
    size_t world_x_off,
    size_t world_y_off,
    size_t world_z_off,
    void*  render_comp,
    size_t render_pos_off,
    size_t render_bounds_off,
    float  x,
    float  y,
    float  z,
    float  rotation_rad,
    float  scale) noexcept {
    bool wrote_any = false;
    if (positioned_comp) {
        constexpr float kGridScale = 250.0f / 23.0f;
        const int32_t gx = static_cast<int32_t>(std::lround(x / kGridScale));
        const int32_t gy = static_cast<int32_t>(std::lround(y / kGridScale));
        auto* p = static_cast<uint8_t*>(positioned_comp);
        std::memcpy(p + grid_x_off,  &gx, sizeof(gx));
        std::memcpy(p + grid_y_off,  &gy, sizeof(gy));
        std::memcpy(p + rot_off,     &rotation_rad, sizeof(rotation_rad));
        std::memcpy(p + world_x_off, &x, sizeof(x));
        std::memcpy(p + world_y_off, &y, sizeof(y));
        std::memcpy(p + world_z_off, &z, sizeof(z));
        wrote_any = true;
    }
    if (render_comp) {
        auto* r = static_cast<uint8_t*>(render_comp);
        const float pos3[3] = {x, y, z};
        std::memcpy(r + render_pos_off, pos3, sizeof(pos3));
        if (scale > 0.0f && std::fabs(scale - 1.0f) > 1e-6f) {
            float bounds3[3] = {0.0f, 0.0f, 0.0f};
            std::memcpy(bounds3, r + render_bounds_off, sizeof(bounds3));
            bounds3[0] *= scale;
            bounds3[1] *= scale;
            bounds3[2] *= scale;
            std::memcpy(r + render_bounds_off, bounds3, sizeof(bounds3));
        }
        wrote_any = true;
    }
    return wrote_any;
}

std::string Phase5Services::normalize_effect_path(const char* raw_path_utf8) {
    if (!raw_path_utf8) return {};
    std::string out(raw_path_utf8);
    // Trim leading/trailing ASCII whitespace
    size_t start = 0;
    while (start < out.size() && (out[start] == ' ' || out[start] == '\t' || out[start] == '\r' || out[start] == '\n')) {
        ++start;
    }
    size_t end = out.size();
    while (end > start && (out[end - 1] == ' ' || out[end - 1] == '\t' || out[end - 1] == '\r' || out[end - 1] == '\n')) {
        --end;
    }
    out = out.substr(start, end - start);
    for (char& ch : out) {
        if (ch == '\\') ch = '/';
    }
    while (!out.empty() && out.front() == '/') {
        out.erase(out.begin());
    }
    return out;
}

bool Phase5Services::looks_like_metadata_path(const std::string& normalized_path) noexcept {
    return normalized_path.find('/') != std::string::npos || normalized_path.find('.') != std::string::npos;
}

// .ao only: world.effect_res_mgr_get_or_load loads AnimatedObjectType, whose loader throws for any other
// extension while the resource bucket's critical section is held. .epk needs a separate EffectPack loader.
bool Phase5Services::is_effect_asset_path(const std::string& normalized_path) noexcept {
    if (normalized_path.empty() || normalized_path.back() == '/') return false;
    // Reject traversal or empty segments
    size_t seg_begin = 0;
    while (seg_begin <= normalized_path.size()) {
        const size_t slash = normalized_path.find('/', seg_begin);
        const size_t seg_end = (slash == std::string::npos) ? normalized_path.size() : slash;
        const size_t seg_len = seg_end - seg_begin;
        if (seg_len == 0u) return false;
        if ((seg_len == 1u && normalized_path[seg_begin] == '.') ||
            (seg_len == 2u && normalized_path[seg_begin] == '.' && normalized_path[seg_begin + 1u] == '.')) {
            return false;
        }
        if (slash == std::string::npos) break;
        seg_begin = slash + 1u;
    }
    const size_t last_slash = normalized_path.find_last_of('/');
    const size_t last_seg = (last_slash == std::string::npos) ? 0u : (last_slash + 1u);
    const size_t dot = normalized_path.find_last_of('.');
    if (dot == std::string::npos || dot <= last_seg) return false;
    if (normalized_path.size() - dot != 3u) return false;
    const char c1 = normalized_path[dot + 1u];
    const char c2 = normalized_path[dot + 2u];
    return (c1 == 'a' || c1 == 'A') && (c2 == 'o' || c2 == 'O');
}

// ============================================================================
// ABI 0.11.0: Runtime Effect Handles, Transform, Parameter, Stop, Preload,
// and Entity Bone World Position (PoE 3.29.3d static-verified RVAs)
// ============================================================================

namespace {

constexpr size_t   kOffEntityFlags                 = 0x8cu;
constexpr uint32_t kEntityFlagPendingDelete        = 0x01u;
constexpr uint32_t kEntityFlagCannotBeDelete       = 0x10u;
constexpr size_t   kOffPositionedScaleFlags        = 0x1e6u;
constexpr size_t   kOffPositionedScale             = 0x2b0u;
constexpr size_t   kOffEntityMgrDeferredBegin      = 0xe8u;
constexpr size_t   kOffEntityMgrDeferredEnd        = 0xf0u;
constexpr size_t   kMaxDeferredEntitiesScan        = 32768u;
constexpr size_t   kMaxPreloadedEffectHandles      = 2048u;
constexpr size_t   kOffAnimatedChildEntity         = 0x260u;
constexpr size_t   kOffClientAnimCtrlSkeleton      = 0x190u;
constexpr size_t   kOffResHandleRefCount           = 0x3cu;
constexpr float    kGridToWorldP5                  = 250.0f / 23.0f;

struct EffectEntityRef {
    uint64_t entity_ptr = 0u;
    uint32_t entity_id  = 0u;
};

inline nm_effect_handle_t make_fx_handle(uint32_t slot, uint32_t gen) noexcept {
    return (static_cast<uint64_t>(gen) << 32) | static_cast<uint64_t>(slot);
}

// Atomically releases one +0x3C pin, never underflowing below 0. The pin only blocks idle eviction:
// 0 is the normal idle state, and ResourceManager owns the handle's lifetime separately.
bool try_safe_decrement_res_refcount(int32_t* refcount) noexcept {
    if (!refcount) return false;
    std::atomic_ref<int32_t> ref(*refcount);
    int32_t cur = ref.load(std::memory_order_acquire);
    while (cur > 0) {
        if (ref.compare_exchange_weak(
                cur, cur - 1, std::memory_order_acq_rel, std::memory_order_acquire)) {
            return true;
        }
    }
    return false;
}

#if defined(_WIN32)
bool is_live_effect_entity_unguarded(
    nm_build_id_t bid,
    uint64_t      base,
    uint64_t      entity_ptr,
    uint32_t      entity_id) {
    if (bid != NM_BUILD_3_29_3D_328228 || base == 0u || entity_ptr == 0u || entity_id == 0u) {
        return false;
    }
    void* world = resolve_client_world_unguarded(bid, base);
    if (!world) return false;

    void* live = resolve_entity_unguarded(bid, world, entity_id);
    if (live != nullptr) {
        if (static_cast<uint64_t>(reinterpret_cast<uintptr_t>(live)) != entity_ptr) {
            return false;
        }
    } else {
        // When EntityManager+0x104 == 0, world.create_client_object (0x1ec49e7) pushes new
        // entities into the deferred-insert vector [em+0xe8 .. em+0xf0] before tree insertion.
        const size_t em_off = off_or_p5(bid, "world.client_world.entity_manager", 0xA18u);
        const auto* em = static_cast<const uint8_t*>(world) + em_off;
        uintptr_t begin = 0u, end = 0u;
        if (!read_mem_p5(em, kOffEntityMgrDeferredBegin, begin) ||
            !read_mem_p5(em, kOffEntityMgrDeferredEnd, end) ||
            begin == 0u || end <= begin) {
            return false;
        }
        const size_t byte_len = static_cast<size_t>(end - begin);
        const size_t count = (byte_len / sizeof(void*)) < kMaxDeferredEntitiesScan
                                 ? (byte_len / sizeof(void*))
                                 : kMaxDeferredEntitiesScan;
        bool found = false;
        for (size_t i = 0u; i < count; ++i) {
            uint64_t cand = 0u;
            if (!read_mem_p5(reinterpret_cast<const void*>(begin), i * sizeof(uint64_t), cand)) break;
            if (cand == entity_ptr) {
                uint32_t cand_id = 0u;
                if (read_mem_p5(reinterpret_cast<const void*>(static_cast<uintptr_t>(cand)),
                                off_or_p5(bid, "world.entity.id", 0x88u), cand_id) &&
                    cand_id == entity_id) {
                    found = true;
                }
                break;
            }
        }
        if (!found) return false;
    }

    auto* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(entity_ptr));
    uint32_t flags = 0u;
    if (!read_mem_p5(ent, kOffEntityFlags, flags)) {
        return false;
    }
    if ((flags & kEntityFlagPendingDelete) != 0u) {
        return false;
    }
    return true;
}

void destroy_effect_entity_raw_unguarded(
    nm_build_id_t bid,
    uint64_t      base,
    uint64_t      entity_ptr) {
    if (entity_ptr == 0u) return;
    const uint64_t fn_rm = sym_addr_p5(bid, base, "world.entity_mark_for_removal");
    if (fn_rm == 0u) return;
    auto* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(entity_ptr));
    if (!ptr_readable_p5(ent, 0x90u)) return;
    uint32_t flags = 0u;
    if (read_mem_p5(ent, kOffEntityFlags, flags) &&
        (flags & (kEntityFlagCannotBeDelete | kEntityFlagPendingDelete)) != 0u) {
        return;
    }
    using DestroyFn = void(NM_CALL*)(void*);
    reinterpret_cast<DestroyFn>(static_cast<uintptr_t>(fn_rm))(ent);
}

void destroy_effect_entity_unguarded(
    nm_build_id_t bid,
    uint64_t      base,
    uint64_t      entity_ptr,
    uint32_t      entity_id) {
    if (!is_live_effect_entity_unguarded(bid, base, entity_ptr, entity_id)) return;
    destroy_effect_entity_raw_unguarded(bid, base, entity_ptr);
}

// Releases one caller-owned ResourceHandle+0x3C reference returned by
// world.effect_res_mgr_get_or_load (3.29.3d RVA 0xd264c0; verified at 0xd26682:
// `lock inc dword ptr [rax+3Ch]` unconditionally increments +0x3C before return).
void release_res_handle_ref(uint64_t handle_ptr) {
    if (handle_ptr == 0u) return;
    auto* h = reinterpret_cast<int32_t*>(
        static_cast<uintptr_t>(handle_ptr + kOffResHandleRefCount));
    if (!ptr_writable(h, sizeof(int32_t))) return;
    (void)try_safe_decrement_res_refcount(h);
}
#endif

} // namespace

// MurmurHash2-32 (m=0x5bd1e995, r=24, seed=0) with bytes > 0x7F clamped to '?'
// Matches PoE 3.29.3d anim.hash_bone_name (RVA 0x05cf010).
uint32_t Phase5Services::hash_bone_name_murmur2(const char* bone_name_utf8, size_t len) noexcept {
    if (!bone_name_utf8 || len == 0u) return 0u;
    constexpr uint32_t kM = 0x5bd1e995u;
    constexpr int      kR = 24;
    uint32_t h = static_cast<uint32_t>(len); // seed = 0 ^ len
    auto norm_byte = [](char c) noexcept -> uint8_t {
        const auto u = static_cast<uint8_t>(c);
        return (u > 0x7Fu) ? static_cast<uint8_t>('?') : u;
    };
    size_t i = 0u;
    while (len - i >= 4u) {
        uint32_t k = static_cast<uint32_t>(norm_byte(bone_name_utf8[i]))
                   | (static_cast<uint32_t>(norm_byte(bone_name_utf8[i + 1u])) << 8)
                   | (static_cast<uint32_t>(norm_byte(bone_name_utf8[i + 2u])) << 16)
                   | (static_cast<uint32_t>(norm_byte(bone_name_utf8[i + 3u])) << 24);
        k *= kM;
        k ^= k >> kR;
        k *= kM;
        h *= kM;
        h ^= k;
        i += 4u;
    }
    switch (len - i) {
        case 3u: h ^= static_cast<uint32_t>(norm_byte(bone_name_utf8[i + 2u])) << 16; [[fallthrough]];
        case 2u: h ^= static_cast<uint32_t>(norm_byte(bone_name_utf8[i + 1u])) << 8;  [[fallthrough]];
        case 1u: h ^= static_cast<uint32_t>(norm_byte(bone_name_utf8[i]));
                 h *= kM;
                 break;
        default: break;
    }
    h ^= h >> 13;
    h *= kM;
    h ^= h >> 15;
    return h;
}

bool Phase5Services::add_world_offset_finite(
    float  base_coord,
    float  offset,
    float* out_coord) noexcept {
    if (!out_coord || !std::isfinite(base_coord) || !std::isfinite(offset)) return false;
    const double sum = static_cast<double>(base_coord) + static_cast<double>(offset);
    constexpr double kMaxF32 = static_cast<double>(std::numeric_limits<float>::max());
    if (!std::isfinite(sum) || sum > kMaxF32 || sum < -kMaxF32) return false;
    const float f = static_cast<float>(sum);
    if (!std::isfinite(f)) return false;
    *out_coord = f;
    return true;
}

int32_t Phase5Services::world_coord_to_grid_clamped(float world_coord) noexcept {
    if (!std::isfinite(world_coord)) return 0;
    const double scaled =
        static_cast<double>(world_coord) / static_cast<double>(kGridToWorldP5);
    constexpr double kMinI32 = static_cast<double>(std::numeric_limits<int32_t>::min());
    constexpr double kMaxI32 = static_cast<double>(std::numeric_limits<int32_t>::max());
    if (scaled <= kMinI32) return std::numeric_limits<int32_t>::min();
    if (scaled >= kMaxI32) return std::numeric_limits<int32_t>::max();
    return static_cast<int32_t>(std::llround(scaled));
}

bool Phase5Services::scale_bounds_finite(
    const float base_bounds[3],
    float       scale,
    float       out_bounds[3]) noexcept {
    if (!base_bounds || !out_bounds || !std::isfinite(scale)) return false;
    float b[3];
    for (size_t i = 0u; i < 3u; ++i) {
        if (!std::isfinite(base_bounds[i])) return false;
        b[i] = base_bounds[i] * scale;
        if (!std::isfinite(b[i])) return false;
    }
    std::memcpy(out_bounds, b, sizeof(b));
    return true;
}

bool Phase5Services::safe_decrement_res_refcount_for_tests(int32_t* refcount) noexcept {
    return try_safe_decrement_res_refcount(refcount);
}

nm_effect_handle_t Phase5Services::alloc_fx_handle(
    uint64_t     entity_ptr,
    uint32_t     entity_id,
    const float* base_bounds) {
    if (entity_ptr == 0u || entity_id == 0u) return 0u;
    const bool valid_bounds =
        base_bounds != nullptr &&
        std::isfinite(base_bounds[0]) &&
        std::isfinite(base_bounds[1]) &&
        std::isfinite(base_bounds[2]);
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    try {
        if (live_fx_slots_.empty()) {
            live_fx_slots_.emplace_back(); // reserve slot 0
        }
        for (size_t i = 1; i < live_fx_slots_.size(); ++i) {
            if (!live_fx_slots_[i].active) {
                auto& s = live_fx_slots_[i];
                s.active = true;
                s.entity_ptr = entity_ptr;
                s.entity_id = entity_id;
                if (valid_bounds) {
                    std::memcpy(s.base_bounds, base_bounds, sizeof(s.base_bounds));
                    s.has_base_bounds = true;
                } else {
                    std::memset(s.base_bounds, 0, sizeof(s.base_bounds));
                    s.has_base_bounds = false;
                }
                active_fx_handle_count_.fetch_add(1u, std::memory_order_release);
                return make_fx_handle(static_cast<uint32_t>(i), s.generation);
            }
        }
        const uint32_t idx = static_cast<uint32_t>(live_fx_slots_.size());
        EffectHandleSlot s{};
        s.generation = 1u;
        s.entity_ptr = entity_ptr;
        s.entity_id = entity_id;
        if (valid_bounds) {
            std::memcpy(s.base_bounds, base_bounds, sizeof(s.base_bounds));
            s.has_base_bounds = true;
        }
        s.active = true;
        live_fx_slots_.push_back(s);
        active_fx_handle_count_.fetch_add(1u, std::memory_order_release);
        return make_fx_handle(idx, s.generation);
    } catch (const std::bad_alloc&) {
        return 0u;
    }
}

bool Phase5Services::lookup_fx_handle(
    nm_effect_handle_t handle,
    uint64_t*          out_entity_ptr,
    uint32_t*          out_entity_id,
    float*             out_base_bounds,
    bool*              out_has_base_bounds) const {
    if (handle == 0u) return false;
    const uint32_t idx = static_cast<uint32_t>(handle & 0xFFFFFFFFull);
    const uint32_t gen = static_cast<uint32_t>((handle >> 32) & 0xFFFFFFFFull);
    if (idx == 0u) return false;
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    if (idx >= live_fx_slots_.size()) return false;
    const auto& s = live_fx_slots_[idx];
    if (!s.active || s.generation != gen) return false;
    if (out_entity_ptr) *out_entity_ptr = s.entity_ptr;
    if (out_entity_id) *out_entity_id = s.entity_id;
    if (out_base_bounds && s.has_base_bounds) {
        std::memcpy(out_base_bounds, s.base_bounds, sizeof(s.base_bounds));
    }
    if (out_has_base_bounds) *out_has_base_bounds = s.has_base_bounds;
    return true;
}

void Phase5Services::store_fx_base_bounds(nm_effect_handle_t handle, const float bounds[3]) {
    if (handle == 0u || !bounds ||
        !std::isfinite(bounds[0]) || !std::isfinite(bounds[1]) || !std::isfinite(bounds[2])) {
        return;
    }
    const uint32_t idx = static_cast<uint32_t>(handle & 0xFFFFFFFFull);
    const uint32_t gen = static_cast<uint32_t>((handle >> 32) & 0xFFFFFFFFull);
    if (idx == 0u) return;
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    if (idx >= live_fx_slots_.size()) return;
    auto& s = live_fx_slots_[idx];
    if (!s.active || s.generation != gen || s.has_base_bounds) return;
    std::memcpy(s.base_bounds, bounds, sizeof(s.base_bounds));
    s.has_base_bounds = true;
}

bool Phase5Services::release_fx_handle(
    nm_effect_handle_t handle,
    uint64_t*          out_entity_ptr,
    uint32_t*          out_entity_id) {
    if (handle == 0u) return false;
    const uint32_t idx = static_cast<uint32_t>(handle & 0xFFFFFFFFull);
    const uint32_t gen = static_cast<uint32_t>((handle >> 32) & 0xFFFFFFFFull);
    if (idx == 0u) return false;
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    if (idx >= live_fx_slots_.size()) return false;
    auto& s = live_fx_slots_[idx];
    if (!s.active || s.generation != gen) return false;
    if (out_entity_ptr) *out_entity_ptr = s.entity_ptr;
    if (out_entity_id) *out_entity_id = s.entity_id;
    s.active = false;
    s.entity_ptr = 0u;
    s.entity_id = 0u;
    std::memset(s.base_bounds, 0, sizeof(s.base_bounds));
    s.has_base_bounds = false;
    s.generation = (s.generation == 0xFFFFFFFFu) ? 1u : (s.generation + 1u);
    active_fx_handle_count_.fetch_sub(1u, std::memory_order_release);
    return true;
}

void Phase5Services::invalidate_effect_handles_for_entity(uint64_t entity_ptr) {
    if (entity_ptr == 0u) return;
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    for (size_t i = 1u; i < live_fx_slots_.size(); ++i) {
        auto& s = live_fx_slots_[i];
        if (s.active && s.entity_ptr == entity_ptr) {
            s.active = false;
            s.entity_ptr = 0u;
            s.entity_id = 0u;
            std::memset(s.base_bounds, 0, sizeof(s.base_bounds));
            s.has_base_bounds = false;
            s.generation = (s.generation == 0xFFFFFFFFu) ? 1u : (s.generation + 1u);
            active_fx_handle_count_.fetch_sub(1u, std::memory_order_release);
        }
    }
}

void Phase5Services::invalidate_all_effect_handles_no_destroy() {
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    for (size_t i = 1u; i < live_fx_slots_.size(); ++i) {
        auto& s = live_fx_slots_[i];
        if (s.active) {
            s.active = false;
            s.entity_ptr = 0u;
            s.entity_id = 0u;
            std::memset(s.base_bounds, 0, sizeof(s.base_bounds));
            s.has_base_bounds = false;
            s.generation = (s.generation == 0xFFFFFFFFu) ? 1u : (s.generation + 1u);
        }
    }
    active_fx_handle_count_.store(0u, std::memory_order_release);
}

nm_effect_handle_t Phase5Services::register_effect_handle_for_tests(
    uint64_t     entity_ptr,
    uint32_t     entity_id,
    const float* base_bounds) {
    return alloc_fx_handle(entity_ptr, entity_id, base_bounds);
}

bool Phase5Services::lookup_effect_handle_for_tests(
    nm_effect_handle_t handle,
    uint64_t*          out_entity_ptr,
    uint32_t*          out_entity_id,
    bool*              out_has_base_bounds) const {
    return lookup_fx_handle(handle, out_entity_ptr, out_entity_id, nullptr, out_has_base_bounds);
}

void Phase5Services::store_effect_base_bounds_for_tests(
    nm_effect_handle_t handle,
    const float        bounds[3]) {
    store_fx_base_bounds(handle, bounds);
}

size_t Phase5Services::active_effect_handle_count_for_tests() const {
    return active_fx_handle_count_.load(std::memory_order_acquire);
}

bool Phase5Services::has_active_effect_handles() const noexcept {
    return active_fx_handle_count_.load(std::memory_order_acquire) != 0u;
}

bool Phase5Services::track_preloaded_effect_handle_for_tests(uint64_t handle_ptr) {
    if (handle_ptr == 0u) return false;
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    for (uint64_t existing : preloaded_effect_handles_) {
        if (existing == handle_ptr) return false;
    }
    if (preloaded_effect_handles_.size() >= kMaxPreloadedEffectHandles) return false;
    preloaded_effect_handles_.push_back(handle_ptr);
    return true;
}

size_t Phase5Services::preloaded_effect_handle_count_for_tests() const {
    std::lock_guard<std::mutex> lock(live_fx_mutex_);
    return preloaded_effect_handles_.size();
}

void Phase5Services::clear_effect_handles() noexcept {
    constexpr size_t kDestroyBatchCap = 64u;
    std::vector<uint64_t> to_release_res;
    bool swapped_preloaded = false;
    size_t scan_index = 1u;

    for (;;) {
        EffectEntityRef batch[kDestroyBatchCap];
        size_t batch_count = 0u;
        bool done = false;
        {
            std::lock_guard<std::mutex> lock(live_fx_mutex_);
            if (!swapped_preloaded) {
                to_release_res.swap(preloaded_effect_handles_);
                swapped_preloaded = true;
            }
            const size_t slot_count = live_fx_slots_.size();
            while (scan_index < slot_count) {
                auto& s = live_fx_slots_[scan_index++];
                if (!s.active) continue;
                const uint64_t ent_ptr = s.entity_ptr;
                const uint32_t ent_id = s.entity_id;
                s.active = false;
                s.entity_ptr = 0u;
                s.entity_id = 0u;
                std::memset(s.base_bounds, 0, sizeof(s.base_bounds));
                s.has_base_bounds = false;
                s.generation = (s.generation == 0xFFFFFFFFu) ? 1u : (s.generation + 1u);
                active_fx_handle_count_.fetch_sub(1u, std::memory_order_release);
                if (ent_ptr != 0u && ent_id != 0u) {
                    batch[batch_count++] = EffectEntityRef{ent_ptr, ent_id};
                    if (batch_count == kDestroyBatchCap) {
                        break;
                    }
                }
            }
            done = (scan_index >= slot_count);
        }

#if defined(_WIN32)
        if (batch_count > 0u && build_id_ == NM_BUILD_3_29_3D_328228 && image_base_ != 0u) {
            struct DestroyOneCtx {
                nm_build_id_t bid;
                uint64_t      base;
                uint64_t      ent_ptr;
                uint32_t      ent_id;
            };
            auto destroy_one_fn = [](void* raw) -> int64_t {
                auto* c = static_cast<DestroyOneCtx*>(raw);
                destroy_effect_entity_unguarded(c->bid, c->base, c->ent_ptr, c->ent_id);
                return 0;
            };
            for (size_t i = 0u; i < batch_count; ++i) {
                DestroyOneCtx ctx{build_id_, image_base_, batch[i].entity_ptr, batch[i].entity_id};
                int64_t rc = 0;
                nm_exception_info_t ex{};
                (void)invoke_guarded(destroy_one_fn, &ctx, &rc, &ex);
            }
        }
#else
        (void)batch;
        (void)batch_count;
#endif

        if (done) {
            break;
        }
    }

#if defined(_WIN32)
    if (!to_release_res.empty() && build_id_ == NM_BUILD_3_29_3D_328228 && image_base_ != 0u) {
        auto release_one_fn = [](void* raw) -> int64_t {
            release_res_handle_ref(*static_cast<const uint64_t*>(raw));
            return 0;
        };
        for (uint64_t rh : to_release_res) {
            int64_t rc = 0;
            nm_exception_info_t ex{};
            (void)invoke_guarded(release_one_fn, &rh, &rc, &ex);
        }
    }
#else
    (void)to_release_res;
#endif
}

nm_status_t Phase5Services::world_play_effect_ex(
    const char*                  effect_path_utf8,
    const nm_effect_placement_t* placement,
    nm_effect_handle_t*          out_handle) {
    if (!effect_path_utf8 || effect_path_utf8[0] == '\0' || !placement || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0u;
    if (placement->struct_size != 0u && placement->struct_size < sizeof(nm_effect_placement_t)) {
        return NM_ERR_INVALID_ARG;
    }
    if (placement->kind != NM_EFFECT_AT_ENTITY && placement->kind != NM_EFFECT_AT_WORLD_POINT) {
        return NM_ERR_INVALID_ARG;
    }
    if (!std::isfinite(placement->x) || !std::isfinite(placement->y) || !std::isfinite(placement->z) ||
        !std::isfinite(placement->rotation_rad) || !std::isfinite(placement->scale)) {
        return NM_ERR_INVALID_ARG;
    }

    const std::string normalized = normalize_effect_path(effect_path_utf8);
    if (normalized.empty()) return NM_ERR_INVALID_ARG;
    if (!is_effect_asset_path(normalized)) {
        return NM_ERR_INVALID_ARG;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_3_29_3D_328228 || image_base_ == 0u) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    const std::wstring eff_w = utf8_to_wide_p5(normalized.c_str());
    if (eff_w.empty()) return NM_ERR_INVALID_ARG;
    const bool in_overlay = (nm_has_file_overlay(normalized.c_str(), nullptr) == NM_OK);

    // Optional bone world-position lookup when attaching to an entity bone.
    float target_wx = placement->x;
    float target_wy = placement->y;
    float target_wz = placement->z;
    bool  use_world_point = (placement->kind == NM_EFFECT_AT_WORLD_POINT);
    if (!use_world_point && placement->bone_name_utf8 && placement->bone_name_utf8[0] != '\0') {
        float bx = 0.0f, by = 0.0f, bz = 0.0f;
        const nm_status_t bst = world_get_bone_world_position(
            placement->entity_id, placement->bone_name_utf8, &bx, &by, &bz);
        if (bst != NM_OK) {
            return bst;
        }
        if (!std::isfinite(bx) || !std::isfinite(by) || !std::isfinite(bz)) {
            return NM_ERR_NOT_FOUND;
        }
        if (!add_world_offset_finite(bx, placement->x, &target_wx) ||
            !add_world_offset_finite(by, placement->y, &target_wy) ||
            !add_world_offset_finite(bz, placement->z, &target_wz)) {
            return NM_ERR_INVALID_ARG;
        }
        use_world_point = true;
    }

    const float eff_scale = (placement->scale > 0.0f) ? placement->scale : 1.0f;

    struct EffectTaskRaw { uint64_t vtable; uint8_t payload[0xA0]; };
    struct MsvcWStringRaw {
        union { wchar_t buf[8]; wchar_t* ptr; };
        uint64_t size;
        uint64_t cap;
    };
    struct GealValRaw { uint8_t data[0x20]; int8_t tag; uint8_t pad[7]; };
    struct GealValVecRaw {
        GealValRaw* begin;
        GealValRaw* end;
        GealValRaw* cap;
        GealValRaw  inline0;
    };

    struct PlayExCtx {
        nm_build_id_t         bid;
        uint64_t              base;
        bool                  use_world_point;
        uint32_t              req_entity_id;
        float                 wx, wy, wz;
        float                 rot;
        float                 scale;
        const wchar_t*        eff_ptr;
        uint64_t              eff_len;
        bool                  in_overlay;
        void**                vtbl = nullptr;
        uint64_t              fn_vec_dtor = 0u;
        bool                  task_ready = false;
        bool                  exec_ran = false;
        alignas(16) EffectTaskRaw task{};
        alignas(16) GealValRaw    target_val{};
        alignas(16) GealValVecRaw out_vec{};
        uint64_t              spawned_ptr = 0u;
        uint32_t              spawned_id = 0u;
        float                 base_bounds[3] = {0.0f, 0.0f, 0.0f};
        bool                  has_base_bounds = false;
        nm_status_t           status = NM_ERR_GAME_EXCEPTION;
    } ctx{};
    ctx.bid = build_id_;
    ctx.base = image_base_;
    ctx.use_world_point = use_world_point;
    ctx.req_entity_id = placement->entity_id;
    ctx.wx = target_wx;
    ctx.wy = target_wy;
    ctx.wz = target_wz;
    ctx.rot = placement->rotation_rad;
    ctx.scale = eff_scale;
    ctx.eff_ptr = eff_w.c_str();
    ctx.eff_len = static_cast<uint64_t>(eff_w.size());
    ctx.in_overlay = in_overlay;
    std::memset(&ctx.task, 0, sizeof(ctx.task));
    std::memset(&ctx.target_val, 0, sizeof(ctx.target_val));
    std::memset(&ctx.out_vec, 0, sizeof(ctx.out_vec));
    ctx.out_vec.begin = &ctx.out_vec.inline0;
    ctx.out_vec.end   = &ctx.out_vec.inline0;
    ctx.out_vec.cap   = &ctx.out_vec.inline0 + 1;
    ctx.out_vec.inline0.tag = -1;

    auto prep_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        void* world = resolve_client_world_unguarded(c->bid, c->base);
        if (!world) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }

        const uint64_t vt_addr      = sym_addr_p5(c->bid, c->base, "world.effect_task_vtable");
        const uint64_t fn_assign    = sym_addr_p5(c->bid, c->base, "runtime.wstring_assign");
        const uint64_t fn_vec_dtor  = sym_addr_p5(c->bid, c->base, "geal.value_vec_dtor");
        const uint64_t fn_fs_holder = sym_addr_p5(c->bid, c->base, "files.filesystem_holder_get");
        const uint64_t fn_fs_exists = sym_addr_p5(c->bid, c->base, "files.exists_query");
        if (vt_addr == 0u || fn_assign == 0u) {
            c->status = NM_ERR_SYMBOL_NOT_FOUND;
            return -3;
        }

        if (!c->in_overlay) {
            if (fn_fs_holder == 0u || fn_fs_exists == 0u) {
                c->status = NM_ERR_SYMBOL_NOT_FOUND;
                return -3;
            }
            using HolderGetFn = void*(NM_CALL*)();
            void* holder = reinterpret_cast<HolderGetFn>(static_cast<uintptr_t>(fn_fs_holder))();
            void* fs = nullptr;
            if (!holder || !read_mem_p5(holder, 0x08u, fs) || !fs) {
                c->status = NM_ERR_NOT_INITIALIZED;
                return -1;
            }
            WStringViewP5 wsv{c->eff_ptr, c->eff_len};
            using FsExistsFn = uint8_t(NM_CALL*)(void*, const WStringViewP5*);
            if (reinterpret_cast<FsExistsFn>(static_cast<uintptr_t>(fn_fs_exists))(fs, &wsv) == 0u) {
                c->status = NM_ERR_NOT_FOUND;
                return -2;
            }
        }

        auto** vtbl = reinterpret_cast<void**>(static_cast<uintptr_t>(vt_addr));
        if (!ptr_readable_p5(vtbl, 5 * sizeof(void*)) || !vtbl[2] || !vtbl[4]) {
            c->status = NM_ERR_SYMBOL_NOT_FOUND;
            return -3;
        }

        void* target_ent =
            resolve_entity_unguarded(c->bid, world, c->use_world_point ? 0u : c->req_entity_id);
        if (!target_ent) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }

        void* effect_ot = acquire_effect_ot_handle_unguarded(c->bid, c->base, /*permanent=*/true);
        if (!effect_ot) {
            c->status = NM_ERR_NOT_FOUND;
            return -4;
        }

        c->vtbl = vtbl;
        c->fn_vec_dtor = fn_vec_dtor;
        c->task.vtable = vt_addr;
        init_effect_task_payload_defaults(c->task.payload, c->scale, c->rot);
        std::memcpy(c->task.payload + 0x60u, &effect_ot, sizeof(effect_ot));

        if (c->use_world_point) {
            const int32_t mode = 3;
            const int32_t gx = world_coord_to_grid_clamped(c->wx);
            const int32_t gy = world_coord_to_grid_clamped(c->wy);
            std::memcpy(c->task.payload + 0x00u, &mode, sizeof(mode));
            std::memcpy(c->task.payload + 0x0Cu, &gx, sizeof(gx));
            std::memcpy(c->task.payload + 0x10u, &gy, sizeof(gy));
        }

        auto* path_ws = reinterpret_cast<MsvcWStringRaw*>(c->task.payload + 0x40u);
        path_ws->cap = 7u;
        // Mark ready before fn_assign so vtbl[4] always releases effect_ot on fault.
        c->task_ready = true;
        using WAssignFn = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        reinterpret_cast<WAssignFn>(static_cast<uintptr_t>(fn_assign))(
            path_ws, c->eff_ptr, c->eff_len);

        std::memcpy(c->target_val.data, &target_ent, sizeof(target_ent));
        c->target_val.tag = 1;
        c->status = NM_OK;
        return 0;
    };

    auto exec_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        c->exec_ran = true;
        using ExecTaskFn = void*(NM_CALL*)(void*, void*, void*);
        reinterpret_cast<ExecTaskFn>(c->vtbl[2])(&c->task, &c->out_vec, &c->target_val);

        void* spawned = nullptr;
        if (c->out_vec.begin && c->out_vec.end > c->out_vec.begin && c->out_vec.begin[0].tag == 1) {
            std::memcpy(&spawned, c->out_vec.begin[0].data, sizeof(spawned));
            if (spawned && ptr_readable_p5(spawned, 0xA0u)) {
                c->spawned_ptr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(spawned));
                (void)read_mem_p5(
                    spawned, off_or_p5(c->bid, "world.entity.id", 0x88u), c->spawned_id);
            }
        }
        return 0;
    };

    auto post_xform_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        auto* spawned = reinterpret_cast<void*>(static_cast<uintptr_t>(c->spawned_ptr));
        void* pos = nullptr;
        (void)read_mem_p5(spawned, off_or_p5(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) {
            pos = call_get_component_p5_unguarded(
                c->bid, c->base, "components.get_positioned", spawned);
        }
        if (pos && ptr_readable_p5(pos, 0x2C0u)) {
            if (c->use_world_point) {
                const uint64_t fn_set_pos =
                    sym_addr_p5(c->bid, c->base, "world.positioned_set_world_xy");
                if (fn_set_pos != 0u) {
                    const int32_t gxy[2] = {
                        world_coord_to_grid_clamped(c->wx),
                        world_coord_to_grid_clamped(c->wy),
                    };
                    const float wxy[2] = {c->wx, c->wy};
                    using SetPosFn = void(NM_CALL*)(void*, const int32_t*, const float*);
                    reinterpret_cast<SetPosFn>(static_cast<uintptr_t>(fn_set_pos))(pos, gxy, wxy);
                }
                const size_t wz_off = off_or_p5(c->bid, "components.positioned.world_z", 0x2B4u);
                if (ptr_writable(static_cast<uint8_t*>(pos) + wz_off, sizeof(float))) {
                    std::memcpy(static_cast<uint8_t*>(pos) + wz_off, &c->wz, sizeof(float));
                }
            }
            if (c->rot != 0.0f) {
                const uint64_t fn_set_rot =
                    sym_addr_p5(c->bid, c->base, "world.positioned_set_rotation");
                if (fn_set_rot != 0u) {
                    using SetRotFn = void(NM_CALL*)(void*, float);
                    reinterpret_cast<SetRotFn>(static_cast<uintptr_t>(fn_set_rot))(pos, c->rot);
                }
            }
            void* render =
                call_get_component_p5_unguarded(c->bid, c->base, "components.get_render", spawned);
            const size_t bounds_off = off_or_p5(c->bid, "components.render.bounds", 0x12Cu);
            if (render &&
                ptr_readable_p5(static_cast<uint8_t*>(render) + bounds_off, 3u * sizeof(float))) {
                float candidate[3];
                std::memcpy(
                    candidate,
                    static_cast<uint8_t*>(render) + bounds_off,
                    sizeof(candidate));
                if (std::isfinite(candidate[0]) &&
                    std::isfinite(candidate[1]) &&
                    std::isfinite(candidate[2])) {
                    std::memcpy(c->base_bounds, candidate, sizeof(c->base_bounds));
                    c->has_base_bounds = true;
                    if (c->scale != 1.0f &&
                        ptr_writable(
                            static_cast<uint8_t*>(render) + bounds_off, sizeof(c->base_bounds))) {
                        float b[3];
                        if (Phase5Services::scale_bounds_finite(c->base_bounds, c->scale, b)) {
                            std::memcpy(static_cast<uint8_t*>(render) + bounds_off, b, sizeof(b));
                        }
                    }
                }
            }
        }
        return 0;
    };

    auto cleanup_vec_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        using VecDtorFn = void(NM_CALL*)(void*);
        reinterpret_cast<VecDtorFn>(static_cast<uintptr_t>(c->fn_vec_dtor))(&c->out_vec);
        return 0;
    };

    auto cleanup_task_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        using DtorTaskFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<DtorTaskFn>(c->vtbl[4])(&c->task, 0u);
        return 0;
    };

    auto cleanup_orphan_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PlayExCtx*>(raw);
        if (c->spawned_id != 0u) {
            destroy_effect_entity_unguarded(c->bid, c->base, c->spawned_ptr, c->spawned_id);
        } else {
            destroy_effect_entity_raw_unguarded(c->bid, c->base, c->spawned_ptr);
        }
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    nm_status_t st = invoke_guarded(prep_fn, &ctx, &rc, &ex);
    if (st == NM_OK) {
        st = ctx.status;
    }
    if (st == NM_OK) {
        st = invoke_guarded(exec_fn, &ctx, &rc, &ex);
    }
    if (st == NM_OK && ctx.spawned_ptr != 0u && ctx.spawned_id != 0u) {
        st = invoke_guarded(post_xform_fn, &ctx, &rc, &ex);
    }
    if (ctx.exec_ran && ctx.fn_vec_dtor != 0u) {
        (void)invoke_guarded(cleanup_vec_fn, &ctx, &rc, &ex);
    }
    if (ctx.task_ready && ctx.vtbl && ctx.vtbl[4]) {
        (void)invoke_guarded(cleanup_task_fn, &ctx, &rc, &ex);
    }

    if (st != NM_OK || ctx.spawned_ptr == 0u || ctx.spawned_id == 0u) {
        if (ctx.spawned_ptr != 0u) {
            (void)invoke_guarded(cleanup_orphan_fn, &ctx, &rc, &ex);
        }
        return (st != NM_OK) ? st : NM_ERR_NOT_FOUND;
    }

    const nm_effect_handle_t h = alloc_fx_handle(
        ctx.spawned_ptr, ctx.spawned_id, ctx.has_base_bounds ? ctx.base_bounds : nullptr);
    if (h == 0u) {
        (void)invoke_guarded(cleanup_orphan_fn, &ctx, &rc, &ex);
        return NM_ERR_ALLOC_FAILED;
    }
    *out_handle = h;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase5Services::world_effect_set_transform(
    nm_effect_handle_t handle,
    float              x,
    float              y,
    float              z,
    float              rotation_rad,
    float              scale) {
    if (handle == 0u || !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) ||
        !std::isfinite(rotation_rad) || !std::isfinite(scale)) {
        return NM_ERR_INVALID_ARG;
    }
    uint64_t entity_ptr = 0u;
    uint32_t entity_id = 0u;
    float base_bounds[3]{0.0f, 0.0f, 0.0f};
    bool has_base_bounds = false;
    if (!lookup_fx_handle(handle, &entity_ptr, &entity_id, base_bounds, &has_base_bounds)) {
        return NM_ERR_NOT_FOUND;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_3_29_3D_328228 || image_base_ == 0u) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    const float eff_scale = (scale > 0.0f) ? scale : 1.0f;
    if (has_base_bounds) {
        float scaled_check[3];
        if (!scale_bounds_finite(base_bounds, eff_scale, scaled_check)) {
            return NM_ERR_INVALID_ARG;
        }
    }
    struct TransformCtx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      ent_ptr;
        uint32_t      ent_id;
        float         x, y, z, rot, scale;
        float         base_bounds[3];
        bool          has_base_bounds;
        bool          captured_base_bounds;
        nm_status_t   status = NM_ERR_NOT_FOUND;
    } ctx{
        build_id_, image_base_, entity_ptr, entity_id, x, y, z, rotation_rad, eff_scale,
        {base_bounds[0], base_bounds[1], base_bounds[2]}, has_base_bounds, false, NM_ERR_NOT_FOUND,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<TransformCtx*>(raw);
        if (!is_live_effect_entity_unguarded(c->bid, c->base, c->ent_ptr, c->ent_id)) {
            return -1;
        }
        const uint64_t fn_set_pos = sym_addr_p5(c->bid, c->base, "world.positioned_set_world_xy");
        const uint64_t fn_set_rot = sym_addr_p5(c->bid, c->base, "world.positioned_set_rotation");
        if (fn_set_pos == 0u || fn_set_rot == 0u) {
            c->status = NM_ERR_SYMBOL_NOT_FOUND;
            return -3;
        }
        auto* ent = reinterpret_cast<void*>(static_cast<uintptr_t>(c->ent_ptr));
        if (!ptr_readable_p5(ent, 0xA0u)) return -1;
        void* pos = nullptr;
        (void)read_mem_p5(ent, off_or_p5(c->bid, "world.entity.positioned", 0x98u), pos);
        if (!pos) {
            pos = call_get_component_p5_unguarded(c->bid, c->base, "components.get_positioned", ent);
        }
        if (!pos || !ptr_readable_p5(pos, 0x2C0u)) return -2;

        // Validate Render+0x12C base_bounds and scaled bounds BEFORE mutating any transform state.
        void* render = call_get_component_p5_unguarded(c->bid, c->base, "components.get_render", ent);
        const size_t bounds_off = off_or_p5(c->bid, "components.render.bounds", 0x12Cu);
        float scaled_bounds[3]{0.0f, 0.0f, 0.0f};
        bool write_scaled_bounds = false;
        if (render && ptr_readable_p5(static_cast<uint8_t*>(render) + bounds_off, 3u * sizeof(float))) {
            if (!c->has_base_bounds) {
                float candidate[3];
                std::memcpy(
                    candidate,
                    static_cast<uint8_t*>(render) + bounds_off,
                    sizeof(candidate));
                if (std::isfinite(candidate[0]) &&
                    std::isfinite(candidate[1]) &&
                    std::isfinite(candidate[2])) {
                    std::memcpy(c->base_bounds, candidate, sizeof(c->base_bounds));
                    c->has_base_bounds = true;
                    c->captured_base_bounds = true;
                }
            }
            if (c->has_base_bounds &&
                ptr_writable(static_cast<uint8_t*>(render) + bounds_off, sizeof(c->base_bounds))) {
                if (!Phase5Services::scale_bounds_finite(c->base_bounds, c->scale, scaled_bounds)) {
                    c->captured_base_bounds = false;
                    c->status = NM_ERR_INVALID_ARG;
                    return 0;
                }
                write_scaled_bounds = true;
            }
        }

        const int32_t gxy[2] = {
            world_coord_to_grid_clamped(c->x),
            world_coord_to_grid_clamped(c->y),
        };
        const float wxy[2] = {c->x, c->y};
        using SetPosFn = void(NM_CALL*)(void*, const int32_t*, const float*);
        using SetRotFn = void(NM_CALL*)(void*, float);
        reinterpret_cast<SetPosFn>(static_cast<uintptr_t>(fn_set_pos))(pos, gxy, wxy);
        const size_t wz_off = off_or_p5(c->bid, "components.positioned.world_z", 0x2B4u);
        if (ptr_writable(static_cast<uint8_t*>(pos) + wz_off, sizeof(float))) {
            std::memcpy(static_cast<uint8_t*>(pos) + wz_off, &c->z, sizeof(float));
        }
        uint8_t scale_flags = 0u;
        if (read_mem_p5(pos, kOffPositionedScaleFlags, scale_flags) &&
            (scale_flags & 0x04u) == 0u &&
            ptr_writable(static_cast<uint8_t*>(pos) + kOffPositionedScale, sizeof(float))) {
            std::memcpy(static_cast<uint8_t*>(pos) + kOffPositionedScale, &c->scale, sizeof(float));
        }
        reinterpret_cast<SetRotFn>(static_cast<uintptr_t>(fn_set_rot))(pos, c->rot);

        if (write_scaled_bounds) {
            std::memcpy(static_cast<uint8_t*>(render) + bounds_off, scaled_bounds, sizeof(scaled_bounds));
        }
        c->status = NM_OK;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st == NM_OK && rc == -1) {
        (void)release_fx_handle(handle, nullptr, nullptr);
        return NM_ERR_NOT_FOUND;
    }
    if (st == NM_OK && ctx.status == NM_OK && ctx.captured_base_bounds) {
        store_fx_base_bounds(handle, ctx.base_bounds);
    }
    return (st == NM_OK) ? ctx.status : st;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase5Services::world_effect_set_param(
    nm_effect_handle_t handle,
    const char*        name_utf8,
    float              x,
    float              y,
    float              z,
    float              w) {
    if (handle == 0u || !name_utf8 || name_utf8[0] == '\0' ||
        !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) || !std::isfinite(w)) {
        return NM_ERR_INVALID_ARG;
    }
    if (!lookup_fx_handle(handle, nullptr, nullptr)) {
        return NM_ERR_NOT_FOUND;
    }
    // Live .fxgraph custom_parameter material CB pointer chain requires a runtime probe.
    // Fail cleanly with NM_ERR_NOT_SUPPORTED_ON_PLATFORM so callers detect unavailability.
    logger_logf(
        "DEBUG",
        "[FX] SetParameter('%s', %.3f, %.3f, %.3f, %.3f) deferred: CB chain pending probe",
        name_utf8, x, y, z, w);
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
}

nm_status_t Phase5Services::world_effect_stop(
    nm_effect_handle_t handle,
    uint8_t            let_particles_finish) {
    if (handle == 0u) return NM_ERR_INVALID_ARG;
    uint64_t entity_ptr = 0u;
    uint32_t entity_id = 0u;
    if (!release_fx_handle(handle, &entity_ptr, &entity_id)) {
        return NM_ERR_NOT_FOUND;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_3_29_3D_328228 || image_base_ == 0u) {
        return NM_OK; // Handle cleanly untracked on non-3.29.3d / synthetic builds
    }
    if (let_particles_finish != 0u) {
        // Soft-stop emitter drain flag needs a runtime probe;
        // untrack the handle safely so it does not double-destroy on cleanup.
        logger_logf(
            "DEBUG",
            "[FX] Stop(handle=0x%llx, letParticlesFinish=1): untracked (soft-drain pending)",
            static_cast<unsigned long long>(handle));
        return NM_OK;
    }
    struct StopCtx {
        nm_build_id_t bid;
        uint64_t      base;
        uint64_t      ent_ptr;
        uint32_t      ent_id;
    } ctx{build_id_, image_base_, entity_ptr, entity_id};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<StopCtx*>(raw);
        destroy_effect_entity_unguarded(c->bid, c->base, c->ent_ptr, c->ent_id);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, &rc, &ex);
#else
    (void)let_particles_finish;
    (void)entity_ptr;
    return NM_OK;
#endif
}

nm_status_t Phase5Services::world_preload_effect(const char* effect_path_utf8) {
    if (!effect_path_utf8 || effect_path_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
    const std::string normalized = normalize_effect_path(effect_path_utf8);
    if (normalized.empty() || !is_effect_asset_path(normalized)) {
        return NM_ERR_INVALID_ARG;
    }

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_3_29_3D_328228 || image_base_ == 0u) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    const std::wstring eff_w = utf8_to_wide_p5(normalized.c_str());
    if (eff_w.empty()) return NM_ERR_INVALID_ARG;
    const bool in_overlay = (nm_has_file_overlay(normalized.c_str(), nullptr) == NM_OK);

    struct PreloadCtx {
        nm_build_id_t  bid;
        uint64_t       base;
        const wchar_t* ptr;
        uint64_t       len;
        bool           in_overlay;
        uint64_t       res_handle = 0u;
    } ctx{
        build_id_, image_base_, eff_w.c_str(),
        static_cast<uint64_t>(eff_w.size()), in_overlay, 0u,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PreloadCtx*>(raw);
        if (!c->in_overlay) {
            const uint64_t fn_fs_holder = sym_addr_p5(c->bid, c->base, "files.filesystem_holder_get");
            const uint64_t fn_fs_exists = sym_addr_p5(c->bid, c->base, "files.exists_query");
            if (fn_fs_holder == 0u || fn_fs_exists == 0u) return -3;
            using HolderGetFn = void*(NM_CALL*)();
            void* holder = reinterpret_cast<HolderGetFn>(static_cast<uintptr_t>(fn_fs_holder))();
            void* fs = nullptr;
            if (!holder || !read_mem_p5(holder, 0x08u, fs) || !fs) return -1;
            WStringViewP5 wsv{c->ptr, c->len};
            using FsExistsFn = uint8_t(NM_CALL*)(void*, const WStringViewP5*);
            if (reinterpret_cast<FsExistsFn>(static_cast<uintptr_t>(fn_fs_exists))(fs, &wsv) == 0u) {
                return -2;
            }
        }
        const uint64_t fn_rm_inst = sym_addr_p5(c->bid, c->base, "world.resource_mgr_instance");
        const uint64_t fn_get_load =
            sym_addr_p5(c->bid, c->base, "world.effect_res_mgr_get_or_load");
        if (fn_rm_inst == 0u || fn_get_load == 0u) return -3;
        using GetMgrFn = void*(NM_CALL*)();
        using GetOrLoadFn = void*(NM_CALL*)(void*, WStringViewP5*, WStringViewP5*);
        void* mgr = reinterpret_cast<GetMgrFn>(static_cast<uintptr_t>(fn_rm_inst))();
        if (!mgr) return -1;
        WStringViewP5 path_view{c->ptr, c->len};
        WStringViewP5 key_out{c->ptr, c->len};
        void* h = reinterpret_cast<GetOrLoadFn>(static_cast<uintptr_t>(fn_get_load))(
            mgr, &key_out, &path_view);
        if (!h) return -2;
        c->res_handle = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(h));
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -3) return NM_ERR_SYMBOL_NOT_FOUND;
    if (rc == -1) return NM_ERR_NOT_INITIALIZED;
    if (rc == -2 || ctx.res_handle == 0u) return NM_ERR_NOT_FOUND;

    bool tracked = false;
    bool already_tracked = false;
    bool over_cap = false;
    bool alloc_failed = false;
    {
        std::lock_guard<std::mutex> lock(live_fx_mutex_);
        already_tracked = std::find(
            preloaded_effect_handles_.begin(),
            preloaded_effect_handles_.end(),
            ctx.res_handle) != preloaded_effect_handles_.end();
        if (!already_tracked) {
            if (preloaded_effect_handles_.size() < kMaxPreloadedEffectHandles) {
                try {
                    preloaded_effect_handles_.push_back(ctx.res_handle);
                    tracked = true;
                } catch (const std::bad_alloc&) {
                    alloc_failed = true;
                }
            } else {
                over_cap = true;
            }
        }
    }
    // EffectResMgr::GetOrLoad (3.29.3d 0xd264c0) increments ResourceHandle+0x3C at 0xd26682
    // (`lock inc dword ptr [rax+3Ch]`), returning a caller-owned reference. Release duplicate
    // or over-cap handles immediately and release tracked handles 1:1 in clear_effect_handles().
    if (!tracked) {
        auto release_dup_fn = [](void* raw) -> int64_t {
            release_res_handle_ref(*static_cast<const uint64_t*>(raw));
            return 0;
        };
        (void)invoke_guarded(release_dup_fn, &ctx.res_handle, &rc, &ex);
    }
    if (alloc_failed) return NM_ERR_ALLOC_FAILED;
    if (over_cap) {
        logger_logf("WARN", "[PHASE5] Preloaded effect handle pool full (%zu/%zu); releasing unpinned handle.",
                    kMaxPreloadedEffectHandles, kMaxPreloadedEffectHandles);
        return NM_ERR_QUEUE_FULL;
    }
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t Phase5Services::world_get_bone_world_position(
    uint32_t    entity_id,
    const char* bone_name_utf8,
    float*      out_x,
    float*      out_y,
    float*      out_z) const {
    if (!bone_name_utf8 || bone_name_utf8[0] == '\0' || !out_x || !out_y || !out_z) {
        return NM_ERR_INVALID_ARG;
    }
    *out_x = 0.0f;
    *out_y = 0.0f;
    *out_z = 0.0f;

#if defined(_WIN32)
    if (build_id_ != NM_BUILD_3_29_3D_328228 || image_base_ == 0u) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    const uint32_t bone_hash = hash_bone_name_murmur2(bone_name_utf8, std::strlen(bone_name_utf8));
    struct BoneCtx {
        nm_build_id_t bid;
        uint64_t      base;
        uint32_t      entity_id;
        uint32_t      bone_hash;
        float         x = 0.0f, y = 0.0f, z = 0.0f;
        nm_status_t   status = NM_ERR_NOT_FOUND;
    } ctx{build_id_, image_base_, entity_id, bone_hash, 0.0f, 0.0f, 0.0f, NM_ERR_NOT_FOUND};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<BoneCtx*>(raw);
        const uint64_t fn_get_anim = sym_addr_p5(c->bid, c->base, "components.get_animated");
        const uint64_t fn_get_ctrl =
            sym_addr_p5(c->bid, c->base, "components.get_client_animation_controller");
        const uint64_t fn_find_bone =
            sym_addr_p5(c->bid, c->base, "world.skeleton_find_bone_by_hash");
        const uint64_t fn_bone_cnt =
            sym_addr_p5(c->bid, c->base, "world.skeleton_get_bone_count");
        const uint64_t fn_bone_pos =
            sym_addr_p5(c->bid, c->base, "world.get_bone_world_position");
        if (fn_get_anim == 0u || fn_get_ctrl == 0u || fn_find_bone == 0u ||
            fn_bone_cnt == 0u || fn_bone_pos == 0u) {
            c->status = NM_ERR_SYMBOL_NOT_FOUND;
            return -5;
        }

        void* world = resolve_client_world_unguarded(c->bid, c->base);
        if (!world) { c->status = NM_ERR_NOT_INITIALIZED; return -1; }
        void* ent = resolve_entity_unguarded(c->bid, world, c->entity_id);
        if (!ent) { c->status = NM_ERR_NOT_FOUND; return -2; }

        using GetCompFn = void*(NM_CALL*)(void*);
        auto get_animated = reinterpret_cast<GetCompFn>(static_cast<uintptr_t>(fn_get_anim));
        auto get_client_anim = reinterpret_cast<GetCompFn>(static_cast<uintptr_t>(fn_get_ctrl));

        void* anim_ent = ent;
        void* animated = get_animated(ent);
        void* child_ent = nullptr;
        if (animated && read_mem_p5(animated, kOffAnimatedChildEntity, child_ent) && child_ent) {
            anim_ent = child_ent;
        }
        void* ctrl = get_client_anim(anim_ent);
        if (!ctrl && anim_ent != ent) {
            ctrl = get_client_anim(ent);
        }
        if (!ctrl || !ptr_readable_p5(ctrl, kOffClientAnimCtrlSkeleton + sizeof(void*))) {
            c->status = NM_ERR_NOT_FOUND;
            return -3;
        }
        void* skeleton = nullptr;
        if (!read_mem_p5(ctrl, kOffClientAnimCtrlSkeleton, skeleton) || !skeleton) {
            c->status = NM_ERR_NOT_FOUND;
            return -4;
        }

        using FindBoneFn = int32_t(NM_CALL*)(void*, uint32_t);
        using BoneCountFn = size_t(NM_CALL*)(void*);
        using BoneWorldPosFn = float*(NM_CALL*)(void*, float*, uint32_t);

        const int32_t bone_idx = reinterpret_cast<FindBoneFn>(
            static_cast<uintptr_t>(fn_find_bone))(skeleton, c->bone_hash);
        if (bone_idx < 0) {
            c->status = NM_ERR_NOT_FOUND;
            return -6;
        }
        const size_t bone_count =
            reinterpret_cast<BoneCountFn>(static_cast<uintptr_t>(fn_bone_cnt))(skeleton);
        if (static_cast<size_t>(bone_idx) >= bone_count) {
            c->status = NM_ERR_NOT_FOUND;
            return -7;
        }

        alignas(16) float out_vec[4]{0.0f, 0.0f, 0.0f, 0.0f};
        reinterpret_cast<BoneWorldPosFn>(static_cast<uintptr_t>(fn_bone_pos))(
            ctrl, out_vec, static_cast<uint32_t>(bone_idx));
        if (!std::isfinite(out_vec[0]) || !std::isfinite(out_vec[1]) || !std::isfinite(out_vec[2])) {
            c->status = NM_ERR_NOT_FOUND;
            return -8;
        }
        c->x = out_vec[0];
        c->y = out_vec[1];
        c->z = out_vec[2];
        c->status = NM_OK;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (ctx.status != NM_OK) return ctx.status;
    *out_x = ctx.x;
    *out_y = ctx.y;
    *out_z = ctx.z;
    return NM_OK;
#else
    (void)entity_id;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

} // namespace nativemods
