#pragma once

#include <atomic>
#include <cstdint>

namespace nativemods {

class HookEngine;

// XInput throttle: the client polls XInputGetState for all four pads every frame. With no pad attached each call
// re-enumerates devices (27-84 us, ~0.15-0.2 ms of main thread per frame). A slot that answered "not connected"
// answers that from a cache for kXInputRecheckMs, then is asked again, so a pad plugged in later is found within a
// second. Connected pads and other errors always reach the real function. Opt out with LECE_XINPUT_THROTTLE=0 (or false/off).
inline constexpr uint32_t kXInputErrorNotConnected = 1167; // ERROR_DEVICE_NOT_CONNECTED
inline constexpr uint64_t kXInputRecheckMs = 1000;

using XInputGetStateFn = uint32_t (*)(uint32_t user_index, void* state);

class XInputThrottle {
public:
    // Answers for one call at now_ms: from the cache, or by calling real (and caching a "not connected" answer).
    uint32_t get_state(uint32_t user_index, void* state, uint64_t now_ms, XInputGetStateFn real);
    void reset();

private:
    std::atomic<uint64_t> recheck_at_[4]{}; // 0: ask the real function
};

// Hooks XInputGetState in xinput1_4.dll (loaded here if the game has not yet). Returns true when the hook is live.
bool xinput_throttle_install(HookEngine& hooks);
bool xinput_throttle_enabled_by_env();
uint64_t xinput_throttle_real_calls_for_test(); // calls the hook passed on to the real export

} // namespace nativemods
