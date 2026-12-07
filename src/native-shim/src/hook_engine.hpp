#pragma once

#include "nativemods_abi.h"

#include <atomic>
#include <chrono>
#include <memory>
#include <cstddef>
#include <cstdint>
#include <mutex>
#include <unordered_map>
#include <utility>
#include <vector>

namespace nativemods {

// Decoded x86-64 instruction metadata for length decoding & RIP-relative relocation.
struct DecodedX64Insn {
    uint8_t length = 0;           // 1..15 bytes, or 0 on invalid/truncated instruction
    bool    has_modrm = false;
    uint8_t modrm_offset = 0;
    uint8_t disp_offset = 0;      // offset of disp32 (RIP-rel) or rel8/rel32 (branch)
    uint8_t disp_size = 0;        // 1 or 4 when is_rip_relative or is_rel_branch
    bool    is_rip_relative = false;
    bool    is_rel_branch = false;
    bool    is_0f = false;
    uint8_t opcode_byte1 = 0;
    uint8_t opcode_byte2 = 0;
};

// Where a hook's original (trampoline) lives when a detour reads it. Pass slot() as out_trampoline/out_original_fn:
// the engine release-stores into it before the hook goes live, and load() is the matching acquire load.
template <typename FnT>
class HookOriginal {
public:
    FnT    load() const noexcept { return reinterpret_cast<FnT>(std::atomic_ref<void*>(raw_).load(std::memory_order_acquire)); }
    void   reset() noexcept { std::atomic_ref<void*>(raw_).store(nullptr, std::memory_order_release); }
    void** slot() noexcept { return &raw_; }

private:
    alignas(std::atomic_ref<void*>::required_alignment) mutable void* raw_ = nullptr;
};

// Test-only fault injection and counters for the prologue rewrite (HookEngine::patch_prologue, Windows).
// Production never sets the fail_* counters; each positive value makes that many next operations fail.
namespace hook_test {
inline std::atomic<int>      fail_protect{0};        // VirtualProtect(RWX) on the target
inline std::atomic<int>      fail_enumeration{0};    // NtGetNextThread ends with an error status
inline std::atomic<int>      fail_thread_context{0}; // GetThreadContext on a frozen thread
inline std::atomic<int>      fail_move_after{-1};    // moving a thread fails once this many were moved (-1: never)
inline std::atomic<uint32_t> hidden_tid{0};          // the thread walk skips this thread, as if created after it
inline std::atomic<uint64_t> threads_relocated{0};   // threads moved out of / back into the rewritten bytes
inline std::atomic<uint64_t> last_freeze_ns{0};      // end of freeze (all suspended) to resume, last rewrite
inline std::atomic<uint32_t> last_frozen_threads{0}; // threads suspended, last rewrite
} // namespace hook_test

// Byte-verified inline x64 detour, vtable slot hook, and multi-mod pre/post chain manager.
class HookEngine {
public:
    HookEngine() = default;
    ~HookEngine();

    HookEngine(const HookEngine&) = delete;
    HookEngine& operator=(const HookEngine&) = delete;

    // *out_trampoline is release-stored before the detour goes live, and only on success: a game thread can enter the
    // detour the moment the jump is linked, so pass the storage the detour reads (e.g. a HookOriginal slot).
    // None of the install/remove functions throw; allocation failures return NM_ERR_ALLOC_FAILED with nothing live.
    // The first inline hook on a target rewrites its prologue with the other threads frozen (see patch_prologue).
    // NM_ERR_INVALID_ARG when the prologue cannot be relocated;
    // NM_ERR_ALLOC_FAILED when the rewrite fails (out of memory, VirtualProtect, a thread that cannot be frozen).
    nm_status_t install_inline(
        uint64_t          target_address,
        const char*       expected_bytes_hex,
        void*             detour_fn,
        void**            out_trampoline,
        nm_hook_handle_t* out_handle) noexcept;

    // Same publish-before-live contract as install_inline.
    nm_status_t install_vtable(
        void*             vtable_address,
        uint32_t          slot_index,
        void*             detour_fn,
        void**            out_original_fn,
        nm_hook_handle_t* out_handle) noexcept;

    nm_status_t install_inline_chain(
        uint64_t                 target_address,
        const char*              expected_bytes_hex,
        nm_hook_phase_t          phase,
        int32_t                  priority,
        nm_hook_chain_callback_t cb,
        void*                    user_data,
        nm_hook_handle_t*        out_handle) noexcept;

