#include "live_audio.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "overlay_and_channels.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <limits>
#include <vector>

#if defined(_WIN32)
#  include <cstdio>
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#endif

namespace nativemods {

namespace {

float clamp_volume(float v) {
    if (!std::isfinite(v) || v < 0.0f) return 0.0f;
    if (v > 1.0f) return 1.0f;
    return v;
}

#if defined(_WIN32)
void log_nothrow(const char* level, const char* msg) noexcept {
    try {
        logger_logf(level, "%s", msg);
    } catch (...) {
    }
}
#endif

void logf_nothrow(const char* level, const char* fmt, ...) noexcept {
    char buf[512];
    va_list args;
    va_start(args, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, args);
    va_end(args);
    if (n <= 0) return;
    try {
        logger_logf(level, "%s", buf);
    } catch (...) {
    }
}

// proceed (when given) is asked before every native call, so a retired capture session starts no new one.
bool read_slider(void* studio_system, const char* path, void** cached_vca,
                 LiveAudioManager::StudioGetVcaFn get_vca, LiveAudioManager::StudioVcaGetVolumeFn get_volume,
                 float* out, bool (*proceed)(uint64_t), uint64_t generation) {
    for (int attempt = 0; attempt < 2; ++attempt) {
        if (!*cached_vca) {
            void* vca = nullptr;
            if (proceed && !proceed(generation)) return false;
            if (get_vca(studio_system, path, &vca) != 0 || !vca) return false;
            *cached_vca = vca;
        }
        float volume = 1.0f;
        float final_volume = 1.0f;
        if (proceed && !proceed(generation)) return false;
        if (get_volume(*cached_vca, &volume, &final_volume) == 0 && std::isfinite(volume)) {
            *out = clamp_volume(volume);
            return true;
        }
        *cached_vca = nullptr; // a stale handle (banks reloaded): look it up once more
    }
    return false;
}

#if defined(_WIN32)
// Exact FMOD Core 2.03 constants verified against PoE 3.29.3d's shipped fmod.dll:
//   FMOD_System_Create checks (headerversion - 0x00020300u) <= 0xFFu
//   FMOD_System_CreateSound checks exinfo->cbsize <= 0xE0 (224 bytes) & multiple of 4
constexpr uint32_t kFmodVersion203       = 0x00020300u;
constexpr uint32_t kFmodModeLoopOff         = 0x00000001u;
constexpr uint32_t kFmodModeLoopNormal      = 0x00000002u;
constexpr uint32_t kFmodMode2D              = 0x00000008u;
constexpr uint32_t kFmodMode3D              = 0x00000010u;
constexpr uint32_t kFmodModeCreateSample    = 0x00000020u;
constexpr uint32_t kFmodModeOpenMemory      = 0x00000800u;
constexpr uint32_t kFmodMode3DLinearRolloff = 0x00200000u;

struct FmodVec3 {
    float x;
    float y;
    float z;
};

struct FmodCreateSoundExInfo203 {
    int32_t  cbsize;
    uint32_t length;
    uint8_t  reserved[224 - 8];
};
static_assert(sizeof(FmodCreateSoundExInfo203) == 224, "FMOD 2.03 x64 FMOD_CREATESOUNDEXINFO must be 0xE0 bytes");

using FmodSystemCreateFn              = int32_t(NM_CALL*)(void** system, uint32_t header_version);
using FmodSystemSetOutputFn           = LiveAudioManager::FmodSystemSetOutputFn;
using FmodSystemInitFn                = LiveAudioManager::FmodSystemInitFn;
using FmodSystemUpdateFn              = int32_t(NM_CALL*)(void* system);
using FmodSystemReleaseFn             = int32_t(NM_CALL*)(void* system);
using FmodSystemCreateSoundFn         = int32_t(NM_CALL*)(void* system, const char* name_or_data, uint32_t mode, FmodCreateSoundExInfo203* exinfo, void** out_sound);
using FmodSystemPlaySoundFn           = int32_t(NM_CALL*)(void* system, void* sound, void* channel_group, int32_t paused, void** out_channel);
using FmodSystemSet3DSettingsFn       = int32_t(NM_CALL*)(void* system, float doppler_scale, float distance_factor, float rolloff_scale);
using FmodSystemSet3DListenerAttrFn   = int32_t(NM_CALL*)(void* system, int32_t listener, const FmodVec3* pos, const FmodVec3* vel, const FmodVec3* fwd, const FmodVec3* up);
using FmodSoundSetLoopCountFn         = int32_t(NM_CALL*)(void* sound, int32_t loop_count);
using FmodSoundSet3DMinMaxDistFn      = int32_t(NM_CALL*)(void* sound, float min_dist, float max_dist);
using FmodSoundReleaseFn              = int32_t(NM_CALL*)(void* sound);
using FmodChannelSetVolumeFn          = int32_t(NM_CALL*)(void* channel, float volume);
using FmodChannelSetPausedFn          = int32_t(NM_CALL*)(void* channel, int32_t paused);
using FmodChannelSet3DAttrFn          = int32_t(NM_CALL*)(void* channel, const FmodVec3* pos, const FmodVec3* vel);
using FmodChannelSet3DMinMaxDistFn    = int32_t(NM_CALL*)(void* channel, float min_dist, float max_dist);
using FmodChannelStopFn               = int32_t(NM_CALL*)(void* channel);
using FmodChannelIsPlayingFn          = int32_t(NM_CALL*)(void* channel, int32_t* out_is_playing);
using FmodSystemGetMasterGroupFn      = int32_t(NM_CALL*)(void* system, void** out_group);
using FmodChannelGroupSetVolumeFn     = int32_t(NM_CALL*)(void* group, float volume);

struct FmodApi {
    FmodSystemCreateFn            System_Create = nullptr;
    FmodSystemSetOutputFn         System_SetOutput = nullptr;
    FmodSystemInitFn              System_Init = nullptr;
    FmodSystemUpdateFn            System_Update = nullptr;
    FmodSystemReleaseFn           System_Release = nullptr;
    FmodSystemCreateSoundFn       System_CreateSound = nullptr;
    FmodSystemPlaySoundFn         System_PlaySound = nullptr;
    FmodSystemSet3DSettingsFn     System_Set3DSettings = nullptr;
    FmodSystemSet3DListenerAttrFn System_Set3DListenerAttributes = nullptr;
    FmodSoundSetLoopCountFn       Sound_SetLoopCount = nullptr;
    FmodSoundSet3DMinMaxDistFn    Sound_Set3DMinMaxDistance = nullptr;
    FmodSoundReleaseFn            Sound_Release = nullptr;
    FmodChannelSetVolumeFn        Channel_SetVolume = nullptr;
    FmodChannelSetPausedFn        Channel_SetPaused = nullptr;
    std::atomic<FmodChannelSet3DAttrFn> Channel_Set3DAttributes{nullptr};
    std::atomic<FmodChannelSet3DAttrFn> real_Channel_Set3DAttributes{nullptr};
    std::atomic<bool> Channel_Set3DAttributes_is_override{false};
    std::atomic<FmodChannelSet3DMinMaxDistFn> Channel_Set3DMinMaxDistance{nullptr};
    std::atomic<FmodChannelSet3DMinMaxDistFn> real_Channel_Set3DMinMaxDistance{nullptr};
    std::atomic<bool> Channel_Set3DMinMaxDistance_is_override{false};
    FmodChannelStopFn             Channel_Stop = nullptr;
    FmodChannelIsPlayingFn        Channel_IsPlaying = nullptr;
    FmodSystemGetMasterGroupFn    System_GetMasterChannelGroup = nullptr;
    FmodChannelGroupSetVolumeFn   ChannelGroup_SetVolume = nullptr;
};

FmodApi g_fmod{};

template <typename Fn>
Fn load_fmod_proc(HMODULE mod, const char* name) {
    return reinterpret_cast<Fn>(reinterpret_cast<uintptr_t>(GetProcAddress(mod, name)));
}

std::wstring utf8_to_wide_audio(const std::string& s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    if (n <= 0) return {};
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

bool read_file_bytes_win32(const std::wstring& wpath, std::vector<uint8_t>& out) {
    out.clear();
    HANDLE h = CreateFileW(
        wpath.c_str(),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        return false;
    }
    LARGE_INTEGER li{};
    if (!GetFileSizeEx(h, &li) || li.QuadPart <= 0 || li.QuadPart > 256LL * 1024 * 1024) {
        CloseHandle(h);
        return false;
    }
    const size_t total = static_cast<size_t>(li.QuadPart);
    out.resize(total);
    size_t offset = 0;
    while (offset < total) {
        DWORD chunk = static_cast<DWORD>(std::min<size_t>(total - offset, 0x1000000u));
        DWORD got = 0;
        if (!ReadFile(h, out.data() + offset, chunk, &got, nullptr) || got == 0) {
            CloseHandle(h);
            out.clear();
            return false;
        }
        offset += got;
    }
    CloseHandle(h);
    return true;
}

// MSVC 2019 std::wstring layout (32 bytes)
struct MsvcWString {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};

// FMOD can report a final gain of 1 while a bus is idle, even when master is muted.
// Read the two slider values directly, independent of whether a stock sound is playing.
constexpr char kGameMasterVca[] = "vca:/Master";
constexpr char kGameSfxVca[] = "vca:/SoundEffect";
constexpr char kStudioUpdateExport[] = "?update@System@Studio@FMOD@@QEAA?AW4FMOD_RESULT@@XZ";
using StudioUpdateFn = int32_t(NM_CALL*)(void* self);

std::mutex          g_studio_patch_mutex;
std::atomic<void*>  g_game_studio{nullptr};
void**              g_studio_update_slot = nullptr;
void*               g_studio_export = nullptr;
bool                g_studio_follow_enabled = false;
bool                g_studio_shim_pinned = false;
uint64_t            g_studio_samples = 0;
uint64_t            g_checked_studio_samples = 0;
PTP_TIMER           g_studio_capture_timer = nullptr;
unsigned            g_unconfirmed_checks = 0;
bool                g_studio_read_only_reported = false;
// The latest value read from each slider this session; NaN until it has been read.
float               g_last_sfx = std::numeric_limits<float>::quiet_NaN();
float               g_last_master = std::numeric_limits<float>::quiet_NaN();
constexpr DWORD     kStudioCheckIntervalMs = 250;
constexpr unsigned  kUnconfirmedChecks = 40;
std::atomic<float>  g_game_sfx_volume{std::numeric_limits<float>::quiet_NaN()};
LiveAudioManager::StudioGetVcaFn       g_studio_get_vca = nullptr;
LiveAudioManager::StudioVcaGetVolumeFn g_studio_vca_get_volume = nullptr;
bool                g_studio_api_from_tests = false;
bool                g_studio_api_looked_up = false;
uint64_t            g_studio_sample_generation = 0;
thread_local bool   g_sampling_studio = false;

void CALLBACK verify_game_studio_capture(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER);

bool pin_module_at(const void* address) {
    HMODULE module = nullptr;
    return GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                              reinterpret_cast<LPCWSTR>(address), &module) != FALSE;
}

bool readable_image_span(uintptr_t base, uintptr_t address, size_t size) {
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(reinterpret_cast<void*>(address), &mbi, sizeof(mbi)) ||
        mbi.State != MEM_COMMIT || reinterpret_cast<uintptr_t>(mbi.AllocationBase) != base ||
        (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD))) return false;
    constexpr DWORD readable = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
                               PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    return (mbi.Protect & readable) && size <= mbi.RegionSize - (address - reinterpret_cast<uintptr_t>(mbi.BaseAddress));
}

bool read_import_slot(void** slot, void*& current) {
    MEMORY_BASIC_INFORMATION mbi{};
    if (!slot || !VirtualQuery(slot, &mbi, sizeof(mbi)) ||
        !readable_image_span(reinterpret_cast<uintptr_t>(mbi.AllocationBase), reinterpret_cast<uintptr_t>(slot),
                             sizeof(*slot))) return false;
    current = std::atomic_ref<void*>(*slot).load();
    return true;
}

bool exchange_import_slot(void** slot, void* current, void* target) {
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(slot, &mbi, sizeof(mbi))) return false;
    constexpr DWORD writable = PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    if (mbi.Protect & (PAGE_GUARD | PAGE_NOACCESS) || !(mbi.Protect & writable)) return false;
    // The delay loader can restore page protection between VirtualQuery and the exchange.
    struct Exchange { void** slot; void* current; void* target; } exchange{slot, current, target};
    int64_t exchanged = 0;
    return invoke_guarded(+[](void* context) -> int64_t {
        auto& e = *static_cast<Exchange*>(context);
        return std::atomic_ref<void*>(*e.slot).compare_exchange_strong(e.current, e.target);
    }, &exchange, &exchanged, nullptr) == NM_OK && exchanged != 0;
}

void refresh_studio_api() {
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (g_studio_api_looked_up || g_studio_api_from_tests) return;
    }
    HMODULE studio = nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_PIN, L"fmodstudio.dll", &studio)) {
        void* update = reinterpret_cast<void*>(GetProcAddress(studio, kStudioUpdateExport));
        auto get_vca = reinterpret_cast<LiveAudioManager::StudioGetVcaFn>(
            reinterpret_cast<void*>(GetProcAddress(studio, "FMOD_Studio_System_GetVCA")));
        auto get_volume = reinterpret_cast<LiveAudioManager::StudioVcaGetVolumeFn>(
            reinterpret_cast<void*>(GetProcAddress(studio, "FMOD_Studio_VCA_GetVolume")));
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (g_studio_api_looked_up || g_studio_api_from_tests) return;
        g_studio_export = update;
        g_studio_get_vca = get_vca;
        g_studio_vca_get_volume = get_volume;
        g_studio_api_looked_up = true;
    }
}

