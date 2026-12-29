#include "passive_tree_class_patch.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <array>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <type_traits>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#endif

namespace nativemods::passive_tree_class_patch {

namespace {

// Exact zero-rel32 prologue signatures verified unique in Game.exe 3.29.3d (build 328228).
// SetClientInstanceSession (0x98c230, 28 bytes).
constexpr uint8_t kSetSessionPattern[] = {
    0x48, 0x89, 0x5C, 0x24, 0x20,                   // mov [rsp + 0x20], rbx
    0x48, 0x89, 0x54, 0x24, 0x10,                   // mov [rsp + 0x10], rdx
    0x55, 0x56, 0x57,                               // push rbp; push rsi; push rdi
    0x41, 0x54, 0x41, 0x55, 0x41, 0x56, 0x41, 0x57, // push r12..r15
    0x48, 0x8D, 0xAC, 0x24, 0x10, 0xFF, 0xFF,       // lea rbp, [rsp - 0xf0] (prefix)
};

// NodeCanAllocateHighlight (0x993060, 32 bytes).
constexpr uint8_t kNodeCanAllocatePattern[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, // mov [rsp + 0x08], rbx
    0x48, 0x89, 0x6C, 0x24, 0x10, // mov [rsp + 0x10], rbp
    0x48, 0x89, 0x74, 0x24, 0x18, // mov [rsp + 0x18], rsi
    0x57, 0x41, 0x56, 0x41, 0x57, // push rdi; push r14; push r15
    0x48, 0x83, 0xEC, 0x40,       // sub rsp, 0x40
    0x49, 0x8B, 0xF8,             // mov rdi, r8
    0x48, 0x8B, 0xF2,             // mov rsi, rdx
    0x4C, 0x8B,                   // mov r14, rcx (prefix)
};

// CenterOnStart (0x998650, 27 bytes).
constexpr uint8_t kCenterOnStartPattern[] = {
    0x48, 0x8B, 0xC4,                         // mov rax, rsp
    0x48, 0x89, 0x58, 0x10,                   // mov [rax + 0x10], rbx
    0x48, 0x89, 0x70, 0x20,                   // mov [rax + 0x20], rsi
    0x57,                                     // push rdi
    0x48, 0x81, 0xEC, 0xB0, 0x00, 0x00, 0x00, // sub rsp, 0xb0
    0x0F, 0x29, 0x70, 0xE8,                   // movaps [rax - 0x18], xmm6
    0x0F, 0x29, 0x78, 0xD8,                   // movaps [rax - 0x28], xmm7
};

// Finds exact unique match in [0, buf_size). Returns count (capped at 2).
size_t find_unique_exact(
    const uint8_t* buf,
    size_t         buf_size,
    const uint8_t* pat,
    size_t         pat_len,
    size_t&        out_first) noexcept {
    if (!buf || !pat || pat_len == 0 || buf_size < pat_len) {
        return 0;
    }
    const size_t limit = buf_size - pat_len;
    const uint8_t first = pat[0];
    size_t count = 0;
    for (size_t i = 0; i <= limit; ++i) {
        if (buf[i] != first) {
            continue;
        }
        if (std::memcmp(buf + i, pat, pat_len) == 0) {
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

void restore_byte_cb(uintptr_t arg0, uint64_t arg1) noexcept {
    auto* target = reinterpret_cast<uint8_t*>(arg0);
    const auto saved = static_cast<uint8_t>(arg1);
    if (target && ptr_check_cached(target, 1u, true)) {
        guarded_access([target, saved] { *target = saved; });
    }
}

#if defined(_WIN32)

bool checked_add_u64(uint64_t base, uint64_t off, uint64_t& out) noexcept {
    if (off > std::numeric_limits<uint64_t>::max() - base) {
        out = 0;
        return false;
    }
    out = base + off;
    return true;
}

void log_safe(const char* level, const char* fmt, ...) noexcept {
    try {
        char buf[512];
        va_list ap;
        va_start(ap, fmt);
        std::vsnprintf(buf, sizeof(buf), fmt, ap);
        va_end(ap);
        logger_logf(level, "%s", buf);
    } catch (...) {
    }
}

const EmbeddedSymbol* find_symbol_safe(nm_build_id_t build_id, const char* name) noexcept {
    try {
        return find_symbol(build_id, name);
    } catch (...) {
        return nullptr;
    }
}

size_t lookup_offset_or(nm_build_id_t build_id, const char* name, size_t fallback) noexcept {
    try {
        if (const EmbeddedOffset* off = find_offset(build_id, name)) {
            if (off->offset != 0) {
                return off->offset;
            }
        }
    } catch (...) {
    }
    return fallback;
}

bool read_checked(const void* addr, void* dst, size_t len) noexcept {
    return ptr_readable_cached(addr, len) && guarded_access([addr, dst, len] {
        std::memcpy(dst, addr, len);
    });
}

bool is_range_readable(const void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) {
        return false;
    }
    uintptr_t cur = reinterpret_cast<uintptr_t>(ptr);
    if (cur > std::numeric_limits<uintptr_t>::max() - len) {
        return false;
    }
    const uintptr_t end = cur + len;
    while (cur < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(reinterpret_cast<const void*>(cur), &mbi, sizeof(mbi)) == 0) {
            return false;
        }
        if (mbi.State != MEM_COMMIT || (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0) {
            return false;
        }
        const DWORD prot = mbi.Protect & 0xFFu;
        if (prot != PAGE_READONLY && prot != PAGE_READWRITE && prot != PAGE_WRITECOPY &&
            prot != PAGE_EXECUTE_READ && prot != PAGE_EXECUTE_READWRITE &&
            prot != PAGE_EXECUTE_WRITECOPY) {
            return false;
        }
        const uintptr_t region_end =
            reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        if (region_end <= cur) {
            return false;
        }
        cur = region_end;
    }
    return true;
}

bool locate_text_section(
    uint64_t        image_base,
    const uint8_t*& out_ptr,
    size_t&         out_size) noexcept {
    out_ptr  = nullptr;
    out_size = 0;
    if (image_base == 0) {
        return false;
    }
    const auto* base = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(image_base));
    if (!is_range_readable(base, sizeof(IMAGE_DOS_HEADER))) {
        return false;
    }
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE ||
        dos->e_lfanew < static_cast<LONG>(sizeof(IMAGE_DOS_HEADER)) ||
        dos->e_lfanew > 0x10000) {
        return false;
    }
    const uint64_t nt_off = static_cast<uint64_t>(dos->e_lfanew);
    uint64_t nt_addr = 0;
    if (!checked_add_u64(image_base, nt_off, nt_addr) ||
        !is_range_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(nt_addr)),
                           sizeof(IMAGE_NT_HEADERS64))) {
        return false;
    }
    const auto* nt =
        reinterpret_cast<const IMAGE_NT_HEADERS64*>(static_cast<uintptr_t>(nt_addr));
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        return false;
    }
    const uint16_t opt_size     = nt->FileHeader.SizeOfOptionalHeader;
    const uint16_t num_sections = nt->FileHeader.NumberOfSections;
    const uint32_t size_of_hdrs = nt->OptionalHeader.SizeOfHeaders;
    const uint32_t size_of_img  = nt->OptionalHeader.SizeOfImage;
    if (opt_size < sizeof(IMAGE_OPTIONAL_HEADER64) || size_of_img < size_of_hdrs) {
        return false;
    }
    const uint64_t sec_table_off =
        nt_off + offsetof(IMAGE_NT_HEADERS64, OptionalHeader) + opt_size;
    const uint64_t sec_table_bytes =
        static_cast<uint64_t>(num_sections) * sizeof(IMAGE_SECTION_HEADER);
    uint64_t sec_addr = 0;
    if (sec_table_off > size_of_hdrs ||
        sec_table_bytes > (size_of_hdrs - sec_table_off) ||
        !checked_add_u64(image_base, sec_table_off, sec_addr) ||
        !is_range_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(sec_addr)),
                           static_cast<size_t>(sec_table_bytes))) {
        return false;
    }
    const auto* sections =
        reinterpret_cast<const IMAGE_SECTION_HEADER*>(static_cast<uintptr_t>(sec_addr));
    for (uint16_t i = 0; i < num_sections; ++i) {
        if (std::memcmp(sections[i].Name, ".text", 5) == 0 && sections[i].Name[5] == '\0') {
            const uint32_t va    = sections[i].VirtualAddress;
            const uint32_t vsize = sections[i].Misc.VirtualSize;
            const uint32_t rsize = sections[i].SizeOfRawData;
            const size_t   sz    = vsize != 0
                                       ? static_cast<size_t>(vsize)
                                       : static_cast<size_t>(rsize);
            uint64_t text_addr = 0;
            if (va == 0 || sz == 0 || va >= size_of_img || sz > (size_of_img - va) ||
                !checked_add_u64(image_base, va, text_addr)) {
                return false;
            }
            const auto* text_ptr =
                reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(text_addr));
            if (!is_range_readable(text_ptr, sz)) {
                return false;
            }
            out_ptr  = text_ptr;
            out_size = sz;
            return true;
        }
    }
    return false;
}

