#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>

namespace nativemods {

class HookEngine;

namespace passive_tree_class_patch {

// Struct field offsets verified across PoE 3.29.3c (327984 / 328126) and 3.29.3d (328228).
inline constexpr size_t kGraphViewSessionOffset         = 0x640u;
inline constexpr size_t kInstanceClientWorldOffset      = 0xc278u;
inline constexpr size_t kClientWorldLocalPlayerOffset   = 0x970u;
inline constexpr size_t kInstanceClientPlayerCompOffset = 0xc810u;
inline constexpr size_t kPlayerCompEntityOffset         = 0x8u;
inline constexpr size_t kInstanceClientCharPassiveOff   = 0xc2e0u;
inline constexpr size_t kCharPassiveClassByteOffset     = 0x268u;
inline constexpr size_t kCharPassiveLevelOffset         = 0x26cu;
inline constexpr size_t kPlayerClassComponentByteOffset = 0x158u;

// PassiveSkillGraphView vtable slots verified against ui.vtable_passive_graph_view
// (0x317f970 on 3.29.3c, 0x317f950 on 3.29.3d).
inline constexpr uint32_t kVtblSlotRenderSelf               = 33u;  // +0x108
inline constexpr uint32_t kVtblSlotUpdateNode               = 114u; // +0x390
inline constexpr uint32_t kVtblSlotHasAscendancyControl     = 118u; // +0x3b0
inline constexpr uint32_t kVtblSlotUpdateAscendancyControls = 119u; // +0x3b8

// Signature match offsets relative to the scanned .text buffer start.
struct PassiveTreeClassLocations {
    size_t set_session_offset       = 0; // PassiveSkillGraphView::SetClientInstanceSession
    size_t node_can_allocate_offset = 0; // PassiveSkillGraphView::NodeCanAllocateHighlight
    size_t center_on_start_offset   = 0; // PassiveSkillGraphView::CenterOnStart
};

// Scans a .text buffer for the exact unique prologues of the 3 non-vtable
// PassiveSkillGraphView functions that read PlayerClassComponent + 0x158.
// Fails closed (returns false) if any signature is missing or ambiguous (>1 match).
bool find_passive_tree_class_locations(
    const uint8_t*             code,
    size_t                     code_size,
    PassiveTreeClassLocations& out) noexcept;

// Checks that [target, target + strlen(expected_hex)/2) lies fully inside [range_base, range_end)
// without integer wraparound, rejecting null, empty, or odd-length hex strings.
bool verify_target_span_in_range(
    uint64_t    target,
    uint64_t    range_base,
    uint64_t    range_end,
    const char* expected_hex) noexcept;

// Returns true iff the character's passive-tree class byte (from S->C 0x0033 CharacterPassives)
// is initialized (level in 1..100, base class in 0..6) and differs from PlayerClassComponent + 0x158.
// Fast no-op (false) for every unswapped character and every re-entrant nested call.
bool should_reconcile_class_byte(
    uint8_t  player_class_byte,
    uint8_t  passive_class_byte,
    uint32_t char_level) noexcept;

// Non-copyable RAII helper that temporarily replaces a single writable byte and restores
// the original value unconditionally on scope exit. Registers a TLS guard cleanup callback
// so Win64 VEH/SEH recovery restores `*target` even when C++ destructors are skipped.
// Uses cached writability + guarded_access intentionally to avoid ~0.5 ms VirtualQuery
// hitches across ~1,300 UpdateNode calls per passive-tree open/refresh.
// Never construct inside a guarded_access lambda.
class ScopedByteSwap {
public:
    ScopedByteSwap() noexcept = default;
    ~ScopedByteSwap() noexcept;

    ScopedByteSwap(const ScopedByteSwap&)            = delete;
    ScopedByteSwap& operator=(const ScopedByteSwap&) = delete;
    ScopedByteSwap(ScopedByteSwap&&)                 = delete;
    ScopedByteSwap& operator=(ScopedByteSwap&&)      = delete;

    // Attempts to write `desired` to `*target`, saving `saved` for restoration on exit or
    // guard recovery. Returns false if target is null, saved == desired, unwritable, or if
    // the TLS guard cleanup stack is full.
    bool try_apply(uint8_t* target, uint8_t saved, uint8_t desired) noexcept;

    bool active() const noexcept { return active_; }

private:
    uint8_t* target_        = nullptr;
    size_t   cleanup_token_ = static_cast<size_t>(-1);
    uint8_t  saved_         = 0;
    bool     active_        = false;
};

// Installs the 7 PassiveSkillGraphView hooks that reconcile PlayerClassComponent + 0x158
// with CharacterPassiveState + 0x268 for the duration of passive-tree UI/ascendancy calls.
// (The separate PassiveScreenBase `.build` planner is out of scope.)
// Idempotent; fails closed and rolls back on any missing/mismatched symbol, vtable slot,
// or pattern. Uses ContinuationLifetime::UntilUnload so late callers always forward safely.
bool install(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept;

// Disarms reconciliation, removes installed hooks, and waits for active calls to drain.
// Returns false (marking state Dirty so reinstall is blocked) if removal or drain fails.
bool uninstall(HookEngine* hooks) noexcept;

bool is_installed() noexcept;

} // namespace passive_tree_class_patch
} // namespace nativemods