void sample_game_sfx_volume(void* studio_system, uint64_t generation, LiveAudioManager::StudioGetVcaFn get_vca,
                            LiveAudioManager::StudioVcaGetVolumeFn get_volume) {
    if (!get_vca || !get_volume) return;
    // The handles belong to the system and capture session updated on this thread.
    thread_local uint64_t sample_generation = 0;
    thread_local void* sample_studio = nullptr;
    thread_local void* sfx = nullptr;
    thread_local void* master_vca = nullptr;
    if (sample_studio != studio_system || sample_generation != generation) {
        sample_generation = generation;
        sample_studio = studio_system;
        sfx = nullptr;
        master_vca = nullptr;
    }
    float volume = 0.0f, master = 0.0f;
    const auto current = +[](uint64_t session) {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        return g_studio_follow_enabled && session == g_studio_sample_generation;
    };
    const bool read_sfx = read_slider(studio_system, kGameSfxVca, &sfx, get_vca, get_volume, &volume, current, generation);
    const bool read_master = read_slider(studio_system, kGameMasterVca, &master_vca, get_vca, get_volume, &master,
                                         current, generation);
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    if (!g_studio_follow_enabled || generation != g_studio_sample_generation) return;
    if (read_sfx) g_last_sfx = volume;
    if (read_master) g_last_master = master;
    if (read_sfx && read_master) {
        g_game_sfx_volume.store(volume * master, std::memory_order_release);
        ++g_studio_samples;
    } else if (g_last_sfx == 0.0f || g_last_master == 0.0f) {
        g_game_sfx_volume.store(0.0f, std::memory_order_release);
    } else if (g_game_sfx_volume.load(std::memory_order_acquire) == 0.0f) {
        // The slider that muted is audible again while the other is unreadable: a slider never read counts as 1.
        g_game_sfx_volume.store((std::isnan(g_last_sfx) ? 1.0f : g_last_sfx) *
                                (std::isnan(g_last_master) ? 1.0f : g_last_master), std::memory_order_release);
    }
}

int32_t NM_CALL studio_update_wrapper(void* self);

bool rewrap_studio_slot_locked(void* current) {
    void* const wrapper = reinterpret_cast<void*>(&studio_update_wrapper);
    if (current == wrapper) return true;
    // Only the verified Studio export is wrapped. Anything else is the loader's pending thunk or someone else's
    // hook, whose lifetime and next target are unknown: it is never called from here.
    if (!current || current != g_studio_export || !g_studio_shim_pinned) return false;
    return exchange_import_slot(g_studio_update_slot, current, wrapper);
}

int32_t NM_CALL studio_update_wrapper(void* self) {
    void* target;
    uint64_t generation;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        target = g_studio_export;
        generation = g_studio_sample_generation;
    }
    if (!target) return 1; // FMOD_ERR_BADCOMMAND
    const int32_t rc = reinterpret_cast<StudioUpdateFn>(target)(self);
    LiveAudioManager::StudioGetVcaFn get_vca;
    LiveAudioManager::StudioVcaGetVolumeFn get_volume;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (!g_studio_follow_enabled || generation != g_studio_sample_generation || g_sampling_studio) return rc;
        if (rc != 0) return rc;
        g_game_studio.store(self, std::memory_order_release);
        get_vca = g_studio_get_vca;
        get_volume = g_studio_vca_get_volume;
        if (!get_vca || !get_volume) return rc;
    }
    struct SampleGuard {
        SampleGuard() { g_sampling_studio = true; }
        ~SampleGuard() { g_sampling_studio = false; }
    } guard;
    sample_game_sfx_volume(self, generation, get_vca, get_volume);
    return rc;
}

// True when the NUL-terminated string at rva equals want and lies inside the image.
bool rva_string_equals(uintptr_t base, uintptr_t allocation, uint32_t image_size, uint64_t rva, const char* want, bool ignore_case) {
    const size_t n = std::strlen(want);
    if (rva > image_size || n + 1 > image_size - rva || !readable_image_span(allocation, base + rva, n + 1)) return false;
    const char* s = reinterpret_cast<const char*>(base + rva);
    return (ignore_case ? _strnicmp(s, want, n) : std::strncmp(s, want, n)) == 0 && s[n] == '\0';
}

#endif

} // namespace

LiveAudioManager::~LiveAudioManager() { reset(); }

void LiveAudioManager::configure(
    const std::string&  dll_dir_utf8,
    uint64_t            game_image_base,
    nm_build_id_t       build_id,
    OverlayAndChannels* overlay,
    uint64_t            host_epoch) {
    std::lock_guard<std::mutex> lock(mutex_);
    ++lifecycle_epoch_;
    host_epoch_ = host_epoch;
    accepting_ = true;
    dll_dir_ = dll_dir_utf8;
    game_image_base_ = game_image_base;
    build_id_ = build_id;
    overlay_ = overlay;
}

void LiveAudioManager::set_accepting(bool accepting) noexcept {
    try {
        std::lock_guard<std::mutex> lock(mutex_);
        accepting_ = accepting;
        if (!accepting) {
            ++lifecycle_epoch_;
        }
    } catch (...) {
    }
}

void LiveAudioManager::set_next_handle_for_tests(int32_t next_handle) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    next_handle_ = next_handle;
}

#if defined(_WIN32)
namespace {
bool find_studio_update_slot(void* exe_module, void*** found) {
    if (!exe_module) return false;
    const auto base = reinterpret_cast<uintptr_t>(exe_module);
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(exe_module, &mbi, sizeof(mbi))) return false;
    const auto allocation = reinterpret_cast<uintptr_t>(mbi.AllocationBase);
    if (base % alignof(IMAGE_DOS_HEADER) != 0 ||
        !readable_image_span(allocation, base, sizeof(IMAGE_DOS_HEADER))) return false;
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0) return false;
    const auto nt_address = base + static_cast<uint32_t>(dos->e_lfanew);
    if (nt_address < base || nt_address % alignof(IMAGE_NT_HEADERS64) != 0 ||
        !readable_image_span(allocation, nt_address, sizeof(IMAGE_NT_HEADERS64))) return false;
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS64*>(nt_address);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) return false;
    if (nt->FileHeader.SizeOfOptionalHeader < sizeof(IMAGE_OPTIONAL_HEADER64) ||
        nt->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT) return false;
    const uint32_t image_size = nt->OptionalHeader.SizeOfImage;
    const IMAGE_DATA_DIRECTORY dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT];
    if (dir.VirtualAddress == 0 || dir.VirtualAddress % alignof(IMAGE_DELAYLOAD_DESCRIPTOR) != 0 ||
        dir.Size < sizeof(IMAGE_DELAYLOAD_DESCRIPTOR) ||
        dir.Size % sizeof(IMAGE_DELAYLOAD_DESCRIPTOR) != 0 ||
        dir.Size > 1024 * sizeof(IMAGE_DELAYLOAD_DESCRIPTOR) ||
        static_cast<uint64_t>(dir.VirtualAddress) + dir.Size > image_size) {
        return false;
    }
    const auto* descs = reinterpret_cast<const IMAGE_DELAYLOAD_DESCRIPTOR*>(base + dir.VirtualAddress);
    const size_t desc_count = dir.Size / sizeof(IMAGE_DELAYLOAD_DESCRIPTOR);
    void** candidate = nullptr;
    for (size_t i = 0; i < desc_count; ++i) {
        if (!readable_image_span(allocation, reinterpret_cast<uintptr_t>(descs + i), sizeof(*descs))) return false;
        const IMAGE_DELAYLOAD_DESCRIPTOR& d = descs[i];
        if (!d.DllNameRVA) {
            // The table ends at an all-zero descriptor; anything else nameless is malformed.
            static const IMAGE_DELAYLOAD_DESCRIPTOR terminator{};
            if (std::memcmp(&d, &terminator, sizeof(d)) != 0) return false;
            *found = candidate;
            return candidate != nullptr;
        }
        if (!rva_string_equals(base, allocation, image_size, d.DllNameRVA, "fmodstudio.dll", true)) continue;
        // Bit 0 = RVA-based tables (every x64 linker); the old VA-based form is not read.
        if ((d.Attributes.AllAttributes & 1u) == 0) continue;
        if (!d.ImportNameTableRVA || !d.ImportAddressTableRVA ||
            d.ImportNameTableRVA % alignof(IMAGE_THUNK_DATA64) != 0 ||
            d.ImportAddressTableRVA % std::atomic_ref<void*>::required_alignment != 0) return false;
        bool terminated = false;
        for (uint64_t k = 0; k < 4096; ++k) {
            const uint64_t name_rva = d.ImportNameTableRVA + k * sizeof(IMAGE_THUNK_DATA64);
            const uint64_t slot_rva = d.ImportAddressTableRVA + k * sizeof(IMAGE_THUNK_DATA64);
            if (name_rva + sizeof(IMAGE_THUNK_DATA64) > image_size || slot_rva + sizeof(IMAGE_THUNK_DATA64) > image_size) {
                return false;
            }
            if (!readable_image_span(allocation, base + name_rva, sizeof(IMAGE_THUNK_DATA64))) return false;
            const auto* name = reinterpret_cast<const IMAGE_THUNK_DATA64*>(base + name_rva);
            if (name->u1.AddressOfData == 0) {
                terminated = true;
                break;
            }
            if (IMAGE_SNAP_BY_ORDINAL64(name->u1.Ordinal)) continue;
            // IMAGE_IMPORT_BY_NAME: a 2-byte hint, then the name.
            if (!rva_string_equals(base, allocation, image_size, name->u1.AddressOfData + 2, kStudioUpdateExport, false)) continue;
            auto** slot = reinterpret_cast<void**>(base + slot_rva);
            void* current = nullptr;
            if (!readable_image_span(allocation, base + slot_rva, sizeof(*slot)) ||
                !read_import_slot(slot, current) || !current) return false;
            if (candidate) return false; // two imports of the update, even of one slot, are ambiguous
            candidate = slot;
        }
        if (!terminated) return false;
    }
    return false;
}
} // namespace
#endif

void LiveAudioManager::prepare_game_studio_capture(void* exe_module) noexcept {
#if defined(_WIN32)
    void** slot = nullptr;
    if (!find_studio_update_slot(exe_module, &slot)) return;
    if (!pin_module_at(reinterpret_cast<void*>(&studio_update_wrapper))) return;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        g_studio_shim_pinned = true;
    }
    refresh_studio_api();
#else
    (void)exe_module;
#endif
}

bool LiveAudioManager::capture_game_studio_system(void* exe_module) noexcept {
#if defined(_WIN32)
    void** slot = nullptr;
    if (!find_studio_update_slot(exe_module, &slot)) return false;
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    if (g_studio_update_slot && g_studio_update_slot != slot) return false;
    void* current = nullptr;
    if (!read_import_slot(slot, current) || !current) return false;
    if (!g_studio_update_slot && current == reinterpret_cast<void*>(&studio_update_wrapper)) return false;
    // Not prepared: the wrapper is not pinned, and pinning here would take the loader lock under the host's lock.
    if (!g_studio_shim_pinned) return false;
    // Let the game resolve its own delay import. The monitor retries with the known Studio export.
    g_studio_update_slot = slot;
    g_studio_follow_enabled = true;
    rewrap_studio_slot_locked(current);
    return true;
#else
    (void)exe_module;
    return false;
#endif
}

bool LiveAudioManager::capture_game_studio_system(void* exe_module, uintptr_t, uintptr_t) noexcept {
    // The range told the loader's thunk from a hook. Now only the Studio export itself is wrapped, so every
    // other slot value is left alone whatever the range.
    return capture_game_studio_system(exe_module);
}

bool LiveAudioManager::start_game_studio_capture_monitor() noexcept {
#if defined(_WIN32)
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    if (!g_studio_follow_enabled || !g_studio_shim_pinned) return false;
    if (g_studio_capture_timer) return true;
    // A distinct timer per arm lets a queued callback recognize that its capture session has stopped.
    g_studio_capture_timer = CreateThreadpoolTimer(verify_game_studio_capture, nullptr, nullptr);
    if (!g_studio_capture_timer) return false;
    ULARGE_INTEGER due{};
    due.QuadPart = static_cast<ULONGLONG>(-static_cast<LONGLONG>(kStudioCheckIntervalMs) * 10000);
    FILETIME when{due.LowPart, due.HighPart};
    SetThreadpoolTimer(g_studio_capture_timer, &when, kStudioCheckIntervalMs, 0);
    return true;
#else
    return false;
#endif
}

void LiveAudioManager::stop_game_studio_capture() noexcept {
#if defined(_WIN32)
    bool restore_failed = false;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (g_studio_capture_timer) {
            SetThreadpoolTimer(g_studio_capture_timer, nullptr, 0, 0);
            CloseThreadpoolTimer(g_studio_capture_timer);
            g_studio_capture_timer = nullptr;
        }
        g_studio_read_only_reported = false;
        if (g_studio_follow_enabled) {
            g_studio_follow_enabled = false;
            // An in-flight getter can call back into the host. Discard its result without waiting for it.
            ++g_studio_sample_generation;
            g_studio_samples = 0;
            g_checked_studio_samples = 0;
            g_unconfirmed_checks = 0;
            g_last_sfx = std::numeric_limits<float>::quiet_NaN();
            g_last_master = std::numeric_limits<float>::quiet_NaN();
            g_game_studio.store(nullptr, std::memory_order_release);
            g_game_sfx_volume.store(std::numeric_limits<float>::quiet_NaN(), std::memory_order_release);
        }
        void* current = nullptr;
        // The wrapper stays pinned and keeps forwarding for callers that saved it.
        restore_failed = read_import_slot(g_studio_update_slot, current) &&
            current == reinterpret_cast<void*>(&studio_update_wrapper) &&
            !exchange_import_slot(g_studio_update_slot, current, g_studio_export);
    }
    if (restore_failed) {
        log_nothrow("WARN", "[AUDIO] Could not restore the Studio update slot; forwarding without sampling");
    }
#endif
}

#if defined(_WIN32)
namespace {
void CALLBACK verify_game_studio_capture(PTP_CALLBACK_INSTANCE, void*, PTP_TIMER timer) {
    bool refresh = false;
    uint64_t generation;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (!g_studio_follow_enabled || timer != g_studio_capture_timer) return;
        generation = g_studio_sample_generation;
        refresh = !g_studio_api_looked_up && !g_studio_api_from_tests;
    }
    if (refresh) refresh_studio_api();
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    if (!g_studio_follow_enabled || timer != g_studio_capture_timer ||
        generation != g_studio_sample_generation) return;
    // Notices are logged under the lock, so none can come from a session that stop has already retired. They
    // come from here, not the frame tick: the monitor also runs when no frame hook is armed.
    void* current = nullptr;
    const bool wrapped = read_import_slot(g_studio_update_slot, current) && rewrap_studio_slot_locked(current);
    // Judged on this pass: an import that became writable and was wrapped is monitored like any other.
    bool read_only_now = false;
    if (!wrapped && current && current == g_studio_export) {
        MEMORY_BASIC_INFORMATION mbi{};
        constexpr DWORD writable = PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        read_only_now = VirtualQuery(g_studio_update_slot, &mbi, sizeof(mbi)) && !(mbi.Protect & writable);
        if (read_only_now && !g_studio_read_only_reported) {
            g_studio_read_only_reported = true;
            logger_logf("WARN", "[AUDIO] The game's Studio update import is read-only; mod sounds cannot follow "
                                "the game's volume");
        }
    }
    if (g_checked_studio_samples != g_studio_samples) {
        if (!g_checked_studio_samples || g_unconfirmed_checks == kUnconfirmedChecks) {
            logger_logf("INFO", "[AUDIO] Captured both game volume sliders (Master and SoundEffect)");
        }
        g_checked_studio_samples = g_studio_samples;
        g_unconfirmed_checks = 0;
    } else if (!read_only_now && g_unconfirmed_checks < kUnconfirmedChecks &&
               ++g_unconfirmed_checks == kUnconfirmedChecks) {
        if (!wrapped && current && g_studio_export && current != g_studio_export) {
            logger_logf("WARN", "[AUDIO] The game's Studio update import is not bound to FMOD Studio (another hook, "
                                "or not yet resolved); mod sounds cannot follow the game's volume");
        } else {
            logger_logf("WARN", "[AUDIO] Cannot confirm game volume capture: no fresh Master and SoundEffect "
                                "sample; retaining the last gain subject to mute");
        }
    }
}
} // namespace
#endif

