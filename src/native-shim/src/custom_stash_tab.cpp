#include "custom_stash_tab.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "live_engine_hooks.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

#if defined(_WIN32)
#  ifndef WIN32_LEAN_AND_MEAN
#    define WIN32_LEAN_AND_MEAN
#  endif
#  include <windows.h>
#endif

namespace nativemods {

namespace {

constexpr uint32_t kMaxCustomStashSlots = 576u; // Max cells in a 24x24 Quad tab.
constexpr uint32_t kControlVisibleFlag  = 0x800u;
constexpr uint8_t  kViewFlagFolder      = 0x02u;

struct TrackedCustomPage {
    void*              page_handle  = nullptr;
    void*              orig_grid    = nullptr;
    void*              backdrop     = nullptr;
    uint32_t           stash_kind   = 0;
    uint32_t           tab_index    = 0;
    uint32_t           inventory_id = 0;
    std::vector<void*> injected_grids;
};

std::atomic<nm_build_id_t>                   g_cs_build_id{NM_BUILD_UNKNOWN};
std::atomic<uint64_t>                        g_cs_image_base{0};
std::atomic<uint64_t>                        g_cs_epoch{0};
std::mutex                                   g_cs_op_mutex; // Serializes apply/clear/reset game calls.
std::mutex                                   g_cs_mutex;    // Leaf lock guarding g_cs_pages only.
std::unordered_map<void*, TrackedCustomPage> g_cs_pages;

#if defined(_WIN32)

// PoE runs frame.state_stack_pass_a as a job that migrates across worker threads;
// match LiveEngineHooks::in_pass_a_frame_tick() instead of pinning frame 1's TID.
bool is_on_game_thread() noexcept {
    return LiveEngineHooks::in_pass_a_frame_tick();
}

bool ptr_readable(const void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) return false;
    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(ptr, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    if (mbi.State != MEM_COMMIT) return false;
    const DWORD prot = mbi.Protect & 0xFFu;
    if (prot == PAGE_NOACCESS || prot == PAGE_GUARD) return false;
    const auto base = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
    const auto end  = base + static_cast<uintptr_t>(mbi.RegionSize);
    const auto addr = reinterpret_cast<uintptr_t>(ptr);
    return addr >= base && addr + len >= addr && addr + len <= end;
}

bool ptr_writable(void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) return false;
    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(ptr, &mbi, sizeof(mbi)) != sizeof(mbi)) return false;
    if (mbi.State != MEM_COMMIT) return false;
    const DWORD prot = mbi.Protect & 0xFFu;
    const bool writable =
        prot == PAGE_READWRITE ||
        prot == PAGE_WRITECOPY ||
        prot == PAGE_EXECUTE_READWRITE ||
        prot == PAGE_EXECUTE_WRITECOPY;
    if (!writable) return false;
    const auto base = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
    const auto end  = base + static_cast<uintptr_t>(mbi.RegionSize);
    const auto addr = reinterpret_cast<uintptr_t>(ptr);
    return addr >= base && addr + len >= addr && addr + len <= end;
}

template <typename T>
bool read_mem(const void* base, size_t off, T& out) noexcept {
    if (!base) return false;
    const auto* p = static_cast<const uint8_t*>(base) + off;
    if (!ptr_readable(p, sizeof(T))) return false;
    std::memcpy(&out, p, sizeof(T));
    return true;
}

template <typename T>
bool write_mem(void* base, size_t off, const T& value) noexcept {
    if (!base) return false;
    auto* p = static_cast<uint8_t*>(base) + off;
    if (!ptr_writable(p, sizeof(T))) return false;
    std::memcpy(p, &value, sizeof(T));
    return true;
}

uint64_t sym_addr(nm_build_id_t bid, uint64_t base, const char* name) noexcept {
    if (base == 0) return 0;
    const EmbeddedSymbol* sym = find_symbol(bid, name);
    return (sym && sym->rva != 0) ? (base + sym->rva) : 0;
}

size_t off_or(nm_build_id_t bid, const char* name, size_t fallback) noexcept {
    const EmbeddedOffset* off = find_offset(bid, name);
    return off ? off->offset : fallback;
}

bool utf8_to_wide_strict(const char* utf8, std::wstring& out) {
    out.clear();
    if (!utf8 || utf8[0] == '\0') return true;
    const int needed = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8, -1, nullptr, 0);
    if (needed <= 1) return false;
    out.assign(static_cast<size_t>(needed - 1), L'\0');
    const int written = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8, -1, out.data(), needed);
    if (written <= 1) {
        out.clear();
        return false;
    }
    return true;
}

struct StashLiveHandles {
    void* ingame_ui    = nullptr;
    void* stash_panel  = nullptr;
    void* stash_ctrl   = nullptr;
    void* tab_cont     = nullptr;
    void* view_manager = nullptr;
};

bool resolve_stash_handles(nm_build_id_t bid, uint64_t base, uint32_t mode, StashLiveHandles& out) noexcept {
    out = {};
    const uint64_t ss_global = sym_addr(bid, base, "frame.state_stack_global");
    if (ss_global == 0) return false;
    void* ss = nullptr;
    if (!read_mem(reinterpret_cast<const void*>(static_cast<uintptr_t>(ss_global)), 0, ss) || !ss) return false;
    void* igs = nullptr;
    if (!read_mem(ss, off_or(bid, "frame.state_stack.ingame_state", 0x88u), igs) || !igs) return false;
    if (!read_mem(igs, off_or(bid, "frame.ingame_state.ingame_ui", 0x978u), out.ingame_ui) || !out.ingame_ui) {
        return false;
    }

    const size_t panel_off = (mode == 0u)
                                 ? off_or(bid, "ui.ingame_ui.stash_panel", 0x630u)
                                 : off_or(bid, "ui.ingame_ui.guild_stash_panel", 0x638u);
    if (!read_mem(out.ingame_ui, panel_off, out.stash_panel) || !out.stash_panel) return false;
    if (!read_mem(out.stash_panel, off_or(bid, "ui.stash_panel.stash_control", 0x3A8u), out.stash_ctrl) ||
        !out.stash_ctrl) {
        return false;
    }
    if (!read_mem(out.stash_ctrl, off_or(bid, "ui.stash_control.tab_container", 0x3A8u), out.tab_cont) ||
        !out.tab_cont) {
        return false;
    }
    out.view_manager = static_cast<uint8_t*>(out.stash_ctrl) + off_or(bid, "ui.stash_control.view_manager", 0x3E8u);
    return true;
}

