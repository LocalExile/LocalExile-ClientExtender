#include "xinput_throttle.hpp"

#include "hook_engine.hpp"
#include "shim_logger.hpp"

#if defined(_WIN32)
#include <windows.h>
#endif

namespace nativemods {

uint32_t XInputThrottle::get_state(uint32_t user_index, void* state, uint64_t now_ms, XInputGetStateFn real) {
    if (user_index >= 4) return real(user_index, state);
    std::atomic<uint64_t>& at = recheck_at_[user_index];
    if (now_ms < at.load(std::memory_order_relaxed)) return kXInputErrorNotConnected;
    const uint32_t r = real(user_index, state);
    at.store(r == kXInputErrorNotConnected ? now_ms + kXInputRecheckMs : 0, std::memory_order_relaxed);
    return r;
}

void XInputThrottle::reset() {
    for (auto& at : recheck_at_) at.store(0, std::memory_order_relaxed);
}

bool xinput_throttle_enabled_by_env() {
#if defined(_WIN32)
    wchar_t v[8] = {};
    const DWORD n = GetEnvironmentVariableW(L"LECE_XINPUT_THROTTLE", v, 8);
    if (n == 0 || n >= 8) return true;
    return !(lstrcmpiW(v, L"0") == 0 || lstrcmpiW(v, L"false") == 0 || lstrcmpiW(v, L"off") == 0);
#else
    return false;
#endif
}

#if defined(_WIN32)
namespace {

XInputThrottle g_throttle;
HookOriginal<DWORD(WINAPI*)(DWORD, void*)> g_real;

uint32_t call_real(uint32_t user_index, void* state) { return g_real.load()(user_index, state); }

DWORD WINAPI xinput_get_state_detour(DWORD user_index, void* state) {
    return g_throttle.get_state(user_index, state, GetTickCount64(), &call_real);
}

} // namespace

bool xinput_throttle_install(HookEngine& hooks) {
    // The game loads this DLL itself (LoadLibrary + GetProcAddress); loading it first lets the hook be in place
    // whenever the game resolves XInputGetState. System32 only, like the game's own load.
    HMODULE m = LoadLibraryExW(L"xinput1_4.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!m) {
        logger_logf("INFO", "[XINPUT] xinput1_4.dll not available (%lu); throttle off", GetLastError());
        return false;
    }
    void* target = reinterpret_cast<void*>(GetProcAddress(m, "XInputGetState"));
    if (!target) {
        logger_logf("WARN", "[XINPUT] XInputGetState export missing; throttle off");
        return false;
    }
    nm_hook_handle_t handle = NM_HOOK_INVALID;
    const nm_status_t st = hooks.install_inline(reinterpret_cast<uint64_t>(target), nullptr,
                                                reinterpret_cast<void*>(&xinput_get_state_detour), g_real.slot(), &handle);
    if (st != NM_OK || !g_real.load()) {
        logger_logf("WARN", "[XINPUT] XInputGetState hook failed (status=%d); throttle off", static_cast<int>(st));
        return false;
    }
    logger_logf("INFO", "[XINPUT] XInputGetState throttle on (not-connected pads rechecked every %llu ms; "
                "LECE_XINPUT_THROTTLE=0 turns it off)", static_cast<unsigned long long>(kXInputRecheckMs));
    return true;
}
#else
bool xinput_throttle_install(HookEngine&) { return false; }
#endif

} // namespace nativemods