void LiveAudioManager::run_capture_check_for_tests() noexcept {
#if defined(_WIN32)
    PTP_TIMER timer;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        timer = g_studio_capture_timer;
    }
    if (timer) verify_game_studio_capture(nullptr, nullptr, timer);
#endif
}

void* LiveAudioManager::game_studio_system() noexcept {
#if defined(_WIN32)
    return g_game_studio.load(std::memory_order_acquire);
#else
    return nullptr;
#endif
}

float LiveAudioManager::game_sfx_volume() noexcept {
#if defined(_WIN32)
    return g_game_sfx_volume.load(std::memory_order_acquire);
#else
    return std::numeric_limits<float>::quiet_NaN();
#endif
}

bool LiveAudioManager::read_vca_slider(void* studio_system, const char* path, void** cached_vca,
                                             StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume,
                                             float* out) noexcept {
    if (!studio_system || !path || !cached_vca || !get_vca || !get_volume || !out) return false;
    return read_slider(studio_system, path, cached_vca, get_vca, get_volume, out, nullptr, 0);
}

bool LiveAudioManager::game_volume_changed(float published, float applied) noexcept {
    return std::isfinite(published) && published != applied;
}

bool LiveAudioManager::game_volume_change_worth_logging(float logged, float now) noexcept {
    return std::fabs(now - logged) >= 0.05f || ((now == 0.0f || now == 1.0f) && now != logged);
}

void LiveAudioManager::set_studio_api_for_tests(StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume) noexcept {
    set_studio_api_for_tests(get_vca, get_volume, nullptr);
}

void LiveAudioManager::set_studio_api_for_tests(StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume,
                                               void* update_export) noexcept {
#if defined(_WIN32)
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    g_studio_get_vca = get_vca;
    g_studio_vca_get_volume = get_volume;
    g_studio_export = update_export;
    g_studio_api_from_tests = get_vca || get_volume;
#else
    (void)get_vca;
    (void)get_volume;
    (void)update_export;
#endif
}

void LiveAudioManager::reset_game_studio_capture_for_tests() noexcept {
#if defined(_WIN32)
    stop_game_studio_capture();
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    g_studio_update_slot = nullptr;
    g_studio_api_looked_up = false;
    g_studio_get_vca = nullptr;
    g_studio_vca_get_volume = nullptr;
    g_studio_export = nullptr;
    g_studio_api_from_tests = false;
#endif
}

void LiveAudioManager::evict_excess_event_tracks_locked(int32_t protected_handle) {
    constexpr size_t kMaxEventTracks = 64;
    size_t event_count = 0;
    int32_t oldest_victim = 0;
    for (const auto& kv : tracks_) {
        if (kv.second.committed && !kv.second.loop && kv.second.fmod_channel == nullptr && kv.second.fmod_sound == nullptr) {
            ++event_count;
            if (kv.first != protected_handle && (oldest_victim == 0 || kv.first < oldest_victim)) {
                oldest_victim = kv.first;
            }
        }
    }
    while (event_count > kMaxEventTracks && oldest_victim != 0) {
        tracks_.erase(oldest_victim);
        --event_count;
        oldest_victim = 0;
        if (event_count > kMaxEventTracks) {
            for (const auto& kv : tracks_) {
                if (kv.second.committed && !kv.second.loop && kv.second.fmod_channel == nullptr && kv.second.fmod_sound == nullptr &&
                    kv.first != protected_handle && (oldest_victim == 0 || kv.first < oldest_victim)) {
                    oldest_victim = kv.first;
                }
            }
        }
    }
}

void LiveAudioManager::apply_game_volume_locked() {
#if defined(_WIN32)
    if (!fmod_system_ || teardown_pending_ || fmod_init_failed_ ||
        !g_fmod.System_GetMasterChannelGroup || !g_fmod.ChannelGroup_SetVolume) return;
    const float volume = game_sfx_volume();
    if (!game_volume_changed(volume, applied_game_volume_)) return;
    void* master = nullptr;
    if (g_fmod.System_GetMasterChannelGroup(fmod_system_, &master) == 0 && master &&
        g_fmod.ChannelGroup_SetVolume(master, volume) == 0) {
        if (game_volume_change_worth_logging(logged_game_volume_, volume)) {
            logger_logf("INFO", "[AUDIO] Mod sounds follow the game's sound-effect volume: %.3f (was %.3f)",
                        volume, logged_game_volume_);
            logged_game_volume_ = volume;
        }
        applied_game_volume_ = volume;
    }
#endif
}

int32_t LiveAudioManager::init_fmod_system_with_fallback(
    void*                 system,
    int32_t               max_channels,
    FmodSystemInitFn      system_init,
    FmodSystemSetOutputFn system_set_output,
    bool*                 out_nosound) noexcept {
    if (out_nosound) {
        *out_nosound = false;
    }
    if (!system || !system_init || max_channels <= 0) {
        return -1;
    }
    const uint32_t init_flags = fmod_init_flags();
    int32_t rc = system_init(system, max_channels, init_flags, nullptr);
    if (rc != 0 && system_set_output) {
        logf_nothrow("WARN", "[AUDIO] FMOD_System_Init(default) failed rc=%d; retrying with FMOD_OUTPUTTYPE_NOSOUND", rc);
        const int32_t out_rc = system_set_output(system, kFmodOutputNoSound);
        if (out_rc != 0) {
            logf_nothrow("WARN", "[AUDIO] FMOD_System_SetOutput(NOSOUND) failed rc=%d", out_rc);
            return rc;
        }
        rc = system_init(system, max_channels, init_flags, nullptr);
        if (rc == 0 && out_nosound) {
            *out_nosound = true;
        }
    }
    return rc;
}

#if defined(_WIN32)
static void store_loaded_3d_exports(
    FmodChannelSet3DAttrFn       loaded_set_3d_attr,
    FmodChannelSet3DMinMaxDistFn loaded_set_3d_minmax) noexcept {
    const auto prev_attr = g_fmod.real_Channel_Set3DAttributes.exchange(
        loaded_set_3d_attr, std::memory_order_acq_rel);
    if (!g_fmod.Channel_Set3DAttributes_is_override.load(std::memory_order_acquire)) {
        FmodChannelSet3DAttrFn cur = g_fmod.Channel_Set3DAttributes.load(std::memory_order_acquire);
        if (cur == nullptr || cur == prev_attr) {
            g_fmod.Channel_Set3DAttributes.compare_exchange_strong(
                cur, loaded_set_3d_attr, std::memory_order_acq_rel, std::memory_order_acquire);
        }
    }
    const auto prev_dist = g_fmod.real_Channel_Set3DMinMaxDistance.exchange(
        loaded_set_3d_minmax, std::memory_order_acq_rel);
    if (!g_fmod.Channel_Set3DMinMaxDistance_is_override.load(std::memory_order_acquire)) {
        FmodChannelSet3DMinMaxDistFn cur = g_fmod.Channel_Set3DMinMaxDistance.load(std::memory_order_acquire);
        if (cur == nullptr || cur == prev_dist) {
            g_fmod.Channel_Set3DMinMaxDistance.compare_exchange_strong(
                cur, loaded_set_3d_minmax, std::memory_order_acq_rel, std::memory_order_acquire);
        }
    }
}
#endif

#if defined(_WIN32)
constexpr bool is_fmod_channel_already_stopped(int32_t rc) noexcept {
    // FMOD 2.03 result enum: 3 = FMOD_ERR_CHANNEL_STOLEN, 30 = FMOD_ERR_INVALID_HANDLE (naturally ended one-shot).
    // (11 is FMOD_ERR_DSP_SILENCE, NOT stolen.)
    return rc == 0 || rc == 3 || rc == 30;
}
#endif

LiveAudioManager::FmodReadyState LiveAudioManager::ensure_fmod_ready_locked() {
#if defined(_WIN32)
    if (teardown_pending_) {
        return FmodReadyState::Failed;
    }
    if (fmod_system_ != nullptr) {
        apply_game_volume_locked();
        return FmodReadyState::Ready;
    }
    if (fmod_init_attempted_) {
        return fmod_init_failed_ ? FmodReadyState::Failed : FmodReadyState::Unavailable;
    }
    fmod_init_attempted_ = true;

    HMODULE mod = GetModuleHandleW(L"fmod.dll");
    if (!mod && !dll_dir_.empty()) {
        const std::wstring candidate = utf8_to_wide_audio(dll_dir_ + "\\fmod.dll");
        mod = LoadLibraryW(candidate.c_str());
    }
    if (!mod) {
        mod = LoadLibraryW(L"fmod.dll");
    }
    if (!mod) {
        logger_logf("INFO", "[AUDIO] fmod.dll not present in process/directory; using tracked stub audio handles");
        fmod_init_failed_ = false;
        return FmodReadyState::Unavailable;
    }

    g_fmod.System_Create      = load_fmod_proc<FmodSystemCreateFn>(mod, "FMOD_System_Create");
    g_fmod.System_SetOutput   = load_fmod_proc<FmodSystemSetOutputFn>(mod, "FMOD_System_SetOutput");
    g_fmod.System_Init        = load_fmod_proc<FmodSystemInitFn>(mod, "FMOD_System_Init");
    g_fmod.System_Update      = load_fmod_proc<FmodSystemUpdateFn>(mod, "FMOD_System_Update");
    g_fmod.System_Release     = load_fmod_proc<FmodSystemReleaseFn>(mod, "FMOD_System_Release");
    g_fmod.System_CreateSound = load_fmod_proc<FmodSystemCreateSoundFn>(mod, "FMOD_System_CreateSound");
    g_fmod.System_PlaySound   = load_fmod_proc<FmodSystemPlaySoundFn>(mod, "FMOD_System_PlaySound");
    g_fmod.System_Set3DSettings = load_fmod_proc<FmodSystemSet3DSettingsFn>(mod, "FMOD_System_Set3DSettings");
    g_fmod.System_Set3DListenerAttributes = load_fmod_proc<FmodSystemSet3DListenerAttrFn>(mod, "FMOD_System_Set3DListenerAttributes");
    g_fmod.Sound_SetLoopCount = load_fmod_proc<FmodSoundSetLoopCountFn>(mod, "FMOD_Sound_SetLoopCount");
    g_fmod.Sound_Set3DMinMaxDistance = load_fmod_proc<FmodSoundSet3DMinMaxDistFn>(mod, "FMOD_Sound_Set3DMinMaxDistance");
    g_fmod.Sound_Release      = load_fmod_proc<FmodSoundReleaseFn>(mod, "FMOD_Sound_Release");
    g_fmod.Channel_SetVolume  = load_fmod_proc<FmodChannelSetVolumeFn>(mod, "FMOD_Channel_SetVolume");
    g_fmod.Channel_SetPaused  = load_fmod_proc<FmodChannelSetPausedFn>(mod, "FMOD_Channel_SetPaused");
    auto* loaded_set_3d_attr = load_fmod_proc<FmodChannelSet3DAttrFn>(mod, "FMOD_Channel_Set3DAttributes");
    auto* loaded_set_3d_minmax = load_fmod_proc<FmodChannelSet3DMinMaxDistFn>(mod, "FMOD_Channel_Set3DMinMaxDistance");
    store_loaded_3d_exports(loaded_set_3d_attr, loaded_set_3d_minmax);
    g_fmod.Channel_Stop       = load_fmod_proc<FmodChannelStopFn>(mod, "FMOD_Channel_Stop");
    g_fmod.Channel_IsPlaying  = load_fmod_proc<FmodChannelIsPlayingFn>(mod, "FMOD_Channel_IsPlaying");
    g_fmod.System_GetMasterChannelGroup = load_fmod_proc<FmodSystemGetMasterGroupFn>(mod, "FMOD_System_GetMasterChannelGroup");
    g_fmod.ChannelGroup_SetVolume = load_fmod_proc<FmodChannelGroupSetVolumeFn>(mod, "FMOD_ChannelGroup_SetVolume");

    if (!g_fmod.System_Create || !g_fmod.System_Init || !g_fmod.System_Release ||
        !g_fmod.System_CreateSound || !g_fmod.System_PlaySound || !g_fmod.Sound_Release ||
        !g_fmod.Channel_Stop || !g_fmod.Channel_SetVolume) {
        logger_logf("WARN", "[AUDIO] fmod.dll loaded at %p but missing required FMOD_System_*/FMOD_Channel_SetVolume exports", static_cast<void*>(mod));
        fmod_init_failed_ = true;
        return FmodReadyState::Failed;
    }

    void* sys = nullptr;
    int32_t rc = g_fmod.System_Create(&sys, kFmodVersion203);
    if (rc != 0 || !sys) {
        logger_logf("WARN", "[AUDIO] FMOD_System_Create(0x%08X) failed rc=%d", kFmodVersion203, rc);
        fmod_init_failed_ = true;
        return FmodReadyState::Failed;
    }

    bool nosound = false;
    const uint32_t init_flags = LiveAudioManager::fmod_init_flags();
    rc = LiveAudioManager::init_fmod_system_with_fallback(
        sys, 64, g_fmod.System_Init, g_fmod.System_SetOutput, &nosound);

    if (rc != 0) {
        const int32_t rel_rc = g_fmod.System_Release(sys);
        if (rel_rc != 0) {
            fmod_module_ = static_cast<void*>(mod);
            fmod_system_ = sys;
            teardown_pending_ = true;
        }
        fmod_init_failed_ = true;
        logf_nothrow("ERROR", "[AUDIO] FMOD_System_Init failed even on NOSOUND fallback (rc=%d, release_rc=%d)", rc, rel_rc);
        return FmodReadyState::Failed;
    }

    fmod_module_ = static_cast<void*>(mod);
    fmod_system_ = sys;
    fmod_init_failed_ = false;
    fmod_nosound_ = nosound;
    fmod_3d_ready_ =
        (g_fmod.System_Set3DListenerAttributes != nullptr) &&
        (g_fmod.Channel_Set3DAttributes.load(std::memory_order_acquire) != nullptr) &&
        (g_fmod.Channel_Set3DMinMaxDistance.load(std::memory_order_acquire) != nullptr) &&
        (g_fmod.Channel_SetPaused != nullptr);
    if (fmod_3d_ready_) {
        if (g_fmod.System_Set3DSettings) {
            const int32_t settings_rc = g_fmod.System_Set3DSettings(sys, 1.0f, 1.0f, 1.0f);
            if (settings_rc != 0) {
                logger_logf("WARN", "[AUDIO] FMOD_System_Set3DSettings failed rc=%d", settings_rc);
            }
        }
        const FmodVec3 pos{listener_pos_[0], listener_pos_[1], listener_pos_[2]};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        const FmodVec3 fwd{listener_fwd_[0], listener_fwd_[1], listener_fwd_[2]};
        const FmodVec3 up{listener_up_[0], listener_up_[1], listener_up_[2]};
        const int32_t listener_rc = g_fmod.System_Set3DListenerAttributes(sys, 0, &pos, &vel, &fwd, &up);
        if (listener_rc != 0) {
            logger_logf("WARN", "[AUDIO] FMOD_System_Set3DListenerAttributes (init) failed rc=%d", listener_rc);
        }
    }
    logger_logf("INFO", "[AUDIO] FMOD 2.03 initialized (output=%s, 3d=%d, flags=0x%08X, sys=%p)",
                nosound ? "nosound" : "default", fmod_3d_ready_ ? 1 : 0, init_flags, sys);
    apply_game_volume_locked();
    return FmodReadyState::Ready;
#else
    return FmodReadyState::Unavailable;
#endif
}