bool is_page_live(
    nm_build_id_t bid,
    uint64_t      base,
    void*         page_handle,
    uint32_t      stash_kind,
    uint32_t      tab_index,
    uint32_t      inventory_id) noexcept {
    if (!page_handle || stash_kind > 1u) return false;
    const uint64_t fn_find      = sym_addr(bid, base, "ui.stash_find_tab_view");
    const uint64_t vt_grid_page = sym_addr(bid, base, "ui.vtable_stash_grid_page");
    if (fn_find == 0 || vt_grid_page == 0) return false;

    StashLiveHandles sh{};
    if (!resolve_stash_handles(bid, base, stash_kind, sh) || !sh.view_manager) return false;

    // ui.stash_find_tab_view (0x140b08700) walks folder child_views (+0x160..+0x168) when
    // view_flags & 0x02, returning the matching child view directly.
    using FindTabViewFn = void*(NM_CALL*)(void*, uint16_t);
    void* view = reinterpret_cast<FindTabViewFn>(static_cast<uintptr_t>(fn_find))(
        sh.view_manager, static_cast<uint16_t>(tab_index));
    if (!view) return false;
    void* live_page = nullptr;
    if (!read_mem(view, off_or(bid, "ui.stash_tab_view.page_control", 0x58u), live_page) || live_page != page_handle) {
        return false;
    }
    uint64_t vt = 0;
    if (!read_mem(live_page, 0u, vt) || vt != vt_grid_page) return false;
    uint32_t live_inv_id = 0;
    if (!read_mem(live_page, off_or(bid, "ui.stash_page.inventory_id", 0x4A0u), live_inv_id)) return false;
    return live_inv_id == inventory_id;
}

bool read_inv_dims(nm_build_id_t bid, void* orig_grid, uint32_t& out_cols, uint32_t& out_rows) noexcept {
    out_cols = 0;
    out_rows = 0;
    void* inv_ptr = nullptr;
    if (!read_mem(orig_grid, off_or(bid, "items.inv_grid.inventory", 0x5C8u), inv_ptr) || !inv_ptr) {
        return false;
    }
    // Address library types items.inventory.cols/rows as signed int32_t.
    const size_t cols_off = off_or(bid, "items.inventory.cols", 0x150u);
    const size_t rows_off = off_or(bid, "items.inventory.rows", 0x154u);
    int32_t cols_i32 = 0;
    int32_t rows_i32 = 0;
    if (!read_mem(inv_ptr, cols_off, cols_i32) || !read_mem(inv_ptr, rows_off, rows_i32)) {
        return false;
    }
    if (cols_i32 <= 0 || rows_i32 <= 0) return false;
    out_cols = static_cast<uint32_t>(cols_i32);
    out_rows = static_cast<uint32_t>(rows_i32);
    return true;
}

bool verify_grid_page_direct(
    nm_build_id_t bid,
    uint64_t      base,
    void*         page_handle,
    uint32_t&     out_kind,
    uint32_t&     out_tab_idx,
    uint32_t&     out_inv_id) noexcept {
    const uint64_t vt_grid_page = sym_addr(bid, base, "ui.vtable_stash_grid_page");
    if (!page_handle || vt_grid_page == 0) return false;
    uint64_t vt = 0;
    if (!read_mem(page_handle, 0u, vt) || vt != vt_grid_page) return false;
    uint8_t  kind    = 0;
    uint16_t tab_idx = 0;
    uint32_t inv_id  = 0;
    if (!read_mem(page_handle, off_or(bid, "ui.stash_page.stash_kind", 0x491u), kind)) return false;
    if (!read_mem(page_handle, off_or(bid, "ui.stash_page.tab_index", 0x4A4u), tab_idx)) return false;
    if (!read_mem(page_handle, off_or(bid, "ui.stash_page.inventory_id", 0x4A0u), inv_id)) return false;
    if (kind > 1u) return false;
    const auto k = static_cast<uint32_t>(kind);
    const auto t = static_cast<uint32_t>(tab_idx);
    if (!is_page_live(bid, base, page_handle, k, t, inv_id)) return false;
    out_kind    = k;
    out_tab_idx = t;
    out_inv_id  = inv_id;
    return true;
}