using GetPlayerClassFn        = void* (*)(void* entity);
using SetSessionFn            = void (*)(void* view, void* session);
using RenderSelfFn            = void (*)(void* view, void* render_ctx);
using HasAscendancyControlFn  = uint8_t (*)(void* view);
using UpdateAscendancyCtrlsFn = void (*)(void* view);
using UpdateNodeFn            = void (*)(void* view, void* allocation, void* node_ui);
using NodeCanAllocateFn       = uint8_t (*)(void* view, void* allocation, void* node_ui);
using CenterOnStartFn         = void (*)(void* view, uint32_t mode);

// Verified prologue bytes for the 7 hooked PassiveSkillGraphView functions.
constexpr const char* kSetSessionHex       = "48895c24204889542410555657415441";
constexpr const char* kRenderSelfHex       = "488bc4488950105553565741544155";
constexpr const char* kHasAscendancyHex    = "40534883ec20488bd9488b8940060000";
constexpr const char* kUpdateAscendancyHex = "40564883ec504883b94006000000488b";
constexpr const char* kUpdateNodeHex       = "48895c241048896c2418565741564883ec60";
constexpr const char* kNodeCanAllocateHex  = "48895c240848896c2410488974241857415641574883ec40";
constexpr const char* kCenterOnStartHex    = "488bc44889581048897020574881ecb0";