int32_t LiveAudioManager::allocate_handle_locked() noexcept {
    if (next_handle_ <= 0) {
        // Exhausted the positive int32 handle space; fail closed instead of wrapping to 1
        // and overwriting live entries in tracks_.
        return 0;
    }
    const int32_t h = next_handle_;
    next_handle_ = (next_handle_ == std::numeric_limits<int32_t>::max()) ? 0 : (next_handle_ + 1);
    return h;
}

#if defined(_WIN32)
bool LiveAudioManager::record_orphan_fmod_handles_locked(void* sound, void* channel) noexcept {
    if (!sound && !channel) return true;
    try {
        orphaned_fmod_handles_.emplace_back(sound, channel);
        return true;
    } catch (...) {
        return false;
    }
}
#endif

bool LiveAudioManager::release_fmod_locked() {
#if defined(_WIN32)
    // Keep any track whose stop/release fails right inside tracks_ (strict single ownership;
    // no duplicate append into orphaned_fmod_handles_).
    for (auto it = tracks_.begin(); it != tracks_.end();) {
        auto& tr = it->second;
        if (!tr.owns_fmod_handles || tr.is_fake_for_tests) {
            it = tracks_.erase(it);
            continue;
        }
        int32_t stop_rc = 0;
        int32_t rel_rc = 0;
        if (tr.fmod_channel && g_fmod.Channel_Stop) {
            const int32_t rc = g_fmod.Channel_Stop(tr.fmod_channel);
            if (!is_fmod_channel_already_stopped(rc)) {
                stop_rc = rc;
            } else {
                tr.fmod_channel = nullptr;
            }
        } else {
            tr.fmod_channel = nullptr;
        }
        if (tr.fmod_sound && g_fmod.Sound_Release) {
            rel_rc = g_fmod.Sound_Release(tr.fmod_sound);
            if (rel_rc == 0) {
                tr.fmod_sound = nullptr;
            }
        } else {
            tr.fmod_sound = nullptr;
        }
        if (stop_rc == 0 && rel_rc == 0) {
            it = tracks_.erase(it);
        } else {
            if (stop_rc == 0) tr.active = false;
            ++it;
        }
    }
    size_t write = 0;
    for (size_t i = 0; i < orphaned_fmod_handles_.size(); ++i) {
        void* snd = orphaned_fmod_handles_[i].first;
        void* ch  = orphaned_fmod_handles_[i].second;
        if (ch && g_fmod.Channel_Stop) {
            if (is_fmod_channel_already_stopped(g_fmod.Channel_Stop(ch))) ch = nullptr;
        }
        if (snd && g_fmod.Sound_Release) {
            if (g_fmod.Sound_Release(snd) == 0) snd = nullptr;
        }
        if (snd || ch) {
            orphaned_fmod_handles_[write++] = {snd, ch};
        }
    }
    orphaned_fmod_handles_.resize(write);
    if (tracks_.empty() && orphaned_fmod_handles_.empty()) {
        if (!fmod_system_ || !g_fmod.System_Release || g_fmod.System_Release(fmod_system_) == 0) {
            fmod_system_ = nullptr;
            fmod_init_attempted_ = false;
            fmod_init_failed_ = false;
            fmod_nosound_ = false;
            fmod_3d_ready_ = false;
        }
    }
    const bool clean = tracks_.empty() && orphaned_fmod_handles_.empty() && fmod_system_ == nullptr;
    teardown_pending_ = !clean;
    applied_game_volume_ = 1.0f;
    logged_game_volume_ = 1.0f;
    return clean;
#else
    tracks_.clear();
    return true;
#endif
}

