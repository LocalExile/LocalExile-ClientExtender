#include "virtual_focus.hpp"

#if defined(_WIN32)
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <vector>

namespace nativemods::overlay {
namespace {

std::mutex g_vf_mutex;
// The wrappers answer with the game window only while g_vf_on; otherwise they forward to the saved original, so a
// slot we could not restore (re-hooked by someone else) or a thread already inside a wrapper stays correct.
std::atomic<bool> g_vf_on{false};
std::atomic<HWND> g_vf_hwnd{nullptr};

enum RedirectId { kGetForeground, kGetActive, kGetFocus, kSetForeground, kRedirectCount };
std::atomic<void*> g_orig[kRedirectCount]{};

struct PatchedSlot {
    void** slot;
    void* orig;
    void* ours;
};
std::vector<PatchedSlot> g_vf_slots;

using GetWindowFn = HWND(WINAPI*)();
using SetForegroundFn = BOOL(WINAPI*)(HWND);

HWND forward_get(RedirectId id) {
    auto* fn = reinterpret_cast<GetWindowFn>(g_orig[id].load(std::memory_order_acquire));
    return fn ? fn() : nullptr;
}

HWND WINAPI vf_get_foreground_window() {
    return g_vf_on.load(std::memory_order_acquire) ? g_vf_hwnd.load(std::memory_order_acquire) : forward_get(kGetForeground);
}
HWND WINAPI vf_get_active_window() {
    return g_vf_on.load(std::memory_order_acquire) ? g_vf_hwnd.load(std::memory_order_acquire) : forward_get(kGetActive);
}
HWND WINAPI vf_get_focus() {
    return g_vf_on.load(std::memory_order_acquire) ? g_vf_hwnd.load(std::memory_order_acquire) : forward_get(kGetFocus);
}
BOOL WINAPI vf_set_foreground_window(HWND hwnd) {
    if (g_vf_on.load(std::memory_order_acquire)) return TRUE; // the game must never take the user's real focus
    auto* fn = reinterpret_cast<SetForegroundFn>(g_orig[kSetForeground].load(std::memory_order_acquire));
    return fn ? fn(hwnd) : FALSE;
}

struct Redirect {
    const char* name;
    void* wrapper;
};

const Redirect kRedirects[kRedirectCount] = {
    {"GetForegroundWindow", reinterpret_cast<void*>(&vf_get_foreground_window)},
    {"GetActiveWindow", reinterpret_cast<void*>(&vf_get_active_window)},
    {"GetFocus", reinterpret_cast<void*>(&vf_get_focus)},
    {"SetForegroundWindow", reinterpret_cast<void*>(&vf_set_foreground_window)},
};

bool store_slot(void** slot, void* value) {
    // Keep execute permission if the import table shares a page with code (merged sections).
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(slot, &mbi, sizeof(mbi))) return false;
    const DWORD exec = PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    DWORD old_prot = 0;
    if (!VirtualProtect(slot, sizeof(void*), (mbi.Protect & exec) ? PAGE_EXECUTE_READWRITE : PAGE_READWRITE, &old_prot)) {
        return false;
    }
    std::atomic_ref<void*>(*slot).store(value, std::memory_order_release);
    DWORD ignored = 0;
    VirtualProtect(slot, sizeof(void*), old_prot, &ignored);
    return true;
}

void pin_self_once() {
    static std::once_flag once;
    std::call_once(once, []() {
        HMODULE self = nullptr;
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                           reinterpret_cast<LPCWSTR>(&vf_get_focus), &self);
    });
}

bool already_patched(void** slot) {
    return std::any_of(g_vf_slots.begin(), g_vf_slots.end(), [&](const PatchedSlot& p) { return p.slot == slot; });
}

} // namespace