    nm_status_t install_vtable_chain(
        void*                    vtable_address,
        uint32_t                 slot_index,
        nm_hook_phase_t          phase,
        int32_t                  priority,
        nm_hook_chain_callback_t cb,
        void*                    user_data,
        nm_hook_handle_t*        out_handle) noexcept;

    nm_status_t remove(nm_hook_handle_t handle) noexcept;
    void        remove_all() noexcept;

    // Diagnostic/test helpers for verifying quiescent reclamation & active_calls tracking.
    uint32_t chain_active_calls(nm_hook_kind_t kind, uint64_t target_address) const;
    size_t   retired_chain_count() const;
    void     sweep_retired_now(bool force_quiescent = true);

    static constexpr size_t kAbsJumpSize = 14; // FF 25 00 00 00 00 <u64 target>

    // Full C++20 x86-64 instruction decoder & length calculator (returns length=0 on invalid/truncated).
    static DecodedX64Insn decode_x64_insn(const uint8_t* code, size_t max_len);

    // Computes whole-instruction stolen length >= min_len. Returns 0 if an invalid instruction is hit!
    static size_t compute_stolen_length(const uint8_t* code, size_t min_len = kAbsJumpSize);

    // Relocates stolen x64 instructions from `orig_base` to `tramp_base` + appends tail jump back.
    static bool relocate_instructions(
        uint64_t              orig_base,
        const uint8_t*        orig_code,
        size_t                stolen_len,
        uint64_t              tramp_base,
        std::vector<uint8_t>& out_bytes,
        std::vector<std::pair<uint16_t, uint16_t>>* out_insn_map = nullptr); // (orig offset, trampoline offset) per insn

    static void* alloc_exec_page(size_t size);
    static void* alloc_exec_near(uint64_t target_address, size_t size);
    static void  free_exec_page(void* ptr, size_t size);
    static void  emit_abs_jmp_x64(uint8_t* dst, uint64_t target);

private:
    struct ChainNode {
        nm_hook_handle_t         handle = NM_HOOK_INVALID;
        int32_t                  priority = 0;
        nm_hook_chain_callback_t cb = nullptr;
        void*                    user_data = nullptr;

        bool operator==(const ChainNode&) const = default;
    };

    struct RawDetourNode {
        nm_hook_handle_t handle = NM_HOOK_INVALID;
        void*            detour_fn = nullptr;
        void*            next_stub = nullptr;      // 16B: FF 25 02 00 00 00 CC CC <u64 next_target>
        size_t           next_stub_size = 0;
    };

    struct Win64RuntimeFunction {
        uint32_t begin_address = 0;
        uint32_t end_address = 0;
        uint32_t unwind_data = 0;
    };

    struct TargetChain {
        nm_hook_kind_t        kind = NM_HOOK_INLINE_DETOUR;
        uint64_t              target_address = 0;
        std::vector<uint8_t>  original_bytes;
        std::vector<std::pair<uint16_t, uint16_t>> insn_map; // stolen insn offset -> trampoline offset
        size_t                relocated_size = 0;
        void*                 trampoline_page = nullptr;
        size_t                trampoline_page_size = 0;
        void*                 original_vtable_fn = nullptr;
        void*                 original_callable = nullptr;

        // 16B indirect entry stub for inline hooks: FF 25 00 00 00 00 <u64 entry_target>
        void*                 head_stub_page = nullptr;
        size_t                head_stub_size = 0;

        void*                 dispatcher_page = nullptr;
        size_t                dispatcher_size = 0;
        void*                 eh_frame_fde = nullptr;
        Win64RuntimeFunction  win64_rt_fn{};
        bool                  win64_rt_registered = false;

        std::vector<RawDetourNode> raw_detours; // Ordered from head (back) to tail (front)
        std::vector<ChainNode>     pre_hooks;
        std::vector<ChainNode>     post_hooks;

        std::mutex                 chain_mutex;
        std::atomic<uint32_t>      active_calls{0};

        // Read-only copies of pre_hooks/post_hooks that dispatch reads without locking
        // or allocating. Republished under chain_mutex after every change; old copies
        // are kept until the chain itself is freed, so an in-flight call never sees a
        // freed list (installs and removals are rare, so this stays small).
        std::atomic<const std::vector<ChainNode>*>            pre_view{nullptr};
        std::atomic<const std::vector<ChainNode>*>            post_view{nullptr};
        std::vector<std::unique_ptr<const std::vector<ChainNode>>> views;
    };