nm_status_t LiveAudioManager::play_ogg(
    const char* virtual_or_disk_path_utf8,
    float       volume,
    int32_t     loop,
    int32_t*    out_handle,
    uint64_t    expected_host_epoch) {
    if (!virtual_or_disk_path_utf8 || virtual_or_disk_path_utf8[0] == '\0' || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const float clamped_vol = clamp_volume(volume);
    const bool do_loop = (loop != 0);

    // Snapshot overlay, dll_dir, and lifecycle epoch under mutex_ before calling external callbacks/I/O.
    OverlayAndChannels* overlay_snap = nullptr;
    std::string dll_dir_snap;
    uint64_t epoch_snap = 0;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!accepting_ || (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
            return NM_ERR_NOT_INITIALIZED;
        }
        overlay_snap = overlay_;
        dll_dir_snap = dll_dir_;
        epoch_snap = lifecycle_epoch_;
    }

    // Resolve audio bytes from overlay first (outside lock to avoid deadlock with managed callbacks).
    std::vector<uint8_t> audio_bytes;
    bool has_bytes = false;
    if (overlay_snap) {
        has_bytes = overlay_snap->resolve_file_overlay_owned(virtual_or_disk_path_utf8, audio_bytes);
    }
    (void)has_bytes;

#if defined(_WIN32)
    if (!has_bytes) {
        // Fallback: try direct disk path or relative to dll_dir.
        std::wstring direct_w = utf8_to_wide_audio(virtual_or_disk_path_utf8);
        has_bytes = read_file_bytes_win32(direct_w, audio_bytes);
        if (!has_bytes && !dll_dir_snap.empty()) {
            std::string rel = virtual_or_disk_path_utf8;
            std::replace(rel.begin(), rel.end(), '/', '\\');
            has_bytes = read_file_bytes_win32(utf8_to_wide_audio(dll_dir_snap + "\\" + rel), audio_bytes);
        }
    }
#endif

    std::lock_guard<std::mutex> lock(mutex_);
    if (!accepting_ || lifecycle_epoch_ != epoch_snap ||
        (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
        return NM_ERR_NOT_INITIALIZED;
    }
    // Pre-allocate the map node BEFORE creating any FMOD resources so insertion cannot throw
    // after live handles exist. Erase by iterator via TrackGuard on any early return.
    const int32_t handle = allocate_handle_locked();
    if (handle <= 0) {
        return NM_ERR_QUEUE_FULL;
    }
    std::unordered_map<int32_t, ActiveTrack>::iterator track_it;
    try {
        ActiveTrack tr{};
        tr.handle = handle;
        tr.path = virtual_or_disk_path_utf8;
        tr.volume = clamped_vol;
        tr.effective_volume = clamped_vol;
        tr.loop = do_loop;
        tr.active = false;
        track_it = tracks_.emplace(handle, std::move(tr)).first;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
    struct TrackGuard {
        std::unordered_map<int32_t, ActiveTrack>& map;
        std::unordered_map<int32_t, ActiveTrack>::iterator it;
        bool committed = false;
        ~TrackGuard() noexcept {
            if (!committed) map.erase(it);
        }
    } track_guard{tracks_, track_it};

#if defined(_WIN32)
    const FmodReadyState fmod_state = ensure_fmod_ready_locked();
    if (fmod_state == FmodReadyState::Failed && has_bytes && !audio_bytes.empty()) {
        return NM_ERR_NOT_INITIALIZED;
    }
    if (fmod_state == FmodReadyState::Ready && has_bytes && !audio_bytes.empty()) {
        if (!g_fmod.Channel_SetVolume) {
            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume unavailable for '%s'", virtual_or_disk_path_utf8);
            return NM_ERR_NOT_INITIALIZED;
        }
        const uint32_t mode = kFmodMode2D | kFmodModeCreateSample | kFmodModeOpenMemory |
                              (do_loop ? kFmodModeLoopNormal : kFmodModeLoopOff);
        FmodCreateSoundExInfo203 exinfo{};
        std::memset(&exinfo, 0, sizeof(exinfo));
        exinfo.cbsize = static_cast<int32_t>(sizeof(exinfo));
        exinfo.length = static_cast<uint32_t>(audio_bytes.size());

        void* sound = nullptr;
        int32_t rc = g_fmod.System_CreateSound(
            fmod_system_,
            reinterpret_cast<const char*>(audio_bytes.data()),
            mode,
            &exinfo,
            &sound);
        if (rc == 0 && sound) {
            if (do_loop && g_fmod.Sound_SetLoopCount) {
                (void)g_fmod.Sound_SetLoopCount(sound, -1);
            }
            void* channel = nullptr;
            rc = g_fmod.System_PlaySound(fmod_system_, sound, nullptr, 0, &channel);
            if (rc == 0 && channel) {
                const int32_t vol_rc = g_fmod.Channel_SetVolume(channel, clamped_vol);
                if (vol_rc != 0) {
                    const int32_t stop_rc = g_fmod.Channel_Stop ? g_fmod.Channel_Stop(channel) : 0;
                    const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
                    void* rem_snd = (rel_rc != 0) ? sound : nullptr;
                    void* rem_ch = !is_fmod_channel_already_stopped(stop_rc) ? channel : nullptr;
                    if ((rem_snd || rem_ch) && !record_orphan_fmod_handles_locked(rem_snd, rem_ch)) {
                        track_it->second.fmod_sound = rem_snd;
                        track_it->second.fmod_channel = rem_ch;
                        track_it->second.active = false;
                        track_guard.committed = true;
                    }
                    logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume failed for '%s' rc=%d", virtual_or_disk_path_utf8, vol_rc);
                    return map_fmod_status(vol_rc);
                }
                update_fmod_system_locked("2D");
                track_it->second.fmod_sound = sound;
                track_it->second.fmod_channel = channel;
                track_it->second.active = true;
                track_guard.committed = true;
                *out_handle = handle;
                logf_nothrow("INFO", "[AUDIO] Playing OGG '%s' (bytes=%zu, loop=%d, volume=%.2f, handle=%d, output=%s, fmod_rc=0)",
                             virtual_or_disk_path_utf8,
                             audio_bytes.size(),
                             do_loop ? 1 : 0,
                             clamped_vol,
                             handle,
                             fmod_nosound_ ? "nosound" : "default");
                return NM_OK;
            }
            const int32_t stop_rc = (channel && g_fmod.Channel_Stop) ? g_fmod.Channel_Stop(channel) : 0;
            const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
            void* rem_snd = (rel_rc != 0) ? sound : nullptr;
            void* rem_ch = (channel && !is_fmod_channel_already_stopped(stop_rc)) ? channel : nullptr;
            if ((rem_snd || rem_ch) && !record_orphan_fmod_handles_locked(rem_snd, rem_ch)) {
                track_it->second.fmod_sound = rem_snd;
                track_it->second.fmod_channel = rem_ch;
                track_it->second.active = false;
                track_guard.committed = true;
            }
            logf_nothrow("WARN", "[AUDIO] FMOD_System_PlaySound failed for '%s' rc=%d", virtual_or_disk_path_utf8, rc);
            return map_fmod_status(rc != 0 ? rc : 67 /* FMOD_ERR_UNINITIALIZED */);
        } else {
            const int32_t rel_rc = (sound && g_fmod.Sound_Release) ? g_fmod.Sound_Release(sound) : 0;
            if (sound && rel_rc != 0 && !record_orphan_fmod_handles_locked(sound, nullptr)) {
                track_it->second.fmod_sound = sound;
                track_it->second.fmod_channel = nullptr;
                track_it->second.active = false;
                track_guard.committed = true;
            }
            logf_nothrow("WARN", "[AUDIO] FMOD_System_CreateSound failed for '%s' (bytes=%zu) rc=%d",
                         virtual_or_disk_path_utf8, audio_bytes.size(), rc);
            return map_fmod_status(rc != 0 ? rc : 67 /* FMOD_ERR_UNINITIALIZED */);
        }
    } else if (fmod_system_ != nullptr && !has_bytes) {
        logf_nothrow("WARN", "[AUDIO] OGG '%s' not found in overlay or disk; returning fallback handle=%d",
                     virtual_or_disk_path_utf8, handle);
    }
#endif

    // Deterministic fallback handle (Linux tests, standalone Wine smoke without fmod.dll, or missing file).
    track_it->second.active = true;
    track_guard.committed = true;
    *out_handle = handle;
    logf_nothrow("INFO", "[AUDIO] Playing OGG '%s' (bytes=%zu, loop=%d, volume=%.2f, handle=%d, mode=fallback)",
                 virtual_or_disk_path_utf8,
                 audio_bytes.size(),
                 do_loop ? 1 : 0,
                 clamped_vol,
                 handle);
    return NM_OK;
}

nm_status_t LiveAudioManager::map_fmod_status(int32_t rc) noexcept {
    switch (rc) {
        case 29: // FMOD_ERR_INVALID_FLOAT
        case 30: // FMOD_ERR_INVALID_HANDLE
        case 31: // FMOD_ERR_INVALID_PARAM
        case 36: // FMOD_ERR_INVALID_VECTOR
            return NM_ERR_INVALID_ARG;
        case 67: // FMOD_ERR_UNINITIALIZED
            return NM_ERR_NOT_INITIALIZED;
        default:
            return NM_ERR_INVALID_DATA;
    }
}

void LiveAudioManager::resolve_play_3d_distances(
    float min_distance,
    float max_distance,
    float& out_min,
    float& out_max) noexcept {
    const float kDenormMin = std::numeric_limits<float>::denorm_min();
    const float kFltMax = std::numeric_limits<float>::max();
    if (std::isfinite(max_distance) && max_distance > 0.0f) {
        const double mx_d = std::min(static_cast<double>(max_distance), static_cast<double>(kFltMax));
        out_max = static_cast<float>(mx_d);
        if (std::isfinite(min_distance) && min_distance > 0.0f) {
            out_min = std::min(min_distance, kFltMax);
            if (out_min >= out_max) {
                const float mx_prev = std::nextafter(out_max, 0.0f);
                if (mx_prev > 0.0f) {
                    out_min = mx_prev;
                } else {
                    out_min = kDenormMin;
                    out_max = std::nextafter(kDenormMin, std::numeric_limits<float>::infinity());
                }
            }
        } else {
            double mn_d = std::min(100.0, mx_d * 0.1);
            out_min = static_cast<float>(mn_d);
            if (out_min <= 0.0f) {
                out_min = kDenormMin;
            }
            const float mx_prev = std::nextafter(out_max, 0.0f);
            if (mx_prev > 0.0f && out_min > mx_prev) {
                out_min = mx_prev;
            } else if (mx_prev <= 0.0f) {
                // Keep strict min < max even when max_distance == denorm_min().
                out_max = std::nextafter(out_min, std::numeric_limits<float>::infinity());
            }
        }
        return;
    }
    out_min = (std::isfinite(min_distance) && min_distance > 0.0f) ? min_distance : 100.0f;
    const double mx_d = std::max(static_cast<double>(out_min) * 10.0, 1000.0);
    out_max = static_cast<float>(std::min(mx_d, static_cast<double>(kFltMax)));
    if (out_min >= out_max) {
        // Keep min < max even when min_distance == FLT_MAX and max_distance == 0.0f.
        out_min = std::nextafter(out_max, 0.0f);
    }
}

bool LiveAudioManager::resolve_channel_3d_distances(
    float cur_min,
    float cur_max,
    float min_distance,
    float max_distance,
    float& out_min,
    float& out_max) noexcept {
    out_min = cur_min;
    out_max = cur_max;
    const bool has_min = std::isfinite(min_distance) && min_distance > 0.0f;
    const bool has_max = std::isfinite(max_distance) && max_distance > 0.0f;
    if (!has_min && !has_max) {
        return true;
    }
    if (has_min) {
        out_min = min_distance;
    }
    if (has_max) {
        if (max_distance <= out_min) {
            return false;
        }
        out_max = max_distance;
    } else if (out_min >= out_max) {
        // When max_distance == 0.0f and min_distance >= existing max_dist, bump max_dist to keep min < max.
        const double bumped = std::max(static_cast<double>(out_min) * 10.0, static_cast<double>(out_max));
        out_max = static_cast<float>(std::min(bumped, static_cast<double>(std::numeric_limits<float>::max())));
        if (out_min >= out_max) {
            out_min = std::nextafter(out_max, 0.0f);
        }
    }
    return true;
}

LiveAudioManager::ChannelSet3DAttrTestFn LiveAudioManager::set_channel_3d_attr_fn_for_tests(ChannelSet3DAttrTestFn fn) noexcept {
#if defined(_WIN32)
    auto* cast_fn = reinterpret_cast<FmodChannelSet3DAttrFn>(fn);
    const auto real_fn = g_fmod.real_Channel_Set3DAttributes.load(std::memory_order_acquire);
    g_fmod.Channel_Set3DAttributes_is_override.store(
        cast_fn != nullptr && cast_fn != real_fn, std::memory_order_release);
    auto* prev = g_fmod.Channel_Set3DAttributes.exchange(
        cast_fn,
        std::memory_order_acq_rel);
    return reinterpret_cast<ChannelSet3DAttrTestFn>(prev);
#else
    (void)fn;
    return nullptr;
#endif
}

LiveAudioManager::ChannelSet3DMinMaxDistTestFn LiveAudioManager::set_channel_3d_minmax_fn_for_tests(ChannelSet3DMinMaxDistTestFn fn) noexcept {
#if defined(_WIN32)
    auto* cast_fn = reinterpret_cast<FmodChannelSet3DMinMaxDistFn>(fn);
    const auto real_fn = g_fmod.real_Channel_Set3DMinMaxDistance.load(std::memory_order_acquire);
    g_fmod.Channel_Set3DMinMaxDistance_is_override.store(
        cast_fn != nullptr && cast_fn != real_fn, std::memory_order_release);
    auto* prev = g_fmod.Channel_Set3DMinMaxDistance.exchange(
        cast_fn,
        std::memory_order_acq_rel);
    return reinterpret_cast<ChannelSet3DMinMaxDistTestFn>(prev);
#else
    (void)fn;
    return nullptr;
#endif
}

#if defined(_WIN32)
void LiveAudioManager::store_loaded_3d_exports_for_tests(
    ChannelSet3DAttrTestFn       attr_fn,
    ChannelSet3DMinMaxDistTestFn dist_fn) noexcept {
    store_loaded_3d_exports(
        reinterpret_cast<FmodChannelSet3DAttrFn>(attr_fn),
        reinterpret_cast<FmodChannelSet3DMinMaxDistFn>(dist_fn));
}

LiveAudioManager::ChannelSet3DAttrTestFn LiveAudioManager::get_real_channel_3d_attr_fn_for_tests() noexcept {
    return reinterpret_cast<ChannelSet3DAttrTestFn>(
        g_fmod.real_Channel_Set3DAttributes.load(std::memory_order_acquire));
}

LiveAudioManager::ChannelSet3DMinMaxDistTestFn LiveAudioManager::get_real_channel_3d_minmax_fn_for_tests() noexcept {
    return reinterpret_cast<ChannelSet3DMinMaxDistTestFn>(
        g_fmod.real_Channel_Set3DMinMaxDistance.load(std::memory_order_acquire));
}

LiveAudioManager::ChannelSet3DAttrTestFn LiveAudioManager::get_active_channel_3d_attr_fn_for_tests() noexcept {
    return reinterpret_cast<ChannelSet3DAttrTestFn>(
        g_fmod.Channel_Set3DAttributes.load(std::memory_order_acquire));
}

LiveAudioManager::ChannelSet3DMinMaxDistTestFn LiveAudioManager::get_active_channel_3d_minmax_fn_for_tests() noexcept {
    return reinterpret_cast<ChannelSet3DMinMaxDistTestFn>(
        g_fmod.Channel_Set3DMinMaxDistance.load(std::memory_order_acquire));
}

void LiveAudioManager::seed_fmod_for_play_3d_tests(
    void*                     fake_system,
    bool                      fmod_3d_ready,
    const FmodPlay3DTestApi&  api,
    OverlayAndChannels*       overlay,
    FmodPlay3DTestApi*        out_prev) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    if (out_prev) {
        out_prev->create_sound = reinterpret_cast<decltype(out_prev->create_sound)>(g_fmod.System_CreateSound);
        out_prev->play_sound = reinterpret_cast<decltype(out_prev->play_sound)>(g_fmod.System_PlaySound);
        out_prev->sound_release = reinterpret_cast<decltype(out_prev->sound_release)>(g_fmod.Sound_Release);
        out_prev->sound_set_3d_minmax = g_fmod.Sound_Set3DMinMaxDistance;
        out_prev->channel_stop = g_fmod.Channel_Stop;
        out_prev->channel_set_volume = g_fmod.Channel_SetVolume;
        out_prev->channel_set_paused = g_fmod.Channel_SetPaused;
        out_prev->channel_is_playing = g_fmod.Channel_IsPlaying;
        out_prev->system_update = g_fmod.System_Update;
        out_prev->system_release = g_fmod.System_Release;
    }
    overlay_ = overlay;
    fmod_system_ = fake_system;
    fmod_3d_ready_ = fmod_3d_ready;
    fmod_init_attempted_ = true;
    g_fmod.System_CreateSound = reinterpret_cast<FmodSystemCreateSoundFn>(api.create_sound);
    g_fmod.System_PlaySound = reinterpret_cast<FmodSystemPlaySoundFn>(api.play_sound);
    g_fmod.Sound_Release = reinterpret_cast<FmodSoundReleaseFn>(api.sound_release);
    g_fmod.Sound_Set3DMinMaxDistance = api.sound_set_3d_minmax;
    g_fmod.Channel_Stop = api.channel_stop;
    g_fmod.Channel_SetVolume = api.channel_set_volume;
    g_fmod.Channel_SetPaused = api.channel_set_paused;
    g_fmod.Channel_IsPlaying = api.channel_is_playing;
    g_fmod.System_Update = api.system_update;
    g_fmod.System_Release = api.system_release;
}

void LiveAudioManager::clear_fmod_for_play_3d_tests(const FmodPlay3DTestApi* restore) noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    tracks_.clear();
    orphaned_fmod_handles_.clear();
    fmod_system_ = nullptr;
    fmod_3d_ready_ = false;
    fmod_init_attempted_ = false;
    fmod_init_failed_ = false;
    teardown_pending_ = false;
    overlay_ = nullptr;
    if (restore) {
        g_fmod.System_CreateSound = reinterpret_cast<FmodSystemCreateSoundFn>(restore->create_sound);
        g_fmod.System_PlaySound = reinterpret_cast<FmodSystemPlaySoundFn>(restore->play_sound);
        g_fmod.Sound_Release = reinterpret_cast<FmodSoundReleaseFn>(restore->sound_release);
        g_fmod.Sound_Set3DMinMaxDistance = restore->sound_set_3d_minmax;
        g_fmod.Channel_Stop = restore->channel_stop;
        g_fmod.Channel_SetVolume = restore->channel_set_volume;
        g_fmod.Channel_SetPaused = restore->channel_set_paused;
        g_fmod.Channel_IsPlaying = restore->channel_is_playing;
        g_fmod.System_Update = restore->system_update;
        g_fmod.System_Release = restore->system_release;
    } else {
        g_fmod.System_CreateSound = nullptr;
        g_fmod.System_PlaySound = nullptr;
        g_fmod.Sound_Release = nullptr;
        g_fmod.Sound_Set3DMinMaxDistance = nullptr;
        g_fmod.Channel_Stop = nullptr;
        g_fmod.Channel_SetVolume = nullptr;
        g_fmod.Channel_SetPaused = nullptr;
        g_fmod.Channel_IsPlaying = nullptr;
        g_fmod.System_Update = nullptr;
        g_fmod.System_Release = nullptr;
    }
}
#endif

int32_t LiveAudioManager::seed_native_3d_track_for_tests(float x, float y, float z, float min_dist, float max_dist,
                                                         bool is_fake_for_tests) {
    std::lock_guard<std::mutex> lock(mutex_);
    const int32_t handle = allocate_handle_locked();
    ActiveTrack tr{};
    tr.handle = handle;
    tr.fmod_channel = reinterpret_cast<void*>(static_cast<uintptr_t>(0x1234));
    tr.active = true;
    tr.is_3d = true;
    tr.native_3d = true;
    tr.is_fake_for_tests = is_fake_for_tests;
    tr.owns_fmod_handles = false;
    tr.pos_x = x;
    tr.pos_y = y;
    tr.pos_z = z;
    tr.min_dist = min_dist;
    tr.max_dist = max_dist;
    tracks_[handle] = std::move(tr);
    return handle;
}

bool LiveAudioManager::get_track_3d_for_tests(int32_t handle, float& out_x, float& out_y, float& out_z,
                                              float& out_min, float& out_max) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(handle);
    if (it == tracks_.end()) return false;
    out_x = it->second.pos_x;
    out_y = it->second.pos_y;
    out_z = it->second.pos_z;
    out_min = it->second.min_dist;
    out_max = it->second.max_dist;
    return true;
}

float LiveAudioManager::compute_3d_attenuation(
    float base_volume,
    float src_x, float src_y, float src_z,
    float listener_x, float listener_y, float listener_z,
    float min_distance,
    float max_distance) noexcept {
    const float vol = clamp_volume(base_volume);
    if (vol <= 0.0f) return 0.0f;
    if (!std::isfinite(src_x) || !std::isfinite(src_y) || !std::isfinite(src_z) ||
        !std::isfinite(listener_x) || !std::isfinite(listener_y) || !std::isfinite(listener_z)) {
        return 0.0f;
    }
    const bool has_min = std::isfinite(min_distance) && min_distance > 0.0f;
    const bool has_max = std::isfinite(max_distance) && max_distance > 0.0f;
    const double mn = has_min
        ? static_cast<double>(min_distance)
        : (has_max ? std::max(static_cast<double>(std::numeric_limits<float>::denorm_min()),
                              std::min(100.0, static_cast<double>(max_distance) * 0.1))
                   : 100.0);
    const double mx = (has_max && static_cast<double>(max_distance) >= mn)
        ? static_cast<double>(max_distance)
        : (mn * 10.0);
    const double dx = static_cast<double>(src_x) - static_cast<double>(listener_x);
    const double dy = static_cast<double>(src_y) - static_cast<double>(listener_y);
    const double dz = static_cast<double>(src_z) - static_cast<double>(listener_z);
    const double dist = std::sqrt(dx * dx + dy * dy + dz * dz);
    if (!std::isfinite(dist) || dist >= mx) return 0.0f;
    if (dist <= mn) return vol;
    const double t = (dist - mn) / (mx - mn);
    return clamp_volume(static_cast<float>(static_cast<double>(vol) * (1.0 - t)));
}