// Zero-allocation compaction inside invoke_guarded (safe under MinGW-w64 VEH recovery).
// Returns true ONLY if page->slot_grids was successfully updated (or targets was empty).
bool remove_from_slot_grids_vector_noalloc(
    nm_build_id_t bid,
    void*         page,
    void* const*  targets,
    size_t        target_count,
    void**        removed_buf,
    size_t        removed_cap,
    size_t&       out_removed_count) noexcept {
    out_removed_count = 0;
    if (!page || target_count == 0u || !targets) return true;
    const size_t begin_off = off_or(bid, "ui.stash_page.slot_grids_begin", 0x470u);
    const size_t end_off   = off_or(bid, "ui.stash_page.slot_grids_end", 0x478u);
    void** begin = nullptr;
    void** end   = nullptr;
    if (!read_mem(page, begin_off, begin) || !read_mem(page, end_off, end) || !begin || !end || end < begin) {
        return false;
    }
    const size_t count = static_cast<size_t>(end - begin);
    if (count == 0u) return true;
    if (count > 4096u || !ptr_writable(begin, count * sizeof(void*))) return false;

    size_t write_idx = 0;
    for (size_t read_idx = 0; read_idx < count; ++read_idx) {
        void* item = begin[read_idx];
        bool drop = false;
        for (size_t t = 0; t < target_count; ++t) {
            if (targets[t] == item) {
                drop = true;
                break;
            }
        }
        if (drop) {
            // Deduplicate so duplicate pointers never overflow removed_buf or double-destroy.
            bool already = false;
            for (size_t r = 0; r < out_removed_count; ++r) {
                if (removed_buf[r] == item) {
                    already = true;
                    break;
                }
            }
            if (!already && out_removed_count < removed_cap) {
                removed_buf[out_removed_count++] = item;
            }
        } else {
            begin[write_idx++] = item;
        }
    }
    if (write_idx == count) return true;
    void** new_end = begin + write_idx;
    return write_mem(page, end_off, new_end);
}

// Trivially zero-allocation, noexcept logging helper for OOM/noexcept paths.
void log_noalloc(const char* msg) noexcept {
    if (msg) {
        logger_try_write_raw_noalloc(msg, std::strlen(msg));
    }
}

// Reverts a tracked page WITHOUT holding g_cs_mutex (caller holds g_cs_op_mutex).
void revert_tracked_page_unlocked(
    nm_build_id_t      bid,
    uint64_t           base,
    TrackedCustomPage& rec,
    LiveEngineHooks*   hooks) noexcept {
    // Pre-allocate outside invoke_guarded: zero heap growth inside VEH-guarded lambda.
    // On OOM, skip destroying injected grids (cannot verify slot_grids removal) but still
    // restore orig_grid visibility and destroy backdrop if the page is verified live.
    void* stack_removed[64]{};
    std::vector<void*> heap_removed;
    void** removed_buf = stack_removed;
    size_t removed_cap = 64u;
    bool   have_removed_buf = (rec.injected_grids.size() <= removed_cap);
    if (!have_removed_buf) {
        try {
            heap_removed.assign(rec.injected_grids.size(), nullptr);
            removed_buf = heap_removed.data();
            removed_cap = heap_removed.size();
            have_removed_buf = true;
        } catch (const std::bad_alloc&) {
            log_noalloc("[WARN] [CUSTOM_STASH] OOM allocating revert buffer; skipping injected grid destroy.\n");
            removed_buf = nullptr;
            removed_cap = 0u;
        }
    }

    struct Ctx {
        nm_build_id_t bid;
        uint64_t      base;
        void*         page;
        void*         orig_grid;
        uint32_t      kind;
        uint32_t      tab_idx;
        uint32_t      inv_id;
        void* const*  targets;
        size_t        target_count;
        void**        removed_buf;
        size_t        removed_cap;
        bool          have_removed_buf;
        size_t        removed_count      = 0;
        bool          live               = false;
        bool          slot_grids_updated = false;
    } ctx{
        bid, base, rec.page_handle, rec.orig_grid, rec.stash_kind, rec.tab_index, rec.inventory_id,
        rec.injected_grids.data(), rec.injected_grids.size(),
        removed_buf, removed_cap, have_removed_buf,
        0, false, false
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!is_page_live(c->bid, c->base, c->page, c->kind, c->tab_idx, c->inv_id)) {
            c->live = false;
            return 0;
        }
        c->live = true;
        if (c->have_removed_buf) {
            c->slot_grids_updated = remove_from_slot_grids_vector_noalloc(
                c->bid, c->page, c->targets, c->target_count,
                c->removed_buf, c->removed_cap, c->removed_count);
            if (!c->slot_grids_updated) {
                return -1;
            }
        }
        if (c->orig_grid) {
            const size_t flags_off = off_or(c->bid, "ui.control.flags", 0x1E8u);
            uint32_t flags = 0;
            if (read_mem(c->orig_grid, flags_off, flags)) {
                flags |= kControlVisibleFlag;
                (void)write_mem(c->orig_grid, flags_off, flags);
            }
        }
        const uint8_t refresh = 1u;
        (void)write_mem(c->page, off_or(c->bid, "ui.stash_page.needs_refresh", 0x490u), refresh);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);

    if (st == NM_OK && rc == 0 && ctx.live && hooks) {
        if (ctx.have_removed_buf && ctx.slot_grids_updated) {
            if (ctx.removed_count != rec.injected_grids.size()) {
                log_noalloc("[WARN] [CUSTOM_STASH] Partial slot_grids removal; skipping unremoved grids.\n");
            }
            for (size_t i = 0; i < ctx.removed_count; ++i) {
                void* grid = removed_buf[i];
                if (!grid) continue;
                const nm_status_t dst = hooks->ui_destroy_control(grid);
                if (dst != NM_OK) {
                    log_noalloc("[WARN] [CUSTOM_STASH] ui_destroy_control(grid) failed during revert.\n");
                }
            }
        }
        if (rec.backdrop) {
            const nm_status_t dst = hooks->ui_destroy_control(rec.backdrop);
            if (dst != NM_OK) {
                log_noalloc("[WARN] [CUSTOM_STASH] ui_destroy_control(backdrop) failed during revert.\n");
            }
        }
    } else if (ctx.live && (!ctx.slot_grids_updated || st != NM_OK || rc != 0)) {
        log_noalloc("[WARN] [CUSTOM_STASH] Skipping ui_destroy_control: slot_grids compaction did not commit.\n");
    }
    rec.injected_grids.clear();
    rec.backdrop = nullptr;
}