HookOriginal<SetSessionFn>            g_orig_set_session;
HookOriginal<RenderSelfFn>            g_orig_render_self;
HookOriginal<HasAscendancyControlFn>  g_orig_has_ascendancy_control;
HookOriginal<UpdateAscendancyCtrlsFn> g_orig_update_ascendancy_controls;
HookOriginal<UpdateNodeFn>            g_orig_update_node;
HookOriginal<NodeCanAllocateFn>       g_orig_node_can_allocate;
HookOriginal<CenterOnStartFn>         g_orig_center_on_start;

std::atomic<bool>             g_armed{false};
std::atomic<GetPlayerClassFn> g_get_player_class{nullptr};
std::atomic<size_t>           g_off_world{kInstanceClientWorldOffset};
std::atomic<size_t>           g_off_local_player{kClientWorldLocalPlayerOffset};
std::atomic<size_t>           g_off_char_passive{kInstanceClientCharPassiveOff};
std::atomic<size_t>           g_off_passive_class_byte{kCharPassiveClassByteOffset};
std::atomic<size_t>           g_off_passive_level{kCharPassiveLevelOffset};
std::atomic<size_t>           g_off_player_class_byte{kPlayerClassComponentByteOffset};
std::atomic<uint32_t>         g_active_calls{0};

thread_local const void* t_active_session = nullptr;
thread_local const void* t_active_view    = nullptr;

void decrement_active_calls_cb(uintptr_t, uint64_t) noexcept {
    g_active_calls.fetch_sub(1u, std::memory_order_release);
}

void restore_active_reconcile_cb(uintptr_t arg0, uint64_t arg1) noexcept {
    t_active_session = reinterpret_cast<const void*>(arg0);
    t_active_view    = reinterpret_cast<const void*>(static_cast<uintptr_t>(arg1));
}

struct ActiveCallGuard {
    size_t token   = kInvalidGuardCleanupToken;
    bool   entered = false;

    ActiveCallGuard() noexcept {
        token = push_guard_cleanup(&decrement_active_calls_cb, 0u, 0u);
        if (token == kInvalidGuardCleanupToken) {
            return;
        }
        g_active_calls.fetch_add(1u, std::memory_order_acq_rel);
        entered = true;
    }

    ~ActiveCallGuard() noexcept {
        if (!entered) {
            return;
        }
        pop_guard_cleanup(token);
        g_active_calls.fetch_sub(1u, std::memory_order_release);
    }

    ActiveCallGuard(const ActiveCallGuard&)            = delete;
    ActiveCallGuard& operator=(const ActiveCallGuard&) = delete;
};

struct ReconcileReadInput {
    const void*      view                 = nullptr;
    const void*      prev_session         = nullptr;
    const void*      session              = nullptr;
    GetPlayerClassFn get_player_cls       = nullptr;
    size_t           off_world            = 0;
    size_t           off_lp               = 0;
    size_t           off_cp               = 0;
    size_t           off_pbyte            = 0;
    size_t           off_plvl             = 0;
    size_t           off_cbyte            = 0;
    uint32_t         char_level           = 0;
    uint8_t          passive_class        = 0;
    uint8_t          cur_class            = 0;
    uint8_t*         class_byte_ptr       = nullptr;
    bool             has_explicit_session = false;
    bool             ready                = false;
};