#if defined(_WIN32)
void LiveAudioManager::update_fmod_system_locked(const char* context) noexcept {
    if (!fmod_system_ || teardown_pending_ || fmod_init_failed_ || !g_fmod.System_Update) return;
    const int32_t upd_rc = g_fmod.System_Update(fmod_system_);
    if (upd_rc != 0) {
        const uint64_t fails = ++system_update_fail_count_;
        if (fails == 1 || (fails % 60) == 0) {
            char msg[192];
            if (context && context[0] != '\0') {
                std::snprintf(msg, sizeof(msg),
                              "[AUDIO] FMOD_System_Update(%s) failed rc=%d (failures=%llu)",
                              context, upd_rc, static_cast<unsigned long long>(fails));
            } else {
                std::snprintf(msg, sizeof(msg),
                              "[AUDIO] FMOD_System_Update failed rc=%d (failures=%llu)",
                              upd_rc, static_cast<unsigned long long>(fails));
            }
            log_nothrow("WARN", msg);
        }
    } else {
        system_update_fail_count_ = 0;
    }
}
#endif

int32_t LiveAudioManager::update_fallback_3d_volumes_locked() {
    int32_t first_rc = 0;
    for (auto it = tracks_.begin(); it != tracks_.end();) {
        auto& tr = it->second;
        if (!tr.active || !tr.is_3d || tr.native_3d) {
            ++it;
            continue;
        }
        const float next_eff = compute_3d_attenuation(
            tr.volume,
            tr.pos_x, tr.pos_y, tr.pos_z,
            listener_pos_[0], listener_pos_[1], listener_pos_[2],
            tr.min_dist, tr.max_dist);
#if defined(_WIN32)
        if (!tr.is_fake_for_tests && tr.owns_fmod_handles && tr.fmod_channel && g_fmod.Channel_SetVolume) {
            const int32_t vol_rc = g_fmod.Channel_SetVolume(tr.fmod_channel, next_eff);
            if (vol_rc != 0) {
                if (is_fmod_channel_already_stopped(vol_rc)) {
                    int32_t rel_rc = 0;
                    if (tr.fmod_sound && g_fmod.Sound_Release) {
                        rel_rc = g_fmod.Sound_Release(tr.fmod_sound);
                        if (rel_rc == 0) {
                            tr.fmod_sound = nullptr;
                        }
                    }
                    if (rel_rc != 0) {
                        tr.active = false;
                        tr.fmod_channel = nullptr;
                        if (first_rc == 0) first_rc = rel_rc;
                        logf_nothrow("WARN", "[AUDIO] FMOD_Sound_Release(fallback-3D stolen) failed rc=%d", rel_rc);
                        ++it;
                    } else {
                        it = tracks_.erase(it);
                    }
                    continue;
                }
                if (first_rc == 0) first_rc = vol_rc;
                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(fallback-3D) failed rc=%d", vol_rc);
                ++it;
                continue;
            }
        }
#endif
        tr.effective_volume = next_eff;
        ++it;
    }
    return first_rc;
}

nm_status_t LiveAudioManager::play_ogg_3d(
    const char* virtual_or_disk_path_utf8,
    float       x,
    float       y,
    float       z,
    float       volume,
    float       min_distance,
    float       max_distance,
    int32_t     loop,
    int32_t*    out_handle,
    uint64_t    expected_host_epoch) {
    if (!virtual_or_disk_path_utf8 || virtual_or_disk_path_utf8[0] == '\0' || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }
    if (!std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) || !std::isfinite(volume) ||
        !std::isfinite(min_distance) || !std::isfinite(max_distance) ||
        min_distance < 0.0f || max_distance < 0.0f ||
        (max_distance > 0.0f && min_distance > 0.0f && max_distance <= min_distance)) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const float clamped_vol = clamp_volume(volume);
    float mn = 0.0f;
    float mx = 0.0f;
    resolve_play_3d_distances(min_distance, max_distance, mn, mx);
    const bool do_loop = (loop != 0);

    OverlayAndChannels* overlay_snap = nullptr;
    std::string dll_dir_snap;
    uint64_t epoch_snap = 0;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!accepting_ || (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
            return NM_ERR_NOT_INITIALIZED;
        }
        overlay_snap = overlay_;
        dll_dir_snap = dll_dir_;
        epoch_snap = lifecycle_epoch_;
    }

    std::vector<uint8_t> audio_bytes;
    bool has_bytes = false;
    if (overlay_snap) {
        has_bytes = overlay_snap->resolve_file_overlay_owned(virtual_or_disk_path_utf8, audio_bytes);
    }
    (void)has_bytes;

#if defined(_WIN32)
    if (!has_bytes) {
        std::wstring direct_w = utf8_to_wide_audio(virtual_or_disk_path_utf8);
        has_bytes = read_file_bytes_win32(direct_w, audio_bytes);
        if (!has_bytes && !dll_dir_snap.empty()) {
            std::string rel = virtual_or_disk_path_utf8;
            std::replace(rel.begin(), rel.end(), '/', '\\');
            has_bytes = read_file_bytes_win32(utf8_to_wide_audio(dll_dir_snap + "\\" + rel), audio_bytes);
        }
    }