    static void publish_views_locked(TargetChain* chain);

    struct HandleLocation {
        nm_hook_kind_t kind = NM_HOOK_INLINE_DETOUR;
        uint64_t       target_address = 0;
        enum SubKind { RawDetour, PreHook, PostHook } sub_kind = RawDetour;
    };

    struct RetiredChain {
        TargetChain*                          chain = nullptr;
        std::chrono::steady_clock::time_point retired_at{};
    };

    struct RetiredStub {
        void*                                 ptr = nullptr;
        size_t                                size = 0;
        std::chrono::steady_clock::time_point retired_at{};
    };

    nm_status_t install_raw_locked(TargetChain* chain, nm_hook_kind_t kind, uint64_t target_key, void* detour_fn,
                                   void** out_trampoline, nm_hook_handle_t* out_handle);
    nm_status_t install_chain_locked(TargetChain* chain, nm_hook_kind_t kind, uint64_t target_key,
                                     nm_hook_phase_t phase, int32_t priority, nm_hook_chain_callback_t cb,
                                     void* user_data, nm_hook_handle_t* out_handle);
    nm_status_t remove_locked(nm_hook_handle_t handle);
    // Unpatches and retires a chain that has no hooks left (used by remove and by failed installs).
    void        retire_empty_chain_locked(TargetChain* chain);

    static uint64_t make_chain_key(nm_hook_kind_t kind, uint64_t target_address);
    static bool     write_protected_memory(void* dst, const void* src, size_t len);
    // Rewrites the inline target's prologue with every other thread suspended, moving threads out of the rewritten
    // bytes (into the trampoline when installing, back to the original when restoring). Returns false, with no thread
    // moved and the bytes unchanged, if any step fails: VirtualProtect, allocation, a thread that cannot be opened
    // (access denied), suspended (unless it is terminating) or inspected; the reason is logged. A thread created while
    // the others are being frozen is frozen too if it is in the kernel's last thread list; one created after that
    // (from another process, or finished by a thread caught inside NtCreateThreadEx) is not, but it starts far from
    // the target. Only instruction pointers are relocated, never return addresses: a thread
    // that is inside a call made from the overwritten bytes (a call in the first 14 bytes of the target) at the
    // moment of the rewrite returns into the new jump (install) or into the retired trampoline, which is freed after
    // its grace period (removal). Pre-existing limit, shared with MinHook. It also cannot rule out a deadlock with
    // another in-process hooking library (e.g. MinHook in an overlay) freezing threads at the same moment.
    static bool     patch_prologue(const TargetChain* chain, const uint8_t* bytes, bool installing) noexcept;
    static void*    build_dispatcher_stub(TargetChain* chain, size_t& out_size);
    static void     dispatch_chain_body(TargetChain* chain, nm_hook_context_t* ctx);
    static void     dispatch_pre(TargetChain* chain, nm_hook_context_t* ctx);
    static void     dispatch_post(TargetChain* chain, nm_hook_context_t* ctx);
    static void     emit_aligned_indirect_jmp_x64(uint8_t* dst, uint64_t target);
    static void     update_indirect_slot(void* stub16, uint64_t target);

    TargetChain* get_or_create_inline_chain_locked(
        uint64_t    target_address,
        const char* expected_bytes_hex,
        nm_status_t& out_status);
    TargetChain* get_or_create_vtable_chain_locked(
        void*       vtable_address,
        uint32_t    slot_index,
        nm_status_t& out_status);
    void relink_chain_locked(TargetChain* chain);
    void sweep_retired_chains_locked(bool force_quiescent = false);
    void sweep_retired_stubs_locked(bool force_quiescent = false);
    void free_chain_pages(TargetChain* chain);

    mutable std::mutex                                 mutex_;
    nm_hook_handle_t                                   next_handle_ = 1;
    std::unordered_map<uint64_t, TargetChain*>         chains_; // key = target_address ^ kind tag
    std::unordered_map<nm_hook_handle_t, HandleLocation> handles_;
    std::vector<RetiredChain>                          retired_chains_;
    std::vector<RetiredStub>                           retired_stubs_;
};

} // namespace nativemods