// Coalesces the entire read-only lookup into a single guarded_access frame with no
// allocations, locks, or mutations.
void read_reconcile_state_unchecked(ReconcileReadInput& out) noexcept {
    if (!out.has_explicit_session) {
        if (!out.view) {
            return;
        }
        const auto* session_slot =
            static_cast<const uint8_t*>(out.view) + kGraphViewSessionOffset;
        if (!ptr_readable_cached(session_slot, sizeof(void*))) {
            return;
        }
        const void* view_session = nullptr;
        std::memcpy(&view_session, session_slot, sizeof(view_session));
        out.session = view_session;
        if (!out.session || out.session == out.prev_session) {
            return;
        }
    }
    const auto* session_bytes = static_cast<const uint8_t*>(out.session);
    const auto* cp_slot = session_bytes + out.off_cp;
    if (!ptr_readable_cached(cp_slot, sizeof(void*))) {
        return;
    }
    const uint8_t* char_passive = nullptr;
    std::memcpy(&char_passive, cp_slot, sizeof(char_passive));
    if (!char_passive) {
        return;
    }

    const auto* lvl_ptr = char_passive + out.off_plvl;
    const auto* pbyte_ptr = char_passive + out.off_pbyte;
    if (!ptr_readable_cached(lvl_ptr, sizeof(uint32_t)) ||
        !ptr_readable_cached(pbyte_ptr, sizeof(uint8_t))) {
        return;
    }
    uint32_t char_level = 0;
    uint8_t passive_class = 0;
    std::memcpy(&char_level, lvl_ptr, sizeof(char_level));
    std::memcpy(&passive_class, pbyte_ptr, sizeof(passive_class));

    // Reject uninitialized CharacterPassiveState (pre-0x0033) before Entity::GetPlayerClass.
    if (char_level < 1u || char_level > 100u || (passive_class & 0x1Fu) > 6u) {
        return;
    }

    void* entity = nullptr;
    const auto* world_slot = session_bytes + out.off_world;
    if (ptr_readable_cached(world_slot, sizeof(void*))) {
        void* world = nullptr;
        std::memcpy(&world, world_slot, sizeof(world));
        if (world) {
            const auto* lp_slot = static_cast<const uint8_t*>(world) + out.off_lp;
            if (ptr_readable_cached(lp_slot, sizeof(void*))) {
                std::memcpy(&entity, lp_slot, sizeof(entity));
            }
        }
    }
    if (!entity) {
        const auto* pc_slot = session_bytes + kInstanceClientPlayerCompOffset;
        if (ptr_readable_cached(pc_slot, sizeof(void*))) {
            void* player_comp = nullptr;
            std::memcpy(&player_comp, pc_slot, sizeof(player_comp));
            if (player_comp) {
                const auto* ent_slot =
                    static_cast<const uint8_t*>(player_comp) + kPlayerCompEntityOffset;
                if (ptr_readable_cached(ent_slot, sizeof(void*))) {
                    std::memcpy(&entity, ent_slot, sizeof(entity));
                }
            }
        }
    }
    if (!entity) {
        return;
    }

    void* player_class_comp = out.get_player_cls(entity);
    if (!player_class_comp) {
        return;
    }
    auto* class_byte_ptr = static_cast<uint8_t*>(player_class_comp) + out.off_cbyte;
    if (!ptr_readable_cached(class_byte_ptr, sizeof(uint8_t))) {
        return;
    }
    out.char_level     = char_level;
    out.passive_class  = passive_class;
    out.cur_class      = *class_byte_ptr;
    out.class_byte_ptr = class_byte_ptr;
    out.ready          = true;
}

struct ScopedClassReconcile {
    const void*    prev_session_ = nullptr;
    const void*    prev_view_    = nullptr;
    size_t         scope_token_  = kInvalidGuardCleanupToken;
    ScopedByteSwap swap;

    explicit ScopedClassReconcile(
        const void* view,
        const void* explicit_session = nullptr,
        bool        has_explicit_session = false) noexcept {
        // O(1) short-circuit on nested calls (e.g. UpdateNode -> NodeCanAllocateHighlight,
        // UpdateAscendancyControls -> HasAscendancyControl) with zero guarded_access frames.
        if (has_explicit_session) {
            if (!explicit_session || explicit_session == t_active_session) {
                return;
            }
        } else {
            if (!view || view == t_active_view) {
                return;
            }
        }
        const GetPlayerClassFn get_player_class =
            g_get_player_class.load(std::memory_order_acquire);
        if (!get_player_class) {
            return;
        }

        prev_session_ = t_active_session;
        prev_view_    = t_active_view;
        scope_token_ = push_guard_cleanup(
            &restore_active_reconcile_cb,
            reinterpret_cast<uintptr_t>(prev_session_),
            static_cast<uint64_t>(reinterpret_cast<uintptr_t>(prev_view_)));
        if (scope_token_ == kInvalidGuardCleanupToken) {
            return;
        }
        if (view != nullptr) {
            t_active_view = view;
        }
        if (has_explicit_session) {
            t_active_session = explicit_session;
        }

        ReconcileReadInput input{};
        input.view                 = view;
        input.prev_session         = prev_session_;
        input.session              = has_explicit_session ? explicit_session : nullptr;
        input.has_explicit_session = has_explicit_session;
        input.get_player_cls       = get_player_class;
        input.off_world            = g_off_world.load(std::memory_order_acquire);
        input.off_lp               = g_off_local_player.load(std::memory_order_acquire);
        input.off_cp               = g_off_char_passive.load(std::memory_order_acquire);
        input.off_pbyte            = g_off_passive_class_byte.load(std::memory_order_acquire);
        input.off_plvl             = g_off_passive_level.load(std::memory_order_acquire);
        input.off_cbyte            = g_off_player_class_byte.load(std::memory_order_acquire);

        const bool ok = guarded_access([&input] { read_reconcile_state_unchecked(input); });
        if (!ok) {
            return;
        }
        if (!has_explicit_session && input.session != nullptr) {
            t_active_session = input.session;
        }
        if (!input.ready) {
            return;
        }
        if (!should_reconcile_class_byte(
                input.cur_class,
                input.passive_class,
                input.char_level)) {
            return;
        }
        swap.try_apply(input.class_byte_ptr, input.cur_class, input.passive_class);
    }

