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

#include "exception_wall.hpp"

#include <cstddef>
#include <cstdint>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#endif

namespace nativemods {

inline bool ptr_check_cached(const void* p, size_t len, bool require_writable) noexcept {
    if (!p || len == 0) return false;
#if defined(_WIN32)
    struct Region {
        uintptr_t lo;
        uintptr_t hi;
        uint64_t  expires;
        bool      writable;
    };
    constexpr size_t kRegions = 128;
    constexpr uint64_t kValidMs = 5000;
    constexpr uint64_t kSpreadMs = 3000;
    thread_local Region regions[kRegions] = {};
    thread_local size_t next = 0;

    uintptr_t start = reinterpret_cast<uintptr_t>(p);
    const uintptr_t end = start + len;
    if (end < start) return false;
    const uint64_t now = GetTickCount64();
    while (start < end) {
        const uintptr_t before = start;
        size_t slot = kRegions;
        for (size_t i = 0; i < kRegions; ++i) {
            const Region& r = regions[i];
            if (r.expires == 0 || start < r.lo || start >= r.hi) continue;
            if (now < r.expires) {
                if (require_writable && !r.writable) return false;
                start = r.hi;
                break;
            }
            slot = i; // stale: re-query and refresh this entry in place
        }

        if (start != before) continue;
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(reinterpret_cast<const void*>(start), &mbi, sizeof(mbi)) == 0) return false;
        if (mbi.State != MEM_COMMIT || (mbi.Protect & PAGE_GUARD) != 0) return false;
        const DWORD prot = mbi.Protect & 0xFFu;
        const bool writable = prot == PAGE_READWRITE || prot == PAGE_WRITECOPY ||
                              prot == PAGE_EXECUTE_READWRITE || prot == PAGE_EXECUTE_WRITECOPY;
        const bool readable = writable || prot == PAGE_READONLY || prot == PAGE_EXECUTE_READ;
        if (!readable) return false;
        const uintptr_t lo = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
        const uintptr_t hi = lo + mbi.RegionSize;
        if (hi <= start) return false;
        const uint64_t spread = static_cast<uint64_t>((lo >> 16) * 0x9E3779B97F4A7C15ull >> 32) % kSpreadMs;
        if (slot == kRegions) {
            slot = next;
            next = (next + 1) % kRegions;
        }
        regions[slot] = Region{lo, hi, now + kValidMs + spread, writable};
        if (require_writable && !writable) return false;
        start = hi;
    }
    return true;
#else
    (void)p;
    (void)len;
    (void)require_writable;
    return true;
#endif
}

inline bool ptr_readable_cached(const void* p, size_t len) noexcept {
    return ptr_check_cached(p, len, false);
}

#if defined(NATIVEMODS_SHIM_STATIC)
inline bool ptr_writable_cached(const void* p, size_t len) noexcept {
    return ptr_check_cached(p, len, true);
}
#endif

#if defined(_WIN32)
inline bool ptr_writable(const void* ptr, size_t len) noexcept {
    if (!ptr || len == 0) return false;
    uintptr_t at = reinterpret_cast<uintptr_t>(ptr);
    const uintptr_t end = at + len;
    if (end < at) return false;
    while (at < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (!VirtualQuery(reinterpret_cast<const void*>(at), &mbi, sizeof(mbi)) ||
            mbi.State != MEM_COMMIT || (mbi.Protect & PAGE_GUARD) ||
            !(mbi.Protect & (PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY))) {
            return false;
        }
        const auto next = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
        if (next <= at) return false;
        at = next;
    }
    return true;
}
#endif

// Keep locks and cleanup scopes outside the callback: VEH recovery skips unwinding.
template <typename Fn>
bool guarded_access(Fn fn) noexcept {
    return invoke_guarded([](void* ctx) -> int64_t {
        (*static_cast<Fn*>(ctx))();
        return 0;
    }, &fn, nullptr, nullptr) == NM_OK;
}

} // namespace nativemods