// Mirrors phase4_services.cpp init_dynamic_control_bounds_unguarded so factory-created Pictures
// do not clamp SetSize to (0, 0).
void init_dynamic_control_bounds(void* ctrl) noexcept {
    if (!ctrl || !ptr_readable(ctrl, 0x298u) || !ptr_writable(static_cast<uint8_t*>(ctrl) + 0x270u, 0x28u)) {
        return;
    }
    constexpr uint32_t kFloatMaxBits = 0x7F7FFFFFu;
    constexpr uint32_t kZero         = 0u;
    auto* bytes = static_cast<uint8_t*>(ctrl);
    std::memcpy(bytes + 0x270u, &kZero, sizeof(kZero));
    std::memcpy(bytes + 0x274u, &kZero, sizeof(kZero));
    std::memcpy(bytes + 0x278u, &kFloatMaxBits, sizeof(kFloatMaxBits));
    std::memcpy(bytes + 0x27Cu, &kFloatMaxBits, sizeof(kFloatMaxBits));
    bytes[0x294u] &= static_cast<uint8_t>(~0x03u);
}

void call_mark_dirty(void* ctrl) noexcept {
    if (!ctrl) return;
    void** vt = nullptr;
    constexpr size_t kSlot = 0x2A8u / sizeof(void*);
    if (!read_mem(ctrl, 0u, vt) || !vt || !ptr_readable(vt + kSlot, sizeof(void*))) return;
    void* fn = vt[kSlot];
    if (!fn) return;
    using MarkDirtyFn = void(NM_CALL*)(void*);
    reinterpret_cast<MarkDirtyFn>(fn)(ctrl);
}

void call_set_size(void* ctrl, float w, float h) noexcept {
    if (!ctrl || !std::isfinite(w) || !std::isfinite(h) || w <= 0.0f || h <= 0.0f) return;
    void** vt = nullptr;
    constexpr size_t kSlot = 0x98u / sizeof(void*); // slot 19 (0x13)
    if (!read_mem(ctrl, 0u, vt) || !vt || !ptr_readable(vt + kSlot, sizeof(void*))) return;
    void* fn = vt[kSlot];
    if (!fn) return;
    struct Float2 { float x; float y; } sz{w, h};
    using SetSizeFn = void(NM_CALL*)(void*, const Float2*);
    reinterpret_cast<SetSizeFn>(fn)(ctrl, &sz);
}

void set_top_left_pos(nm_build_id_t bid, void* ctrl, float x, float y) noexcept {
    if (!ctrl) return;
    const size_t x_off  = off_or(bid, "ui.control.rel_x", 0x150u);
    const size_t y_off  = off_or(bid, "ui.control.rel_y", 0x154u);
    const size_t xa_off = off_or(bid, "ui.control.x_anchor", 0x158u);
    const size_t ya_off = off_or(bid, "ui.control.y_anchor", 0x160u);
    const uint8_t zero  = 0u;
    (void)write_mem(ctrl, xa_off, zero);
    (void)write_mem(ctrl, ya_off, zero);
    (void)write_mem(ctrl, x_off, x);
    (void)write_mem(ctrl, y_off, y);
    call_mark_dirty(ctrl);
}

void* resolve_active_view_page(nm_build_id_t bid, void* view, uint64_t vt_grid_page) noexcept {
    if (!view) return nullptr;
    uint8_t view_flags = 0;
    (void)read_mem(view, off_or(bid, "ui.stash_tab_view.view_flags", 0x38u), view_flags);
    if ((view_flags & kViewFlagFolder) != 0u) {
        void** cbegin = nullptr;
        void** cend   = nullptr;
        if (read_mem(view, off_or(bid, "ui.stash_tab_view.child_views_begin", 0x160u), cbegin) &&
            read_mem(view, off_or(bid, "ui.stash_tab_view.child_views_end", 0x168u), cend) &&
            cbegin && cend && cend > cbegin) {
            const size_t count = std::min<size_t>(static_cast<size_t>(cend - cbegin), 128u);
            for (size_t i = 0; i < count; ++i) {
                void* child_view = nullptr;
                if (!read_mem(cbegin, i * sizeof(void*), child_view) || !child_view) continue;
                void* page = nullptr;
                if (!read_mem(child_view, off_or(bid, "ui.stash_tab_view.page_control", 0x58u), page) || !page) {
                    continue;
                }
                uint32_t pflags = 0;
                if (read_mem(page, off_or(bid, "ui.control.flags", 0x1E8u), pflags) &&
                    (pflags & kControlVisibleFlag) != 0u) {
                    uint64_t vt = 0;
                    if (read_mem(page, 0u, vt) && vt == vt_grid_page) return page;
                }
            }
        }
        return nullptr;
    }

    void* page = nullptr;
    if (!read_mem(view, off_or(bid, "ui.stash_tab_view.page_control", 0x58u), page) || !page) return nullptr;
    uint64_t vt = 0;
    return (read_mem(page, 0u, vt) && vt == vt_grid_page) ? page : nullptr;
}

bool validate_slot_array_pre(const nm_custom_stash_slot_t* slots, uint32_t slot_count) noexcept {
    if (slot_count > kMaxCustomStashSlots) return false;
    if (slot_count == 0u) return true;
    if (!slots || !ptr_readable(slots, static_cast<size_t>(slot_count) * sizeof(nm_custom_stash_slot_t))) {
        return false;
    }
    constexpr uint32_t kMaxU32 = std::numeric_limits<uint32_t>::max();
    for (uint32_t i = 0; i < slot_count; ++i) {
        const nm_custom_stash_slot_t& s = slots[i];
        if (s.w_cells == 0u || s.h_cells == 0u || s.flags != 0u) return false;
        if (s.w_cells > kMaxU32 - s.col || s.h_cells > kMaxU32 - s.row) return false;
        if (!std::isfinite(s.x_px) || !std::isfinite(s.y_px) || !std::isfinite(s.cell_size_px)) return false;
        if (s.cell_size_px <= 0.0f) return false;
    }
    return true;
}

