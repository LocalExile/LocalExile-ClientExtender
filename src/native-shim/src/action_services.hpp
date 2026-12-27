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
struct TeardownGuard {
    TeardownGuard();
    ~TeardownGuard();
    bool try_drain() const;
    TeardownGuard(const TeardownGuard&) = delete;
    TeardownGuard& operator=(const TeardownGuard&) = delete;
};
} // namespace actions
} // namespace nativemods