    ~ScopedClassReconcile() noexcept {
        if (scope_token_ == kInvalidGuardCleanupToken) {
            return;
        }
        // pop_guard_cleanup handles non-LIFO deactivation; `swap` destroys immediately
        // afterward, restoring the class byte and winding the cleanup stack down.
        t_active_session = prev_session_;
        t_active_view    = prev_view_;
        pop_guard_cleanup(scope_token_);
        scope_token_ = kInvalidGuardCleanupToken;
    }

    ScopedClassReconcile(const ScopedClassReconcile&)            = delete;
    ScopedClassReconcile& operator=(const ScopedClassReconcile&) = delete;
};

void detour_set_session(void* view, void* session) {
    SetSessionFn orig = g_orig_set_session.load();
    if (!orig) {
        return;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            // On first bind [view + 0x640] is still null until orig writes `session`.
            ScopedClassReconcile reconcile(view, session, true);
            orig(view, session);
            return;
        }
    }
    orig(view, session);
}

void detour_render_self(void* view, void* render_ctx) {
    RenderSelfFn orig = g_orig_render_self.load();
    if (!orig) {
        return;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            orig(view, render_ctx);
            return;
        }
    }
    orig(view, render_ctx);
}

uint8_t detour_has_ascendancy_control(void* view) {
    HasAscendancyControlFn orig = g_orig_has_ascendancy_control.load();
    if (!orig) {
        return 0u;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            return orig(view);
        }
    }
    return orig(view);
}

void detour_update_ascendancy_controls(void* view) {
    UpdateAscendancyCtrlsFn orig = g_orig_update_ascendancy_controls.load();
    if (!orig) {
        return;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            orig(view);
            return;
        }
    }
    orig(view);
}

void detour_update_node(void* view, void* allocation, void* node_ui) {
    UpdateNodeFn orig = g_orig_update_node.load();
    if (!orig) {
        return;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            orig(view, allocation, node_ui);
            return;
        }
    }
    orig(view, allocation, node_ui);
}

uint8_t detour_node_can_allocate(void* view, void* allocation, void* node_ui) {
    NodeCanAllocateFn orig = g_orig_node_can_allocate.load();
    if (!orig) {
        return 0u;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            return orig(view, allocation, node_ui);
        }
    }
    return orig(view, allocation, node_ui);
}

void detour_center_on_start(void* view, uint32_t mode) {
    CenterOnStartFn orig = g_orig_center_on_start.load();
    if (!orig) {
        return;
    }
    if (g_armed.load(std::memory_order_acquire)) {
        ActiveCallGuard active;
        if (active.entered && g_armed.load(std::memory_order_acquire)) {
            ScopedClassReconcile reconcile(view);
            orig(view, mode);
            return;
        }
    }
    orig(view, mode);
}

bool wait_for_active_calls_drain() noexcept {
    for (int i = 0; i < 200; ++i) {
        if (g_active_calls.load(std::memory_order_acquire) == 0u) {
            return true;
        }
        Sleep(1);
    }
    return g_active_calls.load(std::memory_order_acquire) == 0u;
}

enum class State : uint8_t { Idle = 0, Installed = 1, Dirty = 2 };

struct HookSlot {
    const char*      name   = nullptr;
    nm_hook_handle_t handle = NM_HOOK_INVALID;
};

struct PatchState {
    std::atomic_flag  lock           = ATOMIC_FLAG_INIT;
    std::atomic<bool> installed_flag{false};
    State             state          = State::Idle;
    std::array<HookSlot, 7> slots{{
        {"SetClientInstanceSession", NM_HOOK_INVALID},
        {"RenderSelf",               NM_HOOK_INVALID},
        {"HasAscendancyControl",     NM_HOOK_INVALID},
        {"UpdateAscendancyControls", NM_HOOK_INVALID},
        {"UpdateNode",               NM_HOOK_INVALID},
        {"NodeCanAllocateHighlight", NM_HOOK_INVALID},
        {"CenterOnStart",            NM_HOOK_INVALID},
    }};
};
static_assert(std::is_trivially_destructible_v<PatchState>);

struct PatchLock {
    PatchState& state;

    explicit PatchLock(PatchState& st) noexcept : state(st) {
        while (st.lock.test_and_set(std::memory_order_acquire)) {
            YieldProcessor();
        }
    }

    ~PatchLock() noexcept {
        state.lock.clear(std::memory_order_release);
    }

    PatchLock(const PatchLock&)            = delete;
    PatchLock& operator=(const PatchLock&) = delete;
};

PatchState& patch_state() {
    static PatchState s;
    return s;
}

