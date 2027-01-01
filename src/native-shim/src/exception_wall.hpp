#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>
#include <exception>
#include <string>

namespace nativemods {

// Simulated MSVC C++ exception (0xE06D7363) used in Linux host-side unit tests
// to prove the exception wall isolates game throws identically to Windows SEH.
class SimulatedMsvcException : public std::exception {
public:
    explicit SimulatedMsvcException(std::string msg, uint32_t code = NM_MSVC_CXX_EXCEPTION_CODE)
        : code_(code), message_(std::move(msg)) {}

    uint32_t    code() const noexcept { return code_; }
    const char* what() const noexcept override { return message_.c_str(); }

private:
    uint32_t    code_;
    std::string message_;
};

// Ensures the Win64 VEH exception wall is registered (safe to call outside DllMain; idempotent).
void ensure_exception_wall_installed() noexcept;

// Removes the Win64 VEH handler when no guarded frames are active on any thread.
// When guarded frames are still active and detaching is false, pins this DLL so dynamic
// unload cannot unmap GuardVehHandler. Returns true if no VEH handler remains installed.
bool uninstall_veh_if_safe(bool detaching = false) noexcept;

// Returns true if the Win64 VEH handler is currently registered (unit-test helper).
bool is_veh_installed_for_tests() noexcept;

// Restores the previous Win32 unhandled exception filter if ours is still installed.
// When detaching is true (DllMain DLL_PROCESS_DETACH), latches a permanent tombstone
// so late DeferredInitThread / ensure_exception_wall_installed() calls cannot re-install it.
void uninstall_unhandled_filter(bool detaching = false) noexcept;

// Resets the detach tombstone for unit tests.
void reset_unhandled_filter_detach_for_tests() noexcept;

// Returns count of unguarded first-chance MSVC C++ exceptions (0xE06D7363) observed and
// passed straight through (EXCEPTION_CONTINUE_SEARCH) to the game / CoreCLR.
uint64_t get_msvc_cxx_passthrough_count() noexcept;
// Returns count of C++ exceptions thrown by other modules (CoreCLR, a DLL) inside guarded calls and left to their own handlers.
uint64_t get_foreign_cxx_passthrough_count() noexcept;

using GuardCleanupFn = void (*)(uintptr_t arg0, uint64_t arg1) noexcept;
inline constexpr size_t kInvalidGuardCleanupToken = static_cast<size_t>(-1);

// Registers a zero-allocation thread-local cleanup callback that runs in LIFO order
// if an enclosing invoke_guarded() / invoke_native_guarded() recovers via Win64 VEH/SEH
// without executing C++ destructors. Normal exit must call pop_guard_cleanup(token).
size_t push_guard_cleanup(GuardCleanupFn fn, uintptr_t arg0, uint64_t arg1) noexcept;
void   pop_guard_cleanup(size_t token) noexcept;

nm_status_t invoke_guarded(
    nm_guarded_fn_t      fn,
    void*                context,
    int64_t*             out_result,
    nm_exception_info_t* out_exception);

nm_status_t invoke_native_guarded(
    nm_native_call_desc_t* desc,
    nm_exception_info_t*   out_exception);

using SehFinallyFn = void (*)(void* ctx);

// Runs body(ctx), then cleanup(ctx), also when an exception leaves body. MinGW-w64 runs no destructors for the game's
// exceptions (MSVC C++, SEH), so whatever must be undone after a call into the game goes in cleanup, not in a scope
// guard. Not for a body that an enclosing invoke_guarded() leaves by VEH recovery: see push_guard_cleanup.
void invoke_with_seh_finally(SehFinallyFn body, SehFinallyFn cleanup, void* ctx);

} // namespace nativemods