#endif

    std::lock_guard<std::mutex> lock(mutex_);
    if (!accepting_ || lifecycle_epoch_ != epoch_snap ||
        (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
        return NM_ERR_NOT_INITIALIZED;
    }
    const float fallback_eff = compute_3d_attenuation(
        clamped_vol, x, y, z, listener_pos_[0], listener_pos_[1], listener_pos_[2], mn, mx);
    const int32_t handle = allocate_handle_locked();
    if (handle <= 0) {
        return NM_ERR_QUEUE_FULL;
    }
    std::unordered_map<int32_t, ActiveTrack>::iterator track_it;
    try {
        ActiveTrack tr{};
        tr.handle = handle;
        tr.path = virtual_or_disk_path_utf8;
        tr.volume = clamped_vol;
        tr.effective_volume = fallback_eff;
        tr.loop = do_loop;
        tr.active = false;
        tr.is_3d = true;
        tr.pos_x = x;
        tr.pos_y = y;
        tr.pos_z = z;
        tr.min_dist = mn;
        tr.max_dist = mx;
        track_it = tracks_.emplace(handle, std::move(tr)).first;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
    struct TrackGuard {
        std::unordered_map<int32_t, ActiveTrack>& map;
        std::unordered_map<int32_t, ActiveTrack>::iterator it;
        bool committed = false;
        ~TrackGuard() noexcept {
            if (!committed) map.erase(it);
        }
    } track_guard{tracks_, track_it};

#if defined(_WIN32)
    const FmodReadyState fmod_state = ensure_fmod_ready_locked();
    if (fmod_state == FmodReadyState::Failed && has_bytes && !audio_bytes.empty()) {
        return NM_ERR_NOT_INITIALIZED;
    }
    if (fmod_state == FmodReadyState::Ready && has_bytes && !audio_bytes.empty()) {
        if (!g_fmod.Channel_SetVolume) {
            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(3D) unavailable for '%s'", virtual_or_disk_path_utf8);
            return NM_ERR_NOT_INITIALIZED;
        }
        const bool use_native_3d = fmod_3d_ready_;
        const uint32_t mode =
            (use_native_3d ? (kFmodMode3D | kFmodMode3DLinearRolloff) : kFmodMode2D) |
            kFmodModeCreateSample | kFmodModeOpenMemory |
            (do_loop ? kFmodModeLoopNormal : kFmodModeLoopOff);

        FmodCreateSoundExInfo203 exinfo{};
        std::memset(&exinfo, 0, sizeof(exinfo));
        exinfo.cbsize = static_cast<int32_t>(sizeof(exinfo));
        exinfo.length = static_cast<uint32_t>(audio_bytes.size());

        void* sound = nullptr;
        int32_t rc = g_fmod.System_CreateSound(
            fmod_system_,
            reinterpret_cast<const char*>(audio_bytes.data()),
            mode,
            &exinfo,
            &sound);
        if (rc == 0 && sound) {
            if (do_loop && g_fmod.Sound_SetLoopCount) {
                const int32_t loop_rc = g_fmod.Sound_SetLoopCount(sound, -1);
                if (loop_rc != 0) {
                    logf_nothrow("WARN", "[AUDIO] FMOD_Sound_SetLoopCount(3D) failed rc=%d", loop_rc);
                }
            }
            if (use_native_3d && g_fmod.Sound_Set3DMinMaxDistance) {
                const int32_t sdist_rc = g_fmod.Sound_Set3DMinMaxDistance(sound, mn, mx);
                if (sdist_rc != 0) {
                    const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
                    if (rel_rc != 0 && !record_orphan_fmod_handles_locked(sound, nullptr)) {
                        track_it->second.fmod_sound = sound;
                        track_it->second.fmod_channel = nullptr;
                        track_it->second.active = false;
                        track_guard.committed = true;
                    }
                    logf_nothrow("WARN", "[AUDIO] FMOD_Sound_Set3DMinMaxDistance(3D) failed rc=%d", sdist_rc);
                    return map_fmod_status(sdist_rc);
                }
            }
            void* channel = nullptr;
            rc = g_fmod.System_PlaySound(fmod_system_, sound, nullptr, use_native_3d ? 1 : 0, &channel);
            if (rc == 0 && channel) {
                if (use_native_3d) {
                    const FmodVec3 pos{x, y, z};
                    const FmodVec3 vel{0.0f, 0.0f, 0.0f};
                    int32_t setup_rc = 0;
                    if (auto set_dist_fn = g_fmod.Channel_Set3DMinMaxDistance.load(std::memory_order_acquire)) {
                        const int32_t dist_rc = set_dist_fn(channel, mn, mx);
                        if (dist_rc != 0) {
                            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DMinMaxDistance(3D) failed rc=%d", dist_rc);
                            setup_rc = dist_rc;
                        }
                    }
                    if (setup_rc == 0) {
                        if (auto set_attr_fn = g_fmod.Channel_Set3DAttributes.load(std::memory_order_acquire)) {
                            const int32_t attr_rc = set_attr_fn(channel, &pos, &vel);
                            if (attr_rc != 0) {
                                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DAttributes(3D) failed rc=%d", attr_rc);
                                setup_rc = attr_rc;
                            }
                        } else {
                            setup_rc = 67; // FMOD_ERR_UNINITIALIZED -> NM_ERR_NOT_INITIALIZED
                            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DAttributes(3D) unavailable rc=%d", setup_rc);
                        }
                    }
                    if (setup_rc == 0) {
                        const int32_t vol_rc = g_fmod.Channel_SetVolume(channel, clamped_vol);
                        if (vol_rc != 0) {
                            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(3D) failed rc=%d", vol_rc);
                            setup_rc = vol_rc;
                        }
                    }
                    if (setup_rc == 0) {
                        if (g_fmod.Channel_SetPaused) {
                            const int32_t pause_rc = g_fmod.Channel_SetPaused(channel, 0);
                            if (pause_rc != 0) {
                                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetPaused(3D) failed rc=%d", pause_rc);
                                setup_rc = pause_rc;
                            }
                        } else {
                            setup_rc = 67; // FMOD_ERR_UNINITIALIZED -> NM_ERR_NOT_INITIALIZED
                            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetPaused(3D) unavailable rc=%d", setup_rc);
                        }
                    }
                    if (setup_rc != 0) {
                        const int32_t stop_rc = g_fmod.Channel_Stop ? g_fmod.Channel_Stop(channel) : 0;
                        const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
                        void* rem_snd = (rel_rc != 0) ? sound : nullptr;
                        void* rem_ch = !is_fmod_channel_already_stopped(stop_rc) ? channel : nullptr;
                        if ((rem_snd || rem_ch) && !record_orphan_fmod_handles_locked(rem_snd, rem_ch)) {
                            track_it->second.fmod_sound = rem_snd;
                            track_it->second.fmod_channel = rem_ch;
                            track_it->second.active = false;
                            track_guard.committed = true;
                        }
                        return map_fmod_status(setup_rc);
                    }
                } else {
                    const int32_t vol_rc = g_fmod.Channel_SetVolume(channel, fallback_eff);
                    if (vol_rc != 0) {
                        const int32_t stop_rc = g_fmod.Channel_Stop ? g_fmod.Channel_Stop(channel) : 0;
                        const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
                        void* rem_snd = (rel_rc != 0) ? sound : nullptr;
                        void* rem_ch = !is_fmod_channel_already_stopped(stop_rc) ? channel : nullptr;
                        if ((rem_snd || rem_ch) && !record_orphan_fmod_handles_locked(rem_snd, rem_ch)) {
                            track_it->second.fmod_sound = rem_snd;
                            track_it->second.fmod_channel = rem_ch;
                            track_it->second.active = false;
                            track_guard.committed = true;
                        }
                        logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(3D-fallback) failed rc=%d", vol_rc);
                        return map_fmod_status(vol_rc);
                    }
                }
                update_fmod_system_locked("3D");
                track_it->second.fmod_sound = sound;
                track_it->second.fmod_channel = channel;
                track_it->second.effective_volume = use_native_3d ? clamped_vol : fallback_eff;
                track_it->second.native_3d = use_native_3d;
                track_it->second.active = true;
                track_guard.committed = true;
                *out_handle = handle;
                logf_nothrow("INFO", "[AUDIO] Playing OGG 3D '%s' (bytes=%zu, loop=%d, volume=%.2f, pos=(%.1f,%.1f,%.1f), handle=%d, output=%s, native_3d=%d, fmod_rc=0)",
                             virtual_or_disk_path_utf8,
                             audio_bytes.size(),
                             do_loop ? 1 : 0,
                             clamped_vol,
                             x, y, z,
                             handle,
                             fmod_nosound_ ? "nosound" : "default",
                             use_native_3d ? 1 : 0);
                return NM_OK;
            }
            const int32_t stop_rc = (channel && g_fmod.Channel_Stop) ? g_fmod.Channel_Stop(channel) : 0;
            const int32_t rel_rc = g_fmod.Sound_Release ? g_fmod.Sound_Release(sound) : 0;
            void* rem_snd = (rel_rc != 0) ? sound : nullptr;
            void* rem_ch = (channel && !is_fmod_channel_already_stopped(stop_rc)) ? channel : nullptr;
            if ((rem_snd || rem_ch) && !record_orphan_fmod_handles_locked(rem_snd, rem_ch)) {
                track_it->second.fmod_sound = rem_snd;
                track_it->second.fmod_channel = rem_ch;
                track_it->second.active = false;
                track_guard.committed = true;
            }
            logf_nothrow("WARN", "[AUDIO] FMOD_System_PlaySound(3D) failed for '%s' rc=%d", virtual_or_disk_path_utf8, rc);
            return map_fmod_status(rc != 0 ? rc : 67 /* FMOD_ERR_UNINITIALIZED */);
        } else {
            const int32_t rel_rc = (sound && g_fmod.Sound_Release) ? g_fmod.Sound_Release(sound) : 0;
            if (sound && rel_rc != 0 && !record_orphan_fmod_handles_locked(sound, nullptr)) {
                track_it->second.fmod_sound = sound;
                track_it->second.fmod_channel = nullptr;
                track_it->second.active = false;
                track_guard.committed = true;
            }
            logf_nothrow("WARN", "[AUDIO] FMOD_System_CreateSound(3D) failed for '%s' (bytes=%zu) rc=%d",
                         virtual_or_disk_path_utf8, audio_bytes.size(), rc);
            return map_fmod_status(rc != 0 ? rc : 67 /* FMOD_ERR_UNINITIALIZED */);
        }
    } else if (fmod_system_ != nullptr && !has_bytes) {
        logf_nothrow("WARN", "[AUDIO] OGG 3D '%s' not found in overlay or disk; returning fallback handle=%d",
                     virtual_or_disk_path_utf8, handle);
    }
#endif

    track_it->second.active = true;
    track_guard.committed = true;
    *out_handle = handle;
    logf_nothrow("INFO", "[AUDIO] Playing OGG 3D '%s' (bytes=%zu, loop=%d, volume=%.2f, pos=(%.1f,%.1f,%.1f), handle=%d, mode=fallback)",
                 virtual_or_disk_path_utf8,
                 audio_bytes.size(),
                 do_loop ? 1 : 0,
                 clamped_vol,
                 x, y, z,
                 handle);
    return NM_OK;
}

nm_status_t LiveAudioManager::set_channel_3d_attributes(
    int32_t channel_handle,
    float   x,
    float   y,
    float   z,
    float   min_distance,
    float   max_distance) {
    if (channel_handle <= 0 || !std::isfinite(x) || !std::isfinite(y) || !std::isfinite(z) ||
        !std::isfinite(min_distance) || !std::isfinite(max_distance) ||
        min_distance < 0.0f || max_distance < 0.0f ||
        (max_distance > 0.0f && min_distance > 0.0f && max_distance <= min_distance)) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(channel_handle);
    if (it == tracks_.end() || !it->second.active) {
        return NM_ERR_NOT_FOUND;
    }
    auto& tr = it->second;
    float new_min = tr.min_dist;
    float new_max = tr.max_dist;
    if (!resolve_channel_3d_distances(tr.min_dist, tr.max_dist, min_distance, max_distance, new_min, new_max)) {
        return NM_ERR_INVALID_ARG;
    }
    const bool min_max_changed = (new_min != tr.min_dist) || (new_max != tr.max_dist);
#if defined(_WIN32)
    auto set_attr_fn = g_fmod.Channel_Set3DAttributes.load(std::memory_order_acquire);
    if (tr.native_3d && tr.fmod_channel && set_attr_fn) {
        const bool is_test_override = g_fmod.Channel_Set3DAttributes_is_override.load(std::memory_order_acquire);
        if ((tr.is_fake_for_tests || !tr.owns_fmod_handles) && !is_test_override) {
            return NM_OK;
        }
        auto set_dist_fn = g_fmod.Channel_Set3DMinMaxDistance.load(std::memory_order_acquire);
        const bool is_dist_override = g_fmod.Channel_Set3DMinMaxDistance_is_override.load(std::memory_order_acquire);
        if (!tr.owns_fmod_handles && !is_dist_override) {
            set_dist_fn = nullptr;
        }
        bool dist_applied = false;
        if (!tr.is_fake_for_tests && min_max_changed && set_dist_fn) {
            const int32_t dist_rc = set_dist_fn(tr.fmod_channel, new_min, new_max);
            if (dist_rc != 0) {
                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DMinMaxDistance failed rc=%d", dist_rc);
                return map_fmod_status(dist_rc);
            }
            dist_applied = true;
        }
        const FmodVec3 pos{x, y, z};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        const int32_t attr_rc = set_attr_fn(tr.fmod_channel, &pos, &vel);
        if (attr_rc != 0) {
            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DAttributes failed rc=%d", attr_rc);
            if (dist_applied) {
                const int32_t rb_rc = set_dist_fn(tr.fmod_channel, tr.min_dist, tr.max_dist);
                if (rb_rc != 0) {
                    logf_nothrow("WARN", "[AUDIO] FMOD_Channel_Set3DMinMaxDistance rollback failed rc=%d", rb_rc);
                    tr.min_dist = new_min;
                    tr.max_dist = new_max;
                }
            }
            return map_fmod_status(attr_rc);
        }
        tr.is_3d = true;
        tr.pos_x = x;
        tr.pos_y = y;
        tr.pos_z = z;
        if (dist_applied || tr.is_fake_for_tests) {
            tr.min_dist = new_min;
            tr.max_dist = new_max;
        }
        update_fmod_system_locked("set_channel_3d");
        return NM_OK;
    }
#endif
    (void)min_max_changed;
    const float next_eff = compute_3d_attenuation(
        tr.volume, x, y, z,
        listener_pos_[0], listener_pos_[1], listener_pos_[2],
        new_min, new_max);
#if defined(_WIN32)
    if (!tr.is_fake_for_tests && tr.owns_fmod_handles && tr.fmod_channel) {
        if (!g_fmod.Channel_SetVolume) {
            return NM_ERR_NOT_INITIALIZED;
        }
        const int32_t vol_rc = g_fmod.Channel_SetVolume(tr.fmod_channel, next_eff);
        if (vol_rc != 0) {
            logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(set_channel_3d) failed rc=%d", vol_rc);
            return map_fmod_status(vol_rc);
        }
    }
#endif
    tr.is_3d = true;
    tr.pos_x = x;
    tr.pos_y = y;
    tr.pos_z = z;
    tr.min_dist = new_min;
    tr.max_dist = new_max;
    tr.effective_volume = next_eff;
    return NM_OK;
}

void LiveAudioManager::orthogonalize_listener_axes(
    float& fwd_x, float& fwd_y, float& fwd_z,
    float& up_x,  float& up_y,  float& up_z) noexcept {
    auto normalize3 = [](float& vx, float& vy, float& vz, float dx, float dy, float dz) -> bool {
        const float scale = std::max(std::fabs(vx), std::max(std::fabs(vy), std::fabs(vz)));
        if (!std::isfinite(scale) || scale <= 1e-6f) {
            vx = dx; vy = dy; vz = dz;
            return false;
        }
        vx /= scale; vy /= scale; vz /= scale;
        const float len = std::sqrt(vx * vx + vy * vy + vz * vz);
        if (std::isfinite(len) && len > 1e-6f) {
            vx /= len; vy /= len; vz /= len;
            return true;
        }
        vx = dx; vy = dy; vz = dz;
        return false;
    };
    (void)normalize3(fwd_x, fwd_y, fwd_z, 0.0f, 1.0f, 0.0f);
    // Normalize `up` before Gram-Schmidt projection to avoid catastrophic cancellation or ±Inf
    // overflow when callers pass large unnormalized vectors nearly parallel to `fwd`.
    (void)normalize3(up_x, up_y, up_z, 0.0f, 0.0f, -1.0f);
    // Gram-Schmidt orthogonalization: remove any component of `up` parallel to `fwd`
    // (FMOD_System_Set3DListenerAttributes rejects non-perpendicular vectors with FMOD_ERR_INVALID_VECTOR (36 / 0x24)).
    // Trigger the perpendicular fallback axis when |dot| > 0.99f (matching EngineServices.cs) to avoid
    // float32 cancellation on non-axis-aligned near-collinear inputs.
    const float dot = up_x * fwd_x + up_y * fwd_y + up_z * fwd_z;
    bool use_fallback = (std::fabs(dot) > 0.99f);
    if (!use_fallback) {
        up_x -= dot * fwd_x;
        up_y -= dot * fwd_y;
        up_z -= dot * fwd_z;
        use_fallback = !normalize3(up_x, up_y, up_z, 0.0f, 0.0f, -1.0f);
    }
    if (use_fallback) {
        // Input `up` was zero or near-collinear with `fwd` — pick PoE's Z-down world_up (0, 0, -1)
        // when non-collinear, otherwise fall back to (0, 1, 0).
        if (std::fabs(fwd_z) < 0.9f) {
            up_x = 0.0f; up_y = 0.0f; up_z = -1.0f;
        } else {
            up_x = 0.0f; up_y = 1.0f; up_z = 0.0f;
        }
        const float d2 = up_x * fwd_x + up_y * fwd_y + up_z * fwd_z;
        up_x -= d2 * fwd_x;
        up_y -= d2 * fwd_y;
        up_z -= d2 * fwd_z;
        (void)normalize3(up_x, up_y, up_z, 0.0f, 0.0f, -1.0f);
    }
}

nm_status_t LiveAudioManager::set_listener_3d_attributes(
    float pos_x, float pos_y, float pos_z,
    float fwd_x, float fwd_y, float fwd_z,
    float up_x,  float up_y,  float up_z) {
    if (!std::isfinite(pos_x) || !std::isfinite(pos_y) || !std::isfinite(pos_z) ||
        !std::isfinite(fwd_x) || !std::isfinite(fwd_y) || !std::isfinite(fwd_z) ||
        !std::isfinite(up_x)  || !std::isfinite(up_y)  || !std::isfinite(up_z)) {
        return NM_ERR_INVALID_ARG;
    }
    orthogonalize_listener_axes(fwd_x, fwd_y, fwd_z, up_x, up_y, up_z);

    std::lock_guard<std::mutex> lock(mutex_);
#if defined(_WIN32)
    if (fmod_system_ && !teardown_pending_ && !fmod_init_failed_ && fmod_3d_ready_ && g_fmod.System_Set3DListenerAttributes) {
        const FmodVec3 pos{pos_x, pos_y, pos_z};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        const FmodVec3 fwd{fwd_x, fwd_y, fwd_z};
        const FmodVec3 up{up_x, up_y, up_z};
        const int32_t rc = g_fmod.System_Set3DListenerAttributes(fmod_system_, 0, &pos, &vel, &fwd, &up);
        if (rc != 0) {
            const uint64_t fails = ++listener_attr_fail_count_;
            if (fails == 1 || (fails % 60) == 0) {
                char msg[160];
                std::snprintf(msg, sizeof(msg),
                              "[AUDIO] FMOD_System_Set3DListenerAttributes failed rc=%d (failures=%llu)",
                              rc, static_cast<unsigned long long>(fails));
                log_nothrow("WARN", msg);
            }
            return map_fmod_status(rc);
        }
        listener_attr_fail_count_ = 0;
        listener_pos_[0] = pos_x; listener_pos_[1] = pos_y; listener_pos_[2] = pos_z;
        listener_fwd_[0] = fwd_x; listener_fwd_[1] = fwd_y; listener_fwd_[2] = fwd_z;
        listener_up_[0]  = up_x;  listener_up_[1]  = up_y;  listener_up_[2]  = up_z;
        update_fmod_system_locked(nullptr);
        const int32_t fb_rc = update_fallback_3d_volumes_locked();
        return fb_rc == 0 ? NM_OK : map_fmod_status(fb_rc);
    }
#endif
    listener_pos_[0] = pos_x; listener_pos_[1] = pos_y; listener_pos_[2] = pos_z;
    listener_fwd_[0] = fwd_x; listener_fwd_[1] = fwd_y; listener_fwd_[2] = fwd_z;
    listener_up_[0]  = up_x;  listener_up_[1]  = up_y;  listener_up_[2]  = up_z;
    const int32_t fb_rc = update_fallback_3d_volumes_locked();
    return fb_rc == 0 ? NM_OK : map_fmod_status(fb_rc);
}

nm_status_t LiveAudioManager::get_effective_volume(int32_t channel_handle, float* out_volume) {
    if (channel_handle <= 0 || !out_volume) return NM_ERR_INVALID_ARG;
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(channel_handle);
    if (it == tracks_.end()) return NM_ERR_NOT_FOUND;
    *out_volume = it->second.effective_volume;
    return NM_OK;
}

nm_status_t LiveAudioManager::play_event(
    const char* fmod_event_utf8,
    float       volume,
    int32_t*    out_handle,
    uint64_t    expected_host_epoch) {
    if (!fmod_event_utf8 || fmod_event_utf8[0] == '\0' || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const float clamped_vol = clamp_volume(volume);
    int32_t handle = 0;
    uint64_t base = 0;
    nm_build_id_t build = NM_BUILD_UNKNOWN;
    uint64_t epoch_snap = 0;
#if defined(_WIN32)
    std::wstring pre_wide_name;
#endif
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!accepting_ || (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
            return NM_ERR_NOT_INITIALIZED;
        }
        handle = allocate_handle_locked();
        if (handle <= 0) {
            return NM_ERR_QUEUE_FULL;
        }
        base = game_image_base_;
        build = build_id_;
        epoch_snap = lifecycle_epoch_;
        // Pre-allocate wide event name BEFORE inserting into tracks_ or evicting any older event
        // so OOM cannot leave a phantom active event track behind.
#if defined(_WIN32)
        if (build != NM_BUILD_SYNTHETIC && build != NM_BUILD_UNKNOWN && base != 0) {
            try {
                pre_wide_name = utf8_to_wide_audio(fmod_event_utf8);
            } catch (...) {
                return NM_ERR_ALLOC_FAILED;
            }
        }
#endif
        try {
            ActiveTrack tr{};
            tr.handle = handle;
            tr.path = fmod_event_utf8;
            tr.volume = clamped_vol;
            tr.effective_volume = clamped_vol;
            tr.loop = false;
            tr.active = true;
#if defined(_WIN32)
            tr.committed = !(build != NM_BUILD_SYNTHETIC && build != NM_BUILD_UNKNOWN && base != 0);
#else
            tr.committed = true;
#endif
            const bool committed_now = tr.committed;
            tracks_.emplace(handle, std::move(tr));
            if (committed_now) {
                evict_excess_event_tracks_locked(handle);
            }
        } catch (...) {
            return NM_ERR_ALLOC_FAILED;
        }
#if defined(_WIN32)
        if (build != NM_BUILD_SYNTHETIC && build != NM_BUILD_UNKNOWN && base != 0) {
            ++active_event_submits_;
        }
#endif
    }
    (void)base;
    (void)build;
    (void)epoch_snap;

#if defined(_WIN32)
    // Route named FMOD Studio events through PoE's native Audio::GetHolder -> WrapRequest -> SubmitRequest
    // when running inside a live 3.29 client process (08-deep-analysis.md §6).
    if (build != NM_BUILD_SYNTHETIC && build != NM_BUILD_UNKNOWN && base != 0) {
        struct SubmitGuard {
            LiveAudioManager* self;
            ~SubmitGuard() noexcept {
                try {
                    std::lock_guard<std::mutex> lock(self->mutex_);
                    if (self->active_event_submits_ > 0) --self->active_event_submits_;
                    if (self->active_event_submits_ == 0) self->event_cv_.notify_all();
                } catch (...) {
                }
            }
        } submit_guard{this};
        const EmbeddedSymbol* sym_holder  = find_symbol(build, "audio.get_holder");
        const EmbeddedSymbol* sym_wrap    = find_symbol(build, "audio.wrap_request");
        const EmbeddedSymbol* sym_submit  = find_symbol(build, "audio.submit_request");
        const EmbeddedSymbol* sym_assign  = find_symbol(build, "runtime.wstring_assign");
        const EmbeddedSymbol* sym_destroy = find_symbol(build, "runtime.wstring_destroy");
        if (sym_holder && sym_wrap && sym_submit && sym_assign &&
            sym_holder->rva && sym_wrap->rva && sym_submit->rva && sym_assign->rva) {
            struct EventCallCtx {
                uint64_t    holder_addr;
                uint64_t    wrap_addr;
                uint64_t    submit_addr;
                uint64_t    assign_addr;
                uint64_t    destroy_addr;
                std::wstring wide_name;
                float       vol;
            };
            EventCallCtx ctx{
                base + sym_holder->rva,
                base + sym_wrap->rva,
                base + sym_submit->rva,
                base + sym_assign->rva,
                (sym_destroy && sym_destroy->rva) ? (base + sym_destroy->rva) : 0ull,
                std::move(pre_wide_name),
                clamped_vol,
            };
            auto call_fn = [](void* raw) -> int64_t {
                auto* c = static_cast<EventCallCtx*>(raw);
                using GetHolderFn = void*(NM_CALL*)();
                using AssignFn    = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
                using DestroyFn   = void(NM_CALL*)(void*);
                using WrapFn      = void(NM_CALL*)(void*, void*);
                using SubmitFn    = void(NM_CALL*)(void*, void*);

                auto get_holder = reinterpret_cast<GetHolderFn>(static_cast<uintptr_t>(c->holder_addr));
                auto w_assign   = reinterpret_cast<AssignFn>(static_cast<uintptr_t>(c->assign_addr));
                auto w_destroy  = c->destroy_addr
                                      ? reinterpret_cast<DestroyFn>(static_cast<uintptr_t>(c->destroy_addr))
                                      : nullptr;
                auto wrap_req   = reinterpret_cast<WrapFn>(static_cast<uintptr_t>(c->wrap_addr));
                auto submit_req = reinterpret_cast<SubmitFn>(static_cast<uintptr_t>(c->submit_addr));

                void* holder = get_holder();
                if (!holder) return -1;
                void* mgr = *reinterpret_cast<void**>(static_cast<uint8_t*>(holder) + 0x08);
                if (!mgr) return -2;

                MsvcWString ws{};
                std::memset(&ws, 0, sizeof(ws));
                ws.cap = 7;
                w_assign(&ws, c->wide_name.c_str(), static_cast<uint64_t>(c->wide_name.size()));

                alignas(16) uint8_t req[0xA0] = {};
                wrap_req(req, &ws);
                std::memcpy(req + 0x64, &c->vol, sizeof(float));
                submit_req(mgr, req);
                if (w_destroy) {
                    // Destroy req+0x00 and req+0x20 std::wstring buffers (matching Game.exe 0x14010995c).
                    w_destroy(req + 0x20);
                    w_destroy(req + 0x00);
                }
                return 0;
            };

            int64_t rc = 0;
            nm_exception_info_t ex{};
            const nm_status_t st = invoke_guarded(call_fn, &ctx, &rc, &ex);
            if (st != NM_OK || rc != 0) {
                logf_nothrow("WARN", "[AUDIO] Failed to submit engine audio event '%s' (vol=%.2f, handle=%d, st=%d, rc=%lld)",
                             fmod_event_utf8, clamped_vol, handle, static_cast<int>(st), static_cast<long long>(rc));
                std::lock_guard<std::mutex> lock(mutex_);
                tracks_.erase(handle);
                return (st != NM_OK) ? st : NM_ERR_NOT_INITIALIZED;
            }
            logf_nothrow("INFO", "[AUDIO] Submitted engine audio event '%s' (vol=%.2f, handle=%d, st=%d, rc=%lld)",
                         fmod_event_utf8, clamped_vol, handle, static_cast<int>(st), static_cast<long long>(rc));
        }
        std::lock_guard<std::mutex> lock(mutex_);
        if (!accepting_ || lifecycle_epoch_ != epoch_snap ||
            (expected_host_epoch != 0 && expected_host_epoch != host_epoch_)) {
            tracks_.erase(handle);
            return NM_ERR_NOT_INITIALIZED;
        }
        if (auto cit = tracks_.find(handle); cit != tracks_.end()) {
            cit->second.committed = true;
        }
        // Enforce the 64-event cap atomically with commit under the same lock so out-of-order
        // completion of an older submission can never permanently exceed the cap.
        evict_excess_event_tracks_locked(handle);
    }
#endif

    *out_handle = handle;
    return NM_OK;
}

nm_status_t LiveAudioManager::stop(int32_t channel_handle) {
    if (channel_handle <= 0) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(channel_handle);
    if (it == tracks_.end()) {
        return NM_OK;
    }
#if defined(_WIN32)
    int32_t stop_rc = 0;
    int32_t release_rc = 0;
    if (!it->second.is_fake_for_tests && it->second.owns_fmod_handles && it->second.fmod_channel) {
        if (g_fmod.Channel_SetVolume) {
            const int32_t vol_rc = g_fmod.Channel_SetVolume(it->second.fmod_channel, 0.0f);
            if (vol_rc != 0 && !is_fmod_channel_already_stopped(vol_rc)) {
                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(stop) failed rc=%d", vol_rc);
            }
        }
        if (g_fmod.Channel_Stop) {
            const int32_t raw_stop_rc = g_fmod.Channel_Stop(it->second.fmod_channel);
            if (!is_fmod_channel_already_stopped(raw_stop_rc)) {
                stop_rc = raw_stop_rc;
            } else {
                it->second.fmod_channel = nullptr;
            }
        } else {
            it->second.fmod_channel = nullptr;
        }
    }
    if (!it->second.is_fake_for_tests && it->second.owns_fmod_handles && it->second.fmod_sound && g_fmod.Sound_Release) {
        release_rc = g_fmod.Sound_Release(it->second.fmod_sound);
        if (release_rc == 0) {
            it->second.fmod_sound = nullptr;
        }
    }
    update_fmod_system_locked(nullptr);
    if (stop_rc != 0 || release_rc != 0) {
        // Strict single ownership: keep the failed handle(s) inside tracks_ so retrying stop()
        // or calling reset() releases each handle exactly once (never duplicate into orphaned_fmod_handles_).
        if (stop_rc == 0) {
            it->second.active = false;
        }
        logf_nothrow("WARN", "[AUDIO] Stop failed for handle=%d (fmod_rc=%d, release_rc=%d)",
                     channel_handle, stop_rc, release_rc);
        return map_fmod_status(stop_rc != 0 ? stop_rc : release_rc);
    }
    tracks_.erase(it);
    logf_nothrow("INFO", "[AUDIO] Stopped handle=%d (fmod_rc=0, release_rc=0)", channel_handle);
#else
    tracks_.erase(it);
    logf_nothrow("INFO", "[AUDIO] Stopped handle=%d (fmod_rc=0)", channel_handle);
#endif
    return NM_OK;
}

nm_status_t LiveAudioManager::set_volume(int32_t channel_handle, float volume) {
    if (channel_handle <= 0) {
        return NM_ERR_INVALID_ARG;
    }
    const float clamped = clamp_volume(volume);
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(channel_handle);
    if (it == tracks_.end() || !it->second.active) {
        return NM_ERR_INVALID_ARG;
    }
    float new_eff = clamped;
    if (it->second.is_3d && !it->second.native_3d) {
        new_eff = compute_3d_attenuation(
            clamped, it->second.pos_x, it->second.pos_y, it->second.pos_z,
            listener_pos_[0], listener_pos_[1], listener_pos_[2],
            it->second.min_dist, it->second.max_dist);
    }
#if defined(_WIN32)
    if (!it->second.is_fake_for_tests && it->second.owns_fmod_handles && it->second.fmod_channel) {
        if (!g_fmod.Channel_SetVolume) {
            return NM_ERR_NOT_INITIALIZED;
        }
        const int32_t vol_rc = g_fmod.Channel_SetVolume(it->second.fmod_channel, new_eff);
        if (vol_rc != 0) {
            const uint64_t fails = ++set_volume_fail_count_;
            if (fails == 1 || (fails % 60) == 0) {
                logf_nothrow("WARN", "[AUDIO] FMOD_Channel_SetVolume(set_volume) failed rc=%d (failures=%llu)",
                             vol_rc, static_cast<unsigned long long>(fails));
            }
            return map_fmod_status(vol_rc);
        }
    }
#endif
    it->second.volume = clamped;
    it->second.effective_volume = new_eff;
    return NM_OK;
}

nm_status_t LiveAudioManager::is_playing(int32_t channel_handle, int32_t* out_playing) {
    if (!out_playing) {
        return NM_ERR_INVALID_ARG;
    }
    *out_playing = 0;
    if (channel_handle <= 0) {
        return NM_OK;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = tracks_.find(channel_handle);
    if (it == tracks_.end() || !it->second.active) {
        return NM_OK;
    }
#if defined(_WIN32)
    if (!it->second.is_fake_for_tests && it->second.owns_fmod_handles && it->second.fmod_channel && g_fmod.Channel_IsPlaying) {
        int32_t playing = 0;
        const int32_t rc = g_fmod.Channel_IsPlaying(it->second.fmod_channel, &playing);
        if (rc == 0 && playing != 0) {
            *out_playing = 1;
            return NM_OK;
        }
        if (rc != 0 && !is_fmod_channel_already_stopped(rc)) {
            // Genuine FMOD query failure: keep track alive and propagate error instead of
            // misreporting channel completion.
            *out_playing = 0;
            return map_fmod_status(rc);
        }
        // Confirmed ended or stolen channel: retire regardless of requested looping so stolen loops
        // do not retain FMOD sound ownership indefinitely (retaining only failed releases for retry).
        int32_t rel_rc = 0;
        if (it->second.fmod_sound && g_fmod.Sound_Release) {
            rel_rc = g_fmod.Sound_Release(it->second.fmod_sound);
            if (rel_rc == 0) {
                it->second.fmod_sound = nullptr;
            }
        }
        if (rel_rc != 0) {
            it->second.fmod_channel = nullptr;
            it->second.active = false;
        } else {
            tracks_.erase(it);
        }
        *out_playing = 0;
        return NM_OK;
    }
#endif
    *out_playing = 1;
    return NM_OK;
}

void LiveAudioManager::tick_update() {
#if defined(_WIN32)
    std::lock_guard<std::mutex> lock(mutex_);
    apply_game_volume_locked();
    update_fmod_system_locked(nullptr);
    for (auto it = tracks_.begin(); it != tracks_.end();) {
        if (!it->second.is_fake_for_tests && it->second.owns_fmod_handles) {
            if (!it->second.active && it->second.fmod_channel == nullptr && it->second.fmod_sound != nullptr) {
                if (g_fmod.Sound_Release) {
                    if (g_fmod.Sound_Release(it->second.fmod_sound) == 0) {
                        it->second.fmod_sound = nullptr;
                        it = tracks_.erase(it);
                        continue;
                    }
                }
            } else if (g_fmod.Channel_IsPlaying && it->second.fmod_channel != nullptr) {
                int32_t playing = 0;
                const int32_t rc = g_fmod.Channel_IsPlaying(it->second.fmod_channel, &playing);
                if ((rc == 0 && playing == 0) || (rc != 0 && is_fmod_channel_already_stopped(rc))) {
                    int32_t rel_rc = 0;
                    if (it->second.fmod_sound && g_fmod.Sound_Release) {
                        rel_rc = g_fmod.Sound_Release(it->second.fmod_sound);
                        if (rel_rc == 0) {
                            it->second.fmod_sound = nullptr;
                        }
                    }
                    if (rel_rc != 0) {
                        it->second.fmod_channel = nullptr;
                        it->second.active = false;
                    } else {
                        it = tracks_.erase(it);
                        continue;
                    }
                }
            }
        }
        ++it;
    }
#endif
}

bool LiveAudioManager::reset() {
    std::unique_lock<std::mutex> lock(mutex_);
    accepting_ = false;
    ++lifecycle_epoch_;
    if (active_event_submits_ > 0) {
        if (!event_cv_.wait_for(
                lock,
                std::chrono::milliseconds(200),
                [this] { return active_event_submits_ == 0; })) {
            return false;
        }
    }
    const bool release_ok = release_fmod_locked();
    if (!release_ok) {
        return false;
    }
    dll_dir_.clear();
    game_image_base_ = 0;
    build_id_ = NM_BUILD_UNKNOWN;
    overlay_ = nullptr;
    // Keep next_handle_ monotonic across resets so stale handles cannot collide with new tracks.
    listener_pos_[0] = 0.0f; listener_pos_[1] = 0.0f; listener_pos_[2] = 0.0f;
    listener_fwd_[0] = 0.0f; listener_fwd_[1] = 1.0f; listener_fwd_[2] = 0.0f;
    // -Z is PoE 3.29's true world_up, matching FMOD Core 2.03 default LH (FMOD_INIT_NORMAL = 0x0)
    // across all three camera axes (right, up, forward) with zero elevation flip.
    listener_up_[0]  = 0.0f; listener_up_[1]  = 0.0f; listener_up_[2]  = -1.0f;
    listener_attr_fail_count_ = 0;
    system_update_fail_count_ = 0;
    set_volume_fail_count_ = 0;
    return true;
}

#if defined(_WIN32)
size_t LiveAudioManager::orphan_count_for_tests() noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    return orphaned_fmod_handles_.size();
}

bool LiveAudioManager::has_fmod_system_for_tests() noexcept {
    std::lock_guard<std::mutex> lock(mutex_);
    return fmod_system_ != nullptr;
}
#endif

} // namespace nativemods
