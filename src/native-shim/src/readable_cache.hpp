#pragma once
// Cached "is this memory readable" check for the services that read game state every frame.
//
// VirtualQuery is a system call, and a slow one in the game: it measures the whole region, and the game's heap regions
// are large, so one call took 0.3-0.6 ms (3.29.3d, measured). Game objects live in a few large committed regions, so
// each thread keeps the last regions it was told are readable and answers from them for a few seconds. Each entry gets
// its own expiry (kValidMs plus a spread from its address): with one shared expiry, every region learnt in the same
// frame went stale together and was re-queried in one frame, a hitch of tens of ms every kValidMs. A region released
// within that window still passes: the read then faults, as it could before between VirtualQuery and the read, so the
// services read inside invoke_guarded.

#include <cstddef>
#include <cstdint>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace nativemods {

inline bool ptr_readable_cached(const void* p, size_t len) noexcept {
    if (!p || len == 0) return false;
#if defined(_WIN32)
    struct Region {
        uintptr_t lo;
        uintptr_t hi;
        uint64_t  expires;
    };
    constexpr size_t kRegions = 128;
    constexpr uint64_t kValidMs = 5000;
    constexpr uint64_t kSpreadMs = 3000;
    thread_local Region regions[kRegions] = {};
    thread_local size_t next = 0;

    const uintptr_t start = reinterpret_cast<uintptr_t>(p);
    const uintptr_t end = start + len;
    if (end < start) return false;
    const uint64_t now = GetTickCount64();
    size_t slot = kRegions;
    for (size_t i = 0; i < kRegions; ++i) {
        const Region& r = regions[i];
        if (r.expires == 0 || start < r.lo || end > r.hi) continue;
        if (now < r.expires) return true;
        slot = i; // stale: re-query and refresh this entry in place
    }

    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(p, &mbi, sizeof(mbi)) == 0) return false;
    if (mbi.State != MEM_COMMIT) return false;
    const DWORD prot = mbi.Protect & 0xFFu;
    if (prot == PAGE_NOACCESS || (mbi.Protect & PAGE_GUARD) != 0) return false;
    const uintptr_t lo = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
    const uintptr_t hi = lo + mbi.RegionSize;
    const uint64_t spread = static_cast<uint64_t>((lo >> 16) * 0x9E3779B97F4A7C15ull >> 32) % kSpreadMs;
    if (slot == kRegions) {
        slot = next;
        next = (next + 1) % kRegions;
    }
    regions[slot] = Region{lo, hi, now + kValidMs + spread};
    return end <= hi;
#else
    (void)p;
    (void)len;
    return true;
#endif
}

} // namespace nativemods