bool remove_all_slots(PatchState& st, HookEngine* hooks) noexcept {
    g_armed.store(false, std::memory_order_release);
    st.installed_flag.store(false, std::memory_order_release);
    if (!hooks) {
        st.state = State::Dirty;
        return false;
    }
    bool all_removed = true;
    for (size_t i = st.slots.size(); i > 0; --i) {
        auto& slot = st.slots[i - 1];
        if (slot.handle == NM_HOOK_INVALID) {
            continue;
        }
        const nm_status_t rm_st = hooks->remove(slot.handle);
        if (rm_st != NM_OK && rm_st != NM_ERR_HOOK_NOT_FOUND) {
            log_safe("WARN",
                     "[PASSIVE_TREE_CLASS] Failed to remove %s hook (status=%d)",
                     slot.name, static_cast<int>(rm_st));
            all_removed = false;
            continue;
        }
        slot.handle = NM_HOOK_INVALID;
    }
    if (!all_removed) {
        st.state = State::Dirty;
        return false;
    }
    if (!wait_for_active_calls_drain()) {
        log_safe("WARN",
                 "[PASSIVE_TREE_CLASS] Timed out draining %u active call(s); state Dirty",
                 static_cast<unsigned>(g_active_calls.load(std::memory_order_acquire)));
        st.state = State::Dirty;
        return false;
    }
    // Keep g_orig_* populated: hooks use ContinuationLifetime::UntilUnload so any caller
    // that entered detour_* before unpatching always forwards safely to orig(...).
    g_get_player_class.store(nullptr, std::memory_order_release);
    st.state = State::Idle;
    return true;
}

bool resolve_vtable_slot(
    uint64_t    vtable_addr,
    uint32_t    slot_index,
    uint64_t    text_base,
    uint64_t    text_end,
    const char* expected_hex,
    uint64_t&   out_target) noexcept {
    out_target = 0;
    uint64_t slot_addr_u64 = 0;
    const uint64_t byte_off = static_cast<uint64_t>(slot_index) * sizeof(uint64_t);
    if (!checked_add_u64(vtable_addr, byte_off, slot_addr_u64)) {
        return false;
    }
    uint64_t target = 0;
    const auto* slot_addr =
        reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(slot_addr_u64));
    if (!read_checked(slot_addr, &target, sizeof(target))) {
        return false;
    }
    if (!verify_target_span_in_range(target, text_base, text_end, expected_hex)) {
        return false;
    }
    if (verify_memory_bytes(target, expected_hex) != NM_OK) {
        return false;
    }
    out_target = target;
    return true;
}

#endif // _WIN32

} // namespace

ScopedByteSwap::~ScopedByteSwap() noexcept {
    if (!active_ || !target_) {
        return;
    }
    uint8_t* const target = target_;
    const size_t   token  = cleanup_token_;
    const uint8_t  saved  = saved_;
    active_        = false;
    target_        = nullptr;
    cleanup_token_ = kInvalidGuardCleanupToken;
    if (token != kInvalidGuardCleanupToken) {
        pop_guard_cleanup(token);
    }
    restore_byte_cb(reinterpret_cast<uintptr_t>(target), saved);
}

bool ScopedByteSwap::try_apply(uint8_t* target, uint8_t saved, uint8_t desired) noexcept {
    if (active_ || !target || saved == desired) {
        return false;
    }
    if (!ptr_check_cached(target, 1u, true)) {
        return false;
    }
    const size_t token = push_guard_cleanup(
        &restore_byte_cb,
        reinterpret_cast<uintptr_t>(target),
        saved);
    if (token == kInvalidGuardCleanupToken) {
        return false;
    }
    if (!guarded_access([target, desired] { *target = desired; })) {
        pop_guard_cleanup(token);
        return false;
    }
    target_        = target;
    cleanup_token_ = token;
    saved_         = saved;
    active_        = true;
    return true;
}

bool find_passive_tree_class_locations(
    const uint8_t*             code,
    size_t                     code_size,
    PassiveTreeClassLocations& out) noexcept {
    out = PassiveTreeClassLocations{};
    if (!code || code_size < sizeof(kNodeCanAllocatePattern)) {
        return false;
    }
    size_t set_session_off       = 0;
    size_t node_can_allocate_off = 0;
    size_t center_on_start_off   = 0;

    if (find_unique_exact(code, code_size, kSetSessionPattern,
                          sizeof(kSetSessionPattern), set_session_off) != 1u ||
        find_unique_exact(code, code_size, kNodeCanAllocatePattern,
                          sizeof(kNodeCanAllocatePattern), node_can_allocate_off) != 1u ||
        find_unique_exact(code, code_size, kCenterOnStartPattern,
                          sizeof(kCenterOnStartPattern), center_on_start_off) != 1u) {
        return false;
    }
    out.set_session_offset       = set_session_off;
    out.node_can_allocate_offset = node_can_allocate_off;
    out.center_on_start_offset   = center_on_start_off;
    return true;
}

