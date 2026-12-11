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

std::atomic<uint64_t> g_real_calls{0};

uint32_t call_real(uint32_t user_index, void* state) {
    g_real_calls.fetch_add(1, std::memory_order_relaxed);
    return g_real.load()(user_index, state);
}

DWORD WINAPI xinput_get_state_detour(DWORD user_index, void* state) {
    return g_throttle.get_state(user_index, state, GetTickCount64(), &call_real);
}

} // namespace

bool xinput_throttle_install(HookEngine& hooks) {
    // Hook the copy the game uses if it is already loaded (it may come from somewhere other than System32); else load
    // the System32 one, which is what the game's own LoadLibrary finds. Pinned either way, so the patched code is never
    // unloaded under the hook.
    HMODULE m = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN, L"xinput1_4.dll", &m)) {
        m = LoadLibraryExW(L"xinput1_4.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    }
    if (!m) {
        logger_logf("INFO", "[XINPUT] xinput1_4.dll not available (%lu); throttle off", GetLastError());
        return false;
    }
    void* target = reinterpret_cast<void*>(GetProcAddress(m, "XInputGetState"));
    if (!target) {
        logger_logf("WARN", "[XINPUT] XInputGetState export missing; throttle off");
        return false;
    }
    g_throttle.reset();
    nm_hook_handle_t handle = NM_HOOK_INVALID;
    const nm_status_t st = hooks.install_inline(reinterpret_cast<uint64_t>(target), nullptr,
                                                reinterpret_cast<void*>(&xinput_get_state_detour), g_real.slot(), &handle);
    if (st != NM_OK || !g_real.load()) {
        logger_logf("WARN", "[XINPUT] XInputGetState hook failed (status=%d); throttle off", static_cast<int>(st));
        return false;
    }
    char path[MAX_PATH] = {};
    GetModuleFileNameA(m, path, MAX_PATH);
    logger_logf("INFO", "[XINPUT] XInputGetState throttle on in %s (not-connected pads rechecked every %llu ms; "
                "LECE_XINPUT_THROTTLE=0 turns it off)", path, static_cast<unsigned long long>(kXInputRecheckMs));
    return true;
}

uint64_t xinput_throttle_real_calls_for_test() { return g_real_calls.load(std::memory_order_relaxed); }
#else
bool xinput_throttle_install(HookEngine&) { return false; }
uint64_t xinput_throttle_real_calls_for_test() { return 0; }
#endif

} // namespace nativemods