#endif // _WIN32

} // namespace

void custom_stash_tab_configure(nm_build_id_t build_id, uint64_t image_base) noexcept {
    g_cs_build_id.store(build_id, std::memory_order_release);
    g_cs_image_base.store(image_base, std::memory_order_release);
}

void custom_stash_tab_reset(LiveEngineHooks* hooks, bool in_loader_lock) noexcept {
#if defined(_WIN32)
    if (in_loader_lock) {
        std::lock_guard<std::mutex> lock(g_cs_mutex);
        g_cs_epoch.fetch_add(1u, std::memory_order_acq_rel);
        g_cs_pages.clear();
        g_cs_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
        g_cs_image_base.store(0, std::memory_order_release);
        return;
    }

    std::lock_guard<std::mutex> op_lock(g_cs_op_mutex);
    const nm_build_id_t bid = g_cs_build_id.load(std::memory_order_acquire);
    const uint64_t base     = g_cs_image_base.load(std::memory_order_acquire);
    const bool on_frame     = is_on_game_thread();
    std::vector<TrackedCustomPage> to_revert;
    bool had_pages = false;
    {
        std::lock_guard<std::mutex> lock(g_cs_mutex);
        g_cs_epoch.fetch_add(1u, std::memory_order_acq_rel);
        had_pages = !g_cs_pages.empty();
        if (on_frame && bid != NM_BUILD_SYNTHETIC && base != 0) {
            try {
                to_revert.reserve(g_cs_pages.size());
                for (auto& [ptr, rec] : g_cs_pages) {
                    (void)ptr;
                    to_revert.push_back(std::move(rec));
                }
            } catch (const std::bad_alloc&) {
                log_noalloc("[WARN] [CUSTOM_STASH] OOM collecting tracked pages during reset; clearing state.\n");
            }
        }
        g_cs_pages.clear();
        g_cs_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
        g_cs_image_base.store(0, std::memory_order_release);
    }
    if (!on_frame && had_pages && bid != NM_BUILD_SYNTHETIC && base != 0) {
        log_noalloc(
            "[INFO] [CUSTOM_STASH] Reset called off pass-a frame tick; cleared tracking without touching UI.\n");
    }
    for (auto& rec : to_revert) {
        revert_tracked_page_unlocked(bid, base, rec, hooks);
    }
#else
    (void)hooks;
    (void)in_loader_lock;
    std::lock_guard<std::mutex> op_lock(g_cs_op_mutex);
    std::lock_guard<std::mutex> lock(g_cs_mutex);
    g_cs_epoch.fetch_add(1u, std::memory_order_acq_rel);
    g_cs_pages.clear();
    g_cs_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_cs_image_base.store(0, std::memory_order_release);
#endif
}