bool verify_target_span_in_range(
    uint64_t    target,
    uint64_t    range_base,
    uint64_t    range_end,
    const char* expected_hex) noexcept {
    if (!expected_hex || range_base >= range_end) {
        return false;
    }
    const size_t hex_len = std::strlen(expected_hex);
    if (hex_len == 0u || (hex_len % 2u) != 0u) {
        return false;
    }
    if (target < range_base || target >= range_end) {
        return false;
    }
    const size_t byte_len = hex_len / 2u;
    return byte_len <= static_cast<size_t>(range_end - target);
}

bool should_reconcile_class_byte(
    uint8_t  player_class_byte,
    uint8_t  passive_class_byte,
    uint32_t char_level) noexcept {
    if (char_level < 1u || char_level > 100u) {
        return false;
    }
    if ((passive_class_byte & 0x1Fu) > 6u) {
        return false;
    }
    return player_class_byte != passive_class_byte;
}

bool install(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    auto& st = patch_state();
    PatchLock guard(st);
    if (st.state == State::Installed) {
        return true;
    }
    if (st.state == State::Dirty) {
        log_safe("WARN",
                 "[PASSIVE_TREE_CLASS] State is Dirty from prior rollback/uninstall; "
                 "skipping reinstall");
        return false;
    }

    const EmbeddedSymbol* gpc_sym = find_symbol_safe(build_id, "components.get_player_class");
    const EmbeddedSymbol* vt_sym  = find_symbol_safe(build_id, "ui.vtable_passive_graph_view");
    if (!gpc_sym || gpc_sym->rva == 0 || !vt_sym || vt_sym->rva == 0) {
        log_safe("INFO",
                 "[PASSIVE_TREE_CLASS] Required symbols unavailable for build %d; skipped",
                 static_cast<int>(build_id));
        return false;
    }

    const uint8_t* text_ptr  = nullptr;
    size_t         text_size = 0;
    if (!locate_text_section(image_base, text_ptr, text_size)) {
        log_safe("WARN", "[PASSIVE_TREE_CLASS] .text section not found; skipped");
        return false;
    }

    const uint64_t text_base = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(text_ptr));
    uint64_t text_end = 0;
    if (!checked_add_u64(text_base, text_size, text_end)) {
        log_safe("WARN", "[PASSIVE_TREE_CLASS] .text range overflow; skipped");
        return false;
    }

    uint64_t gpc_addr = 0;
    uint64_t vtable_addr = 0;
    if (!checked_add_u64(image_base, gpc_sym->rva, gpc_addr) ||
        !checked_add_u64(image_base, vt_sym->rva, vtable_addr)) {
        log_safe("WARN", "[PASSIVE_TREE_CLASS] Symbol address overflow; skipped");
        return false;
    }

    const bool has_gpc_hex = gpc_sym->expected_bytes_hex && gpc_sym->expected_bytes_hex[0] != '\0';
    if (gpc_addr < text_base || gpc_addr >= text_end ||
        (has_gpc_hex &&
         (!verify_target_span_in_range(gpc_addr, text_base, text_end,
                                       gpc_sym->expected_bytes_hex) ||
          verify_memory_bytes(gpc_addr, gpc_sym->expected_bytes_hex) != NM_OK))) {
        log_safe("WARN",
                 "[PASSIVE_TREE_CLASS] components.get_player_class verification failed; skipped");
        return false;
    }

    PassiveTreeClassLocations loc{};
    if (!find_passive_tree_class_locations(text_ptr, text_size, loc)) {
        log_safe("WARN",
                 "[PASSIVE_TREE_CLASS] Non-vtable signature mismatch; skipped (fail-closed)");
        return false;
    }

    uint64_t render_self_addr = 0;
    uint64_t update_node_addr = 0;
    uint64_t has_asc_addr     = 0;
    uint64_t update_asc_addr  = 0;
    if (!resolve_vtable_slot(vtable_addr, kVtblSlotRenderSelf, text_base, text_end,
                             kRenderSelfHex, render_self_addr) ||
        !resolve_vtable_slot(vtable_addr, kVtblSlotUpdateNode, text_base, text_end,
                             kUpdateNodeHex, update_node_addr) ||
        !resolve_vtable_slot(vtable_addr, kVtblSlotHasAscendancyControl, text_base, text_end,
                             kHasAscendancyHex, has_asc_addr) ||
        !resolve_vtable_slot(vtable_addr, kVtblSlotUpdateAscendancyControls, text_base,
                             text_end, kUpdateAscendancyHex, update_asc_addr)) {
        log_safe("WARN",
                 "[PASSIVE_TREE_CLASS] PassiveSkillGraphView vtable slot mismatch; "
                 "skipped (fail-closed)");
        return false;
    }

    // Publish offsets and helper pointer BEFORE linking any hook.
    g_off_world.store(
        lookup_offset_or(build_id, "network.instance_client.world", kInstanceClientWorldOffset),
        std::memory_order_release);
    g_off_local_player.store(
        lookup_offset_or(build_id, "world.client_world.local_player",
                         kClientWorldLocalPlayerOffset),
        std::memory_order_release);
    g_off_char_passive.store(
        lookup_offset_or(build_id, "world.instance_client.char_passive_state",
                         kInstanceClientCharPassiveOff),
        std::memory_order_release);
    g_off_passive_class_byte.store(
        lookup_offset_or(build_id, "world.char_passive.class_byte",
                         kCharPassiveClassByteOffset),
        std::memory_order_release);
    g_off_passive_level.store(
        lookup_offset_or(build_id, "world.char_passive.level", kCharPassiveLevelOffset),
        std::memory_order_release);
    g_off_player_class_byte.store(
        lookup_offset_or(build_id, "components.player_class.class_byte",
                         kPlayerClassComponentByteOffset),
        std::memory_order_release);
    g_get_player_class.store(
        reinterpret_cast<GetPlayerClassFn>(static_cast<uintptr_t>(gpc_addr)),
        std::memory_order_release);

    struct TargetSpec {
        size_t      slot_idx;
        uint64_t    addr;
        const char* expected_hex;
        void*       detour;
        void**      orig_slot;
    };

    const TargetSpec specs[] = {
        {0, text_base + loc.set_session_offset, kSetSessionHex,
         reinterpret_cast<void*>(&detour_set_session), g_orig_set_session.slot()},
        {1, render_self_addr, kRenderSelfHex,
         reinterpret_cast<void*>(&detour_render_self), g_orig_render_self.slot()},
        {2, has_asc_addr, kHasAscendancyHex,
         reinterpret_cast<void*>(&detour_has_ascendancy_control),
         g_orig_has_ascendancy_control.slot()},
        {3, update_asc_addr, kUpdateAscendancyHex,
         reinterpret_cast<void*>(&detour_update_ascendancy_controls),
         g_orig_update_ascendancy_controls.slot()},
        {4, update_node_addr, kUpdateNodeHex,
         reinterpret_cast<void*>(&detour_update_node), g_orig_update_node.slot()},
        {5, text_base + loc.node_can_allocate_offset, kNodeCanAllocateHex,
         reinterpret_cast<void*>(&detour_node_can_allocate), g_orig_node_can_allocate.slot()},
        {6, text_base + loc.center_on_start_offset, kCenterOnStartHex,
         reinterpret_cast<void*>(&detour_center_on_start), g_orig_center_on_start.slot()},
    };

    // Pass body=nullptr so AtlasAscendancyNative can still chain PRE/POST hooks on
    // SetClientInstanceSession (0x98c230) and NodeCanAllocateHighlight (0x993060).
    // Use UntilUnload so late callers always forward safely through retained continuations.
    for (const auto& spec : specs) {
        nm_hook_handle_t handle = NM_HOOK_INVALID;
        const nm_status_t hk_st = hooks.install_inline(
            spec.addr,
            spec.expected_hex,
            spec.detour,
            spec.orig_slot,
            &handle,
            nullptr,
            HookEngine::ContinuationLifetime::UntilUnload);
        if (hk_st != NM_OK || handle == NM_HOOK_INVALID) {
            log_safe("WARN",
                     "[PASSIVE_TREE_CLASS] Failed to hook %s at +0x%llx (status=%d); "
                     "rolling back",
                     st.slots[spec.slot_idx].name,
                     static_cast<unsigned long long>(spec.addr - image_base),
                     static_cast<int>(hk_st));
            (void)remove_all_slots(st, &hooks);
            return false;
        }
        st.slots[spec.slot_idx].handle = handle;
    }

    g_armed.store(true, std::memory_order_release);
    st.state = State::Installed;
    st.installed_flag.store(true, std::memory_order_release);
    log_safe(
        "INFO",
        "[PASSIVE_TREE_CLASS] Installed 7 PassiveSkillGraphView class-reconcile hooks "
        "(setSession=+0x%llx renderSelf=+0x%llx hasAsc=+0x%llx updateAsc=+0x%llx "
        "updateNode=+0x%llx canAlloc=+0x%llx center=+0x%llx)",
        static_cast<unsigned long long>((text_base + loc.set_session_offset) - image_base),
        static_cast<unsigned long long>(render_self_addr - image_base),
        static_cast<unsigned long long>(has_asc_addr - image_base),
        static_cast<unsigned long long>(update_asc_addr - image_base),
        static_cast<unsigned long long>(update_node_addr - image_base),
        static_cast<unsigned long long>((text_base + loc.node_can_allocate_offset) - image_base),
        static_cast<unsigned long long>((text_base + loc.center_on_start_offset) - image_base));
    return true;
#else
    (void)build_id;
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

bool uninstall(HookEngine* hooks) noexcept {
#if defined(_WIN32)
    auto& st = patch_state();
    PatchLock guard(st);
    if (st.state == State::Idle) {
        return true;
    }
    return remove_all_slots(st, hooks);
#else
    (void)hooks;
    return true;
#endif
}

bool is_installed() noexcept {
#if defined(_WIN32)
    return patch_state().installed_flag.load(std::memory_order_acquire);
#else
    return false;
#endif
}

} // namespace nativemods::passive_tree_class_patch
