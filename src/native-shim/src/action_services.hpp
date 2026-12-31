#pragma once
#include "nativemods_abi.h"
#include <functional>
#include <vector>

namespace nativemods {
class HookEngine;
namespace actions {
using Word = uintptr_t;
struct Row {
    Word value, owner;
};
struct Key {
    uint16_t hash;
    uint8_t ranged, reserved;
};
struct Factory {
    uint16_t hash;
    uint8_t ranged, reserved[5];
    void* create;
    void* preload;
};
struct FactoryMap {
    const Factory* begin;
    const Factory* end;
};

// The Linux fixture supplies typed stock functions in place of Game.exe trampolines.
using BindSite = std::function<bool(const char* name, void* detour, void** original)>;
void bind_sites(const FactoryMap* map, Word timing_site, const BindSite& bind);
void install(nm_build_id_t build, uint64_t image, HookEngine& hooks, std::vector<nm_hook_handle_t>& handles);
bool in_detour() noexcept;
void quiesce();
bool reset();
// Calls are serialized by the host transition mutex. A failed transition
// leaves admission closed until the next successful retry.
void begin_teardown();
bool try_drain();
void finish_teardown();
// Whether this game build has every hook that poll_events needs.
bool can_capture();
// Backs nm_player_poll_action_events for the given local player Actor component (0 = none yet).
nm_status_t poll_events(Word actor, nm_action_event_t* out, uint32_t capacity, uint32_t* count, uint64_t* dropped);
} // namespace actions
} // namespace nativemods