std::size_t virtual_focus_enable(void* module, void* hwnd) {
    if (!module || !hwnd) return 0;
    std::lock_guard<std::mutex> lock(g_vf_mutex);

    const auto base = reinterpret_cast<uintptr_t>(module);
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0) return 0;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(base + static_cast<size_t>(dos->e_lfanew));
    if (nt->Signature != IMAGE_NT_SIGNATURE) return 0;
    if (nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return 0;
    if (nt->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_IMPORT) return 0;
    const uint32_t image_size = nt->OptionalHeader.SizeOfImage;
    const IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];

    if (dir.VirtualAddress != 0 && dir.Size != 0 && dir.VirtualAddress < image_size) {
        const auto* desc = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
        for (; desc->Name != 0; ++desc) {
            if (desc->Name >= image_size) break;
            if (_stricmp(reinterpret_cast<const char*>(base + desc->Name), "user32.dll") != 0) continue;
            // OriginalFirstThunk (INT) holds RVAs to IMAGE_IMPORT_BY_NAME; in a loaded PE image, FirstThunk (IAT)
            // has already been overwritten by the loader with resolved 64-bit VAs, so never fall back to it.
            if (desc->OriginalFirstThunk == 0 || desc->FirstThunk == 0) continue;
            if (desc->OriginalFirstThunk >= image_size || desc->FirstThunk >= image_size) continue;
            const auto* name_thunk = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + desc->OriginalFirstThunk);
            auto* iat_thunk = reinterpret_cast<IMAGE_THUNK_DATA64*>(base + desc->FirstThunk);
            for (; name_thunk->u1.AddressOfData != 0; ++name_thunk, ++iat_thunk) {
                if (IMAGE_SNAP_BY_ORDINAL64(name_thunk->u1.Ordinal)) continue;
                if (name_thunk->u1.AddressOfData >= image_size) continue;
                const auto* ibn = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + name_thunk->u1.AddressOfData);
                for (int i = 0; i < kRedirectCount; ++i) {
                    const Redirect& r = kRedirects[i];
                    if (std::strcmp(reinterpret_cast<const char*>(ibn->Name), r.name) != 0) continue;
                    auto** slot = reinterpret_cast<void**>(&iat_thunk->u1.Function);
                    void* cur = *slot;
                    if (cur == r.wrapper || already_patched(slot)) break;
                    // Wrappers forward to the user32 export itself, never to whatever sat in the slot (which could be
                    // someone's hook that is later removed). Published before the slot store.
                    if (!g_orig[i].load(std::memory_order_acquire)) {
                        void* real = reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"user32.dll"), r.name));
                        if (!real) break;
                        g_orig[i].store(real, std::memory_order_release);
                    }
                    pin_self_once();
                    if (store_slot(slot, r.wrapper)) g_vf_slots.push_back(PatchedSlot{slot, cur, r.wrapper});
                    break;
                }
            }
        }
    }
    if (g_vf_slots.empty()) return 0;
    g_vf_hwnd.store(static_cast<HWND>(hwnd), std::memory_order_release);
    g_vf_on.store(true, std::memory_order_release);
    return g_vf_slots.size();
}

std::size_t virtual_focus_disable() {
    std::lock_guard<std::mutex> lock(g_vf_mutex);
    g_vf_on.store(false, std::memory_order_release); // first: from here every wrapper forwards to the real function
    std::size_t restored = 0;
    std::vector<PatchedSlot> kept;
    for (const PatchedSlot& p : g_vf_slots) {
        // A slot someone patched after us stays (restoring would drop their hook); our wrapper behind it forwards.
        if (std::atomic_ref<void*>(*p.slot).load(std::memory_order_acquire) == p.ours && store_slot(p.slot, p.orig)) {
            ++restored;
        } else {
            kept.push_back(p);
        }
    }
    g_vf_slots = std::move(kept);
    return restored;
}

bool virtual_focus_active() { return g_vf_on.load(std::memory_order_acquire); }

void* virtual_focus_window() {
    return g_vf_on.load(std::memory_order_acquire) ? g_vf_hwnd.load(std::memory_order_acquire) : nullptr;
}

bool virtual_focus_filter_message(void* hwnd, unsigned msg, std::uintptr_t* wparam) {
    if (!g_vf_on.load(std::memory_order_acquire) || static_cast<HWND>(hwnd) != g_vf_hwnd.load(std::memory_order_acquire)) {
        return false;
    }
    switch (msg) {
        case WM_ACTIVATEAPP:
            *wparam = TRUE;
            return false;
        case WM_ACTIVATE:
            // Swallowed, not rewritten: DefWindowProc would answer WA_ACTIVE with SetFocus during the real deactivation.
            return LOWORD(*wparam) == WA_INACTIVE;
        case WM_KILLFOCUS:
            return true;
        default:
            return false;
    }
}

void virtual_focus_window_destroyed(void* hwnd) {
    if (static_cast<HWND>(hwnd) == g_vf_hwnd.load(std::memory_order_acquire) && virtual_focus_active()) {
        virtual_focus_disable();
    }
}

} // namespace nativemods::overlay

#else

namespace nativemods::overlay {
std::size_t virtual_focus_enable(void*, void*) { return 0; }
std::size_t virtual_focus_disable() { return 0; }
bool virtual_focus_active() { return false; }
void* virtual_focus_window() { return nullptr; }
bool virtual_focus_filter_message(void*, unsigned, std::uintptr_t*) { return false; }
void virtual_focus_window_destroyed(void*) {}
} // namespace nativemods::overlay

#endif