nm_status_t custom_stash_get_active_page(
    uint32_t                     stash_mode,
    nm_custom_stash_page_info_t* out_info) {
    if (!out_info || stash_mode > 1u) return NM_ERR_INVALID_ARG;
    std::memset(out_info, 0, sizeof(*out_info));
#if defined(_WIN32)
    if (!is_on_game_thread()) return NM_ERR_INVALID_ARG;
    const nm_build_id_t bid = g_cs_build_id.load(std::memory_order_acquire);
    const uint64_t base     = g_cs_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_SYNTHETIC || base == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    const uint64_t fn_find_ui   = sym_addr(bid, base, "ui.stash_find_view_by_ui_index");
    const uint64_t vt_grid_page = sym_addr(bid, base, "ui.vtable_stash_grid_page");
    if (fn_find_ui == 0 || vt_grid_page == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct Ctx {
        nm_build_id_t                bid;
        uint64_t                     base;
        uint32_t                     mode;
        uint64_t                     fn_find_ui;
        uint64_t                     vt_grid_page;
        nm_custom_stash_page_info_t* out;
        nm_status_t                  status = NM_ERR_NOT_FOUND;
    } ctx{bid, base, stash_mode, fn_find_ui, vt_grid_page, out_info, NM_ERR_NOT_FOUND};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        StashLiveHandles sh{};
        if (!resolve_stash_handles(c->bid, c->base, c->mode, sh)) return -1;

        uint32_t panel_flags = 0;
        if (!read_mem(sh.stash_panel, off_or(c->bid, "ui.control.flags", 0x1E8u), panel_flags) ||
            (panel_flags & kControlVisibleFlag) == 0u) {
            return -1;
        }
        const size_t sel_off     = off_or(c->bid, "ui.tab_container.selected_index", 0x320u);
        const size_t has_sel_off = off_or(c->bid, "ui.tab_container.has_selection", 0x328u);
        uint8_t has_sel = 0;
        if (!read_mem(sh.tab_cont, has_sel_off, has_sel) || has_sel == 0u) return -1;
        uint64_t ui_idx = 0;
        if (!read_mem(sh.tab_cont, sel_off, ui_idx)) return -1;

        using FindByUiFn = void*(NM_CALL*)(void*, uint64_t);
        void* view = reinterpret_cast<FindByUiFn>(static_cast<uintptr_t>(c->fn_find_ui))(sh.view_manager, ui_idx);
        void* page = resolve_active_view_page(c->bid, view, c->vt_grid_page);
        if (!page) return -2;

        void** grids_begin = nullptr;
        void** grids_end   = nullptr;
        if (!read_mem(page, off_or(c->bid, "ui.stash_page.slot_grids_begin", 0x470u), grids_begin) ||
            !read_mem(page, off_or(c->bid, "ui.stash_page.slot_grids_end", 0x478u), grids_end) ||
            !grids_begin || !grids_end || grids_end <= grids_begin) {
            return -3;
        }
        void* orig_grid = nullptr;
        if (!read_mem(grids_begin, 0u, orig_grid) || !orig_grid) return -3;

        uint8_t  kind    = 0;
        uint16_t tab_idx = 0;
        uint32_t inv_id  = 0;
        uint32_t inv_w   = 0;
        uint32_t inv_h   = 0;
        float    w       = 0.0f;
        float    h       = 0.0f;
        if (!read_mem(page, off_or(c->bid, "ui.stash_page.stash_kind", 0x491u), kind) ||
            kind > 1u ||
            !read_mem(page, off_or(c->bid, "ui.stash_page.tab_index", 0x4A4u), tab_idx) ||
            !read_mem(page, off_or(c->bid, "ui.stash_page.inventory_id", 0x4A0u), inv_id)) {
            c->status = NM_ERR_INVALID_DATA;
            return -2;
        }
        (void)read_inv_dims(c->bid, orig_grid, inv_w, inv_h);
        (void)read_mem(orig_grid, off_or(c->bid, "ui.control.width", 0x268u), w);
        (void)read_mem(orig_grid, off_or(c->bid, "ui.control.height", 0x26Cu), h);
        if (!std::isfinite(w) || !std::isfinite(h)) {
            w = 0.0f;
            h = 0.0f;
        }

        c->out->page_handle  = page;
        c->out->orig_grid    = orig_grid;
        c->out->tab_index    = static_cast<uint32_t>(tab_idx);
        c->out->stash_kind   = static_cast<uint32_t>(kind);
        c->out->inventory_id = inv_id;
        c->out->is_quad      = (inv_w >= 24u) ? 1u : 0u;
        c->out->page_width   = w;
        c->out->page_height  = h;
        c->status            = NM_OK;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc != 0) return ctx.status;

    std::lock_guard<std::mutex> lock(g_cs_mutex);
    auto it = g_cs_pages.find(out_info->page_handle);
    if (it != g_cs_pages.end() && it->second.inventory_id == out_info->inventory_id) {
        out_info->is_custom    = 1u;
        out_info->active_slots = static_cast<uint32_t>(it->second.injected_grids.size());
    }
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t custom_stash_apply_layout(
    void*                         page_handle,
    const char*                   backdrop_dds_utf8,
    const nm_custom_stash_slot_t* slots,
    uint32_t                      slot_count,
    LiveEngineHooks*              hooks) {
#if defined(_WIN32)
    if (!is_on_game_thread()) return NM_ERR_INVALID_ARG;
    if (!page_handle || !validate_slot_array_pre(slots, slot_count)) return NM_ERR_INVALID_ARG;

    std::lock_guard<std::mutex> op_lock(g_cs_op_mutex);
    const uint64_t start_epoch = g_cs_epoch.load(std::memory_order_acquire);
    const nm_build_id_t bid    = g_cs_build_id.load(std::memory_order_acquire);
    const uint64_t base        = g_cs_image_base.load(std::memory_order_acquire);
    if (bid == NM_BUILD_SYNTHETIC || base == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    std::wstring backdrop_w;
    if (!utf8_to_wide_strict(backdrop_dds_utf8, backdrop_w)) return NM_ERR_INVALID_ARG;

    const uint64_t fn_create_slot = sym_addr(bid, base, "ui.stash_create_slot_grid");
    const uint64_t fn_set_cell_sz = sym_addr(bid, base, "items.inv_grid_set_cell_size");
    const uint64_t fn_set_view    = sym_addr(bid, base, "items.inv_grid_set_view_rect");
    const uint64_t fn_add_child   = sym_addr(bid, base, "ui.add_child");
    const uint64_t fn_pic_factory = sym_addr(bid, base, "ui.picture_factory");
    const uint64_t fn_load_source = sym_addr(bid, base, "ui.picture_load_source_image");
    if (fn_create_slot == 0 || fn_set_cell_sz == 0 || fn_set_view == 0 || fn_add_child == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }
    if (!backdrop_w.empty() && (fn_pic_factory == 0 || fn_load_source == 0)) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    std::vector<nm_custom_stash_slot_t> slot_copy;
    if (slot_count > 0u) {
        slot_copy.assign(slots, slots + slot_count);
    }

    // 1. Validate page liveness and backing inventory bounds BEFORE reverting any existing layout.
    struct PreCtx {
        nm_build_id_t                 bid;
        uint64_t                      base;
        void*                         page;
        const nm_custom_stash_slot_t* slots;
        uint32_t                      slot_count;
        uint32_t                      kind      = 0;
        uint32_t                      tab_idx   = 0;
        uint32_t                      inv_id    = 0;
        uint32_t                      inv_w     = 0;
        uint32_t                      inv_h     = 0;
        void*                         orig_grid = nullptr;
        nm_status_t                   status    = NM_ERR_NOT_FOUND;
    } pre{bid, base, page_handle, slot_copy.data(), slot_count, 0, 0, 0, 0, 0, nullptr, NM_ERR_NOT_FOUND};

    auto pre_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PreCtx*>(raw);
        if (!verify_grid_page_direct(c->bid, c->base, c->page, c->kind, c->tab_idx, c->inv_id)) {
            c->status = NM_ERR_NOT_FOUND;
            return -1;
        }
        void** grids_begin = nullptr;
        void** grids_end   = nullptr;
        if (!read_mem(c->page, off_or(c->bid, "ui.stash_page.slot_grids_begin", 0x470u), grids_begin) ||
            !read_mem(c->page, off_or(c->bid, "ui.stash_page.slot_grids_end", 0x478u), grids_end) ||
            !grids_begin || !grids_end || grids_end <= grids_begin) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        if (!read_mem(grids_begin, 0u, c->orig_grid) || !c->orig_grid) {
            c->status = NM_ERR_NOT_FOUND;
            return -2;
        }
        if (!read_inv_dims(c->bid, c->orig_grid, c->inv_w, c->inv_h)) {
            c->status = NM_ERR_GAME_EXCEPTION;
            return -3;
        }
        for (uint32_t i = 0; i < c->slot_count; ++i) {
            const nm_custom_stash_slot_t& s = c->slots[i];
            if (s.col + s.w_cells > c->inv_w || s.row + s.h_cells > c->inv_h) {
                c->status = NM_ERR_INVALID_ARG;
                return -4;
            }
        }
        c->status = NM_OK;
        return 0;
    };

    int64_t pre_rc = 0;
    nm_exception_info_t pre_ex{};
    const nm_status_t pre_st = invoke_guarded(pre_fn, &pre, &pre_rc, &pre_ex);
    if (pre_st != NM_OK || pre_rc != 0 || pre.status != NM_OK) {
        return (pre_st != NM_OK) ? pre_st : pre.status;
    }

    // 2. Extract any prior tracked record under leaf lock, then revert without holding g_cs_mutex.
    TrackedCustomPage prior{};
    bool had_prior = false;
    {
        std::lock_guard<std::mutex> lock(g_cs_mutex);
        auto it = g_cs_pages.find(page_handle);
        if (it != g_cs_pages.end()) {
            prior = std::move(it->second);
            g_cs_pages.erase(it);
            had_prior = true;
        }
    }
    if (had_prior) {
        revert_tracked_page_unlocked(bid, base, prior, hooks);
    }

    // 3. Apply new layout (pre-reserve created_grids so VEH recovery cannot trigger heap growth).
    std::vector<void*> created_grids;
    created_grids.reserve(slot_count);

    struct Ctx {
        nm_build_id_t                 bid;
        uint64_t                      base;
        void*                         page;
        uint64_t                      fn_create_slot;
        uint64_t                      fn_set_cell_sz;
        uint64_t                      fn_set_view;
        uint64_t                      fn_add_child;
        uint64_t                      fn_pic_factory;
        uint64_t                      fn_load_source;
        const std::wstring*           backdrop_w;
        const nm_custom_stash_slot_t* slots;
        uint32_t                      slot_count;
        uint32_t                      kind;
        uint32_t                      tab_idx;
        uint32_t                      inv_id;
        void*                         orig_grid;
        void*                         backdrop = nullptr;
        void**                        created_buf;
        size_t                        created_cap;
        size_t                        created_count = 0;
        nm_status_t                   status = NM_ERR_GAME_EXCEPTION;
    } ctx{
        bid, base, page_handle,
        fn_create_slot, fn_set_cell_sz, fn_set_view, fn_add_child, fn_pic_factory, fn_load_source,
        &backdrop_w, slot_copy.data(), slot_count,
        pre.kind, pre.tab_idx, pre.inv_id, pre.orig_grid, nullptr,
        created_grids.data(), slot_count, 0, NM_ERR_GAME_EXCEPTION
    };
    created_grids.resize(slot_count, nullptr);
    ctx.created_buf = created_grids.data();

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!is_page_live(c->bid, c->base, c->page, c->kind, c->tab_idx, c->inv_id)) {
            c->status = NM_ERR_NOT_FOUND;
            return -1;
        }

        float orig_w = 0.0f;
        float orig_h = 0.0f;
        (void)read_mem(c->orig_grid, off_or(c->bid, "ui.control.width", 0x268u), orig_w);
        (void)read_mem(c->orig_grid, off_or(c->bid, "ui.control.height", 0x26Cu), orig_h);

        const size_t flags_off = off_or(c->bid, "ui.control.flags", 0x1E8u);
        uint32_t orig_flags = 0;
        if (!read_mem(c->orig_grid, flags_off, orig_flags)) {
            c->status = NM_ERR_GAME_EXCEPTION;
            return -2;
        }
        orig_flags &= ~kControlVisibleFlag;
        if (!write_mem(c->orig_grid, flags_off, orig_flags)) {
            c->status = NM_ERR_GAME_EXCEPTION;
            return -2;
        }

        if (!c->backdrop_w->empty() && std::isfinite(orig_w) && std::isfinite(orig_h) &&
            orig_w > 0.0f && orig_h > 0.0f) {
            using PicFactoryFn = void*(NM_CALL*)();
            void* pic = reinterpret_cast<PicFactoryFn>(static_cast<uintptr_t>(c->fn_pic_factory))();
            if (pic) {
                c->backdrop = pic;
                init_dynamic_control_bounds(pic);
                call_set_size(pic, orig_w, orig_h);
                set_top_left_pos(c->bid, pic, 0.0f, 0.0f);
                const size_t iface_off = off_or(c->bid, "ui.picture.image_iface", 0x220u);
                if (ptr_readable(static_cast<const uint8_t*>(pic) + iface_off, sizeof(void*))) {
                    struct WStringView16 { const wchar_t* ptr; size_t len; };
                    WStringView16 view{c->backdrop_w->c_str(), c->backdrop_w->size()};
                    using LoadSourceFn = void(NM_CALL*)(void*, const WStringView16*, uint8_t, uint8_t);
                    reinterpret_cast<LoadSourceFn>(static_cast<uintptr_t>(c->fn_load_source))(
                        static_cast<uint8_t*>(pic) + iface_off, &view, 0u, 1u);
                }
                const size_t ch_off = off_or(c->bid, "ui.control.children_container", 0xB8u);
                using AddChildFn = void(NM_CALL*)(void*, uint64_t, void*);
                reinterpret_cast<AddChildFn>(static_cast<uintptr_t>(c->fn_add_child))(
                    static_cast<uint8_t*>(c->page) + ch_off, 0ull, pic);
            }
        }

        using CreateSlotGridFn = void*(NM_CALL*)(void*, uint8_t);
        using SetCellSizeFn    = void(NM_CALL*)(void*, float, uint8_t);
        struct IntRect { uint32_t x; uint32_t y; uint32_t right; uint32_t bottom; };
        using SetViewRectFn    = void(NM_CALL*)(void*, const IntRect*);

        auto create_slot = reinterpret_cast<CreateSlotGridFn>(static_cast<uintptr_t>(c->fn_create_slot));
        auto set_cell_sz = reinterpret_cast<SetCellSizeFn>(static_cast<uintptr_t>(c->fn_set_cell_sz));
        auto set_view    = reinterpret_cast<SetViewRectFn>(static_cast<uintptr_t>(c->fn_set_view));

        for (uint32_t i = 0; i < c->slot_count; ++i) {
            const nm_custom_stash_slot_t& s = c->slots[i];
            void* grid = create_slot(c->page, 1u);
            if (!grid) continue;
            if (c->created_count < c->created_cap) {
                c->created_buf[c->created_count++] = grid;
            }
            set_cell_sz(grid, s.cell_size_px, 1u);
            set_top_left_pos(c->bid, grid, s.x_px, s.y_px);
            IntRect rect{s.col, s.row, s.col + s.w_cells, s.row + s.h_cells};
            set_view(grid, &rect);
        }

        const uint8_t refresh = 1u;
        (void)write_mem(c->page, off_or(c->bid, "ui.stash_page.needs_refresh", 0x490u), refresh);
        c->status = NM_OK;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    created_grids.resize(ctx.created_count);

    if (st != NM_OK || rc != 0 || ctx.status != NM_OK) {
        TrackedCustomPage rollback{};
        rollback.page_handle    = page_handle;
        rollback.orig_grid      = ctx.orig_grid;
        rollback.backdrop       = ctx.backdrop;
        rollback.stash_kind     = ctx.kind;
        rollback.tab_index      = ctx.tab_idx;
        rollback.inventory_id   = ctx.inv_id;
        rollback.injected_grids = std::move(created_grids);
        revert_tracked_page_unlocked(bid, base, rollback, hooks);
        return (st != NM_OK) ? st : ctx.status;
    }

    TrackedCustomPage rec{};
    rec.page_handle    = page_handle;
    rec.orig_grid      = ctx.orig_grid;
    rec.backdrop       = ctx.backdrop;
    rec.stash_kind     = ctx.kind;
    rec.tab_index      = ctx.tab_idx;
    rec.inventory_id   = ctx.inv_id;
    const size_t n     = created_grids.size();
    rec.injected_grids = std::move(created_grids);
    bool epoch_changed = false;
    {
        std::lock_guard<std::mutex> lock(g_cs_mutex);
        if (g_cs_epoch.load(std::memory_order_acquire) != start_epoch) {
            epoch_changed = true;
        } else {
            g_cs_pages[page_handle] = std::move(rec);
        }
    }
    if (epoch_changed) {
        revert_tracked_page_unlocked(bid, base, rec, hooks);
        return NM_ERR_NOT_INITIALIZED;
    }

    logger_logf("INFO", "[CUSTOM_STASH] Applied layout on page=%p tab=%u inv=%u slots=%zu backdrop=%s",
                page_handle, ctx.tab_idx, ctx.inv_id, n,
                (backdrop_dds_utf8 && backdrop_dds_utf8[0] != '\0') ? backdrop_dds_utf8 : "<none>");
    return NM_OK;
#else
    if (!page_handle || slot_count > kMaxCustomStashSlots) return NM_ERR_INVALID_ARG;
    if (slot_count > 0u && !slots) return NM_ERR_INVALID_ARG;
    (void)backdrop_dds_utf8;
    (void)hooks;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t custom_stash_clear_layout(void* page_handle, LiveEngineHooks* hooks) {
#if defined(_WIN32)
    if (!is_on_game_thread()) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> op_lock(g_cs_op_mutex);
    const nm_build_id_t bid = g_cs_build_id.load(std::memory_order_acquire);
    const uint64_t base     = g_cs_image_base.load(std::memory_order_acquire);
    std::vector<TrackedCustomPage> to_revert;
    {
        std::lock_guard<std::mutex> lock(g_cs_mutex);
        if (bid == NM_BUILD_SYNTHETIC || base == 0) {
            g_cs_pages.clear();
            return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
        }
        if (page_handle != nullptr) {
            auto it = g_cs_pages.find(page_handle);
            if (it == g_cs_pages.end()) return NM_ERR_NOT_FOUND;
            to_revert.push_back(std::move(it->second));
            g_cs_pages.erase(it);
        } else {
            g_cs_epoch.fetch_add(1u, std::memory_order_acq_rel);
            to_revert.reserve(g_cs_pages.size());
            for (auto& [ptr, rec] : g_cs_pages) {
                (void)ptr;
                to_revert.push_back(std::move(rec));
            }
            g_cs_pages.clear();
        }
    }
    for (auto& rec : to_revert) {
        revert_tracked_page_unlocked(bid, base, rec, hooks);
    }
    return NM_OK;
#else
    (void)page_handle;
    (void)hooks;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

} // namespace nativemods
