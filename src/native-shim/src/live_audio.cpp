#include "live_audio.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "overlay_and_channels.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstring>
#include <limits>
#include <vector>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#endif

namespace nativemods {

namespace {

std::atomic<bool> g_process_exiting{false};

float clamp_volume(float v) {
    if (v < 0.0f) return 0.0f;
    if (v > 1.0f) return 1.0f;
    return v;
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
constexpr uint32_t kFmodInitNormal       = 0x00000000u;
constexpr uint32_t kFmodOutputNoSound    = 3u;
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
using FmodSystemSetOutputFn           = int32_t(NM_CALL*)(void* system, uint32_t output_type);
using FmodSystemInitFn                = int32_t(NM_CALL*)(void* system, int32_t max_channels, uint32_t flags, void* extra);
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
    FmodChannelSet3DAttrFn        Channel_Set3DAttributes = nullptr;
    FmodChannelSet3DMinMaxDistFn  Channel_Set3DMinMaxDistance = nullptr;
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
void*               g_studio_forward = nullptr;
void*               g_studio_prepared_forward = nullptr;
HMODULE             g_studio_prepared_module = nullptr; // a releasable reference until the hook is adopted
void**              g_studio_update_slot = nullptr;
void*               g_studio_export = nullptr;
bool                g_studio_follow_enabled = false;
bool                g_studio_shim_pinned = false;
uint64_t            g_studio_samples = 0;
uint64_t            g_checked_studio_samples = 0;
PTP_TIMER           g_studio_capture_timer = nullptr;
unsigned            g_unconfirmed_checks = 0;
bool                g_studio_read_only_reported = false;
constexpr DWORD     kStudioCheckIntervalMs = 250;
constexpr unsigned  kUnconfirmedChecks = 40;
std::atomic<float>  g_game_sfx_volume{std::numeric_limits<float>::quiet_NaN()};
LiveAudioManager::StudioGetVcaFn       g_studio_get_vca = nullptr;
LiveAudioManager::StudioVcaGetVolumeFn g_studio_vca_get_volume = nullptr;
bool                g_studio_api_from_tests = false;
bool                g_studio_api_looked_up = false;
uint64_t            g_studio_sample_generation = 0;
thread_local bool   g_sampling_studio = false;
thread_local bool   g_forwarding_studio = false;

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
    if (read_sfx && read_master) {
        g_game_sfx_volume.store(volume * master, std::memory_order_release);
        ++g_studio_samples;
    } else if ((read_sfx && volume == 0.0f) || (read_master && master == 0.0f)) {
        g_game_sfx_volume.store(0.0f, std::memory_order_release);
    }
}

int32_t NM_CALL studio_update_wrapper(void* self);

bool rewrap_studio_slot_locked(void* current) {
    if (!current) return false;
    if (current == reinterpret_cast<void*>(&studio_update_wrapper)) return true;
    if (current != g_studio_export && current != g_studio_forward &&
        (g_studio_forward || current != g_studio_prepared_forward)) {
        return false; // Another hook may already call the wrapper. Never make it the forward target.
    }
    void* const wrapper = reinterpret_cast<void*>(&studio_update_wrapper);
    if (!g_studio_shim_pinned) return false;
    if (!exchange_import_slot(g_studio_update_slot, current, wrapper)) return false;
    // An adopted hook keeps its module reference for the process: callers may have saved the wrapper.
    if (current == g_studio_prepared_forward) g_studio_prepared_module = nullptr;
    g_studio_forward = current;
    return true;
}

int32_t NM_CALL studio_update_wrapper(void* self) {
    void* target;
    uint64_t generation;
    // The forward target can be a hook that has since chained back to the wrapper: end at the real update.
    const bool reentered = g_forwarding_studio;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        target = reentered ? g_studio_export : g_studio_forward;
        generation = g_studio_sample_generation;
    }
    if (!target) return 1; // FMOD_ERR_BADCOMMAND
    if (reentered) return reinterpret_cast<StudioUpdateFn>(target)(self);
    g_forwarding_studio = true;
    const int32_t rc = reinterpret_cast<StudioUpdateFn>(target)(self);
    g_forwarding_studio = false;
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

void LiveAudioManager::note_process_exit() noexcept {
    g_process_exiting.store(true, std::memory_order_release);
}

LiveAudioManager::~LiveAudioManager() {
    if (!g_process_exiting.load(std::memory_order_acquire)) reset();
}

void LiveAudioManager::configure(
    const std::string&  dll_dir_utf8,
    uint64_t            game_image_base,
    nm_build_id_t       build_id,
    OverlayAndChannels* overlay) {
    std::lock_guard<std::mutex> lock(mutex_);
    dll_dir_ = dll_dir_utf8;
    game_image_base_ = game_image_base;
    build_id_ = build_id;
    overlay_ = overlay;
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
            *found = candidate;
            return candidate != nullptr;
        }
        // Bit 0 = RVA-based tables (every x64 linker); the old VA-based form is not read.
        if ((d.Attributes.AllAttributes & 1u) == 0 || !d.ImportNameTableRVA || !d.ImportAddressTableRVA) continue;
        if (d.ImportNameTableRVA % alignof(IMAGE_THUNK_DATA64) != 0 ||
            d.ImportAddressTableRVA % std::atomic_ref<void*>::required_alignment != 0) continue;
        if (!rva_string_equals(base, allocation, image_size, d.DllNameRVA, "fmodstudio.dll", true)) continue;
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
            if (candidate && candidate != slot) return false;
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
    void* current = nullptr;
    MEMORY_BASIC_INFORMATION target{};
    constexpr DWORD executable = PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    // Leave the executable's delay thunk to its loader. Only chain to an already-installed image target, held by
    // a reference that is released again unless the hook is adopted.
    HMODULE held = nullptr;
    const bool chainable = read_import_slot(slot, current) &&
        current != reinterpret_cast<void*>(&studio_update_wrapper) &&
        VirtualQuery(current, &target, sizeof(target)) && target.Type == MEM_IMAGE &&
        target.AllocationBase != exe_module && (target.Protect & executable) &&
        !(target.Protect & PAGE_GUARD) &&
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(current), &held);
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        g_studio_shim_pinned = true;
        if (!g_studio_forward) {
            std::swap(held, g_studio_prepared_module);
            g_studio_prepared_forward = chainable ? current : nullptr;
        }
    }
    if (held) FreeLibrary(held); // outside the lock: FreeLibrary takes the loader lock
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
    // Kept for callers built against the old overload: any unresolved slot value is now pending, whatever the range.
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
            g_game_studio.store(nullptr, std::memory_order_release);
            g_game_sfx_volume.store(std::numeric_limits<float>::quiet_NaN(), std::memory_order_release);
        }
        void* current = nullptr;
        // Keep the pinned forwarding target available to callers that already saved the wrapper.
        restore_failed = read_import_slot(g_studio_update_slot, current) &&
            current == reinterpret_cast<void*>(&studio_update_wrapper) &&
            !exchange_import_slot(g_studio_update_slot, current, g_studio_forward);
    }
    if (restore_failed) {
        logger_logf("WARN", "[AUDIO] Could not restore the Studio update slot; forwarding without sampling");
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
    HMODULE unused = nullptr;
    bool confirmed = false, unconfirmed = false, read_only = false;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        if (!g_studio_follow_enabled || timer != g_studio_capture_timer ||
            generation != g_studio_sample_generation) return;
        void* current = nullptr;
        if (read_import_slot(g_studio_update_slot, current) && !rewrap_studio_slot_locked(current) &&
            current == g_studio_export && !g_studio_read_only_reported) {
            MEMORY_BASIC_INFORMATION mbi{};
            constexpr DWORD writable = PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
            read_only = VirtualQuery(g_studio_update_slot, &mbi, sizeof(mbi)) && !(mbi.Protect & writable);
            g_studio_read_only_reported = read_only;
        }
        if (g_studio_forward && g_studio_prepared_module) { // another target was adopted: let the hook's DLL go
            std::swap(unused, g_studio_prepared_module);
            g_studio_prepared_forward = nullptr;
        }
        if (g_checked_studio_samples != g_studio_samples) {
            confirmed = !g_checked_studio_samples || g_unconfirmed_checks == kUnconfirmedChecks;
            g_checked_studio_samples = g_studio_samples;
            g_unconfirmed_checks = 0;
        } else if (g_unconfirmed_checks < kUnconfirmedChecks && ++g_unconfirmed_checks == kUnconfirmedChecks) {
            unconfirmed = true;
        }
    }
    if (unused) FreeLibrary(unused);
    // Logged here, not from the frame tick: the monitor also runs when no frame hook is armed.
    if (read_only) {
        logger_logf("WARN", "[AUDIO] The game's Studio update import is read-only; mod sounds cannot follow "
                            "the game's volume");
    }
    if (confirmed) {
        logger_logf("INFO", "[AUDIO] Captured both game volume sliders (Master and SoundEffect)");
    } else if (unconfirmed) {
        logger_logf("WARN", "[AUDIO] Cannot confirm game volume capture: no fresh Master and SoundEffect "
                            "sample; retaining the last gain subject to mute");
    }
}
} // namespace
#endif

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
    HMODULE unused = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
        std::swap(unused, g_studio_prepared_module);
    }
    if (unused) FreeLibrary(unused);
    std::lock_guard<std::mutex> lock(g_studio_patch_mutex);
    g_studio_forward = nullptr;
    g_studio_prepared_forward = nullptr;
    g_studio_update_slot = nullptr;
    g_studio_api_looked_up = false;
    g_studio_get_vca = nullptr;
    g_studio_vca_get_volume = nullptr;
    g_studio_export = nullptr;
    g_studio_api_from_tests = false;
#endif
}

void LiveAudioManager::apply_game_volume_locked() {
#if defined(_WIN32)
    if (!fmod_system_ || !g_fmod.System_GetMasterChannelGroup || !g_fmod.ChannelGroup_SetVolume) return;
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

bool LiveAudioManager::ensure_fmod_ready_locked() {
#if defined(_WIN32)
    if (fmod_system_ != nullptr) {
        apply_game_volume_locked();
        return true;
    }
    if (fmod_init_attempted_) {
        return false;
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
        return false;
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
    g_fmod.Channel_Set3DAttributes = load_fmod_proc<FmodChannelSet3DAttrFn>(mod, "FMOD_Channel_Set3DAttributes");
    g_fmod.Channel_Set3DMinMaxDistance = load_fmod_proc<FmodChannelSet3DMinMaxDistFn>(mod, "FMOD_Channel_Set3DMinMaxDistance");
    g_fmod.Channel_Stop       = load_fmod_proc<FmodChannelStopFn>(mod, "FMOD_Channel_Stop");
    g_fmod.Channel_IsPlaying  = load_fmod_proc<FmodChannelIsPlayingFn>(mod, "FMOD_Channel_IsPlaying");
    g_fmod.System_GetMasterChannelGroup = load_fmod_proc<FmodSystemGetMasterGroupFn>(mod, "FMOD_System_GetMasterChannelGroup");
    g_fmod.ChannelGroup_SetVolume = load_fmod_proc<FmodChannelGroupSetVolumeFn>(mod, "FMOD_ChannelGroup_SetVolume");

    if (!g_fmod.System_Create || !g_fmod.System_Init || !g_fmod.System_CreateSound ||
        !g_fmod.System_PlaySound || !g_fmod.Sound_Release || !g_fmod.Channel_Stop) {
        logger_logf("WARN", "[AUDIO] fmod.dll loaded at %p but missing required FMOD_System_* exports", static_cast<void*>(mod));
        return false;
    }

    void* sys = nullptr;
    int32_t rc = g_fmod.System_Create(&sys, kFmodVersion203);
    if (rc != 0 || !sys) {
        logger_logf("WARN", "[AUDIO] FMOD_System_Create(0x%08X) failed rc=%d", kFmodVersion203, rc);
        return false;
    }

    bool nosound = false;
    rc = g_fmod.System_Init(sys, 64, kFmodInitNormal, nullptr);
    if (rc != 0 && g_fmod.System_SetOutput) {
        logger_logf("WARN", "[AUDIO] FMOD_System_Init(default) failed rc=%d; retrying with FMOD_OUTPUTTYPE_NOSOUND", rc);
        (void)g_fmod.System_SetOutput(sys, kFmodOutputNoSound);
        rc = g_fmod.System_Init(sys, 64, kFmodInitNormal, nullptr);
        nosound = true;
    }

    if (rc != 0) {
        logger_logf("ERROR", "[AUDIO] FMOD_System_Init failed even on NOSOUND fallback (rc=%d)", rc);
        if (g_fmod.System_Release) {
            (void)g_fmod.System_Release(sys);
        }
        return false;
    }

    fmod_module_ = static_cast<void*>(mod);
    fmod_system_ = sys;
    fmod_nosound_ = nosound;
    fmod_3d_ready_ =
        (g_fmod.System_Set3DListenerAttributes != nullptr) &&
        (g_fmod.Channel_Set3DAttributes != nullptr) &&
        (g_fmod.Channel_Set3DMinMaxDistance != nullptr) &&
        (g_fmod.Channel_SetPaused != nullptr);
    if (fmod_3d_ready_) {
        if (g_fmod.System_Set3DSettings) {
            (void)g_fmod.System_Set3DSettings(sys, 1.0f, 1.0f, 1.0f);
        }
        const FmodVec3 pos{listener_pos_[0], listener_pos_[1], listener_pos_[2]};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        const FmodVec3 fwd{listener_fwd_[0], listener_fwd_[1], listener_fwd_[2]};
        const FmodVec3 up{listener_up_[0], listener_up_[1], listener_up_[2]};
        (void)g_fmod.System_Set3DListenerAttributes(sys, 0, &pos, &vel, &fwd, &up);
    }
    logger_logf("INFO", "[AUDIO] FMOD 2.03 initialized (output=%s, 3d=%d, sys=%p)",
                nosound ? "nosound" : "default", fmod_3d_ready_ ? 1 : 0, sys);
    apply_game_volume_locked();
    return true;
#else
    return false;
#endif
}

void LiveAudioManager::release_fmod_locked() {
#if defined(_WIN32)
    for (auto& kv : tracks_) {
        if (kv.second.fmod_channel && g_fmod.Channel_Stop) {
            (void)g_fmod.Channel_Stop(kv.second.fmod_channel);
        }
        if (kv.second.fmod_sound && g_fmod.Sound_Release) {
            (void)g_fmod.Sound_Release(kv.second.fmod_sound);
        }
    }
    tracks_.clear();
    if (fmod_system_ && g_fmod.System_Release) {
        (void)g_fmod.System_Release(fmod_system_);
    }
    fmod_system_ = nullptr;
    fmod_init_attempted_ = false;
    fmod_nosound_ = false;
    fmod_3d_ready_ = false;
    applied_game_volume_ = 1.0f;
    logged_game_volume_ = 1.0f;
#else
    tracks_.clear();
#endif
}

nm_status_t LiveAudioManager::play_ogg(
    const char* virtual_or_disk_path_utf8,
    float       volume,
    int32_t     loop,
    int32_t*    out_handle) {
    if (!virtual_or_disk_path_utf8 || virtual_or_disk_path_utf8[0] == '\0' || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }
    *out_handle = 0;

    const float clamped_vol = clamp_volume(volume);
    const bool do_loop = (loop != 0);

    // Resolve audio bytes from overlay first (outside lock to avoid deadlock with managed callbacks).
    std::vector<uint8_t> audio_bytes;
    bool has_bytes = false;
    if (overlay_) {
        has_bytes = overlay_->resolve_file_overlay_owned(virtual_or_disk_path_utf8, audio_bytes);
    }
    (void)has_bytes;

#if defined(_WIN32)
    if (!has_bytes) {
        // Fallback: try direct disk path or relative to dll_dir.
        std::wstring direct_w = utf8_to_wide_audio(virtual_or_disk_path_utf8);
        has_bytes = read_file_bytes_win32(direct_w, audio_bytes);
        if (!has_bytes && !dll_dir_.empty()) {
            std::string rel = virtual_or_disk_path_utf8;
            std::replace(rel.begin(), rel.end(), '/', '\\');
            has_bytes = read_file_bytes_win32(utf8_to_wide_audio(dll_dir_ + "\\" + rel), audio_bytes);
        }
    }
#endif

    std::lock_guard<std::mutex> lock(mutex_);
    const int32_t handle = next_handle_++;

#if defined(_WIN32)
    if (ensure_fmod_ready_locked() && has_bytes && !audio_bytes.empty()) {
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
                if (g_fmod.Channel_SetVolume) {
                    (void)g_fmod.Channel_SetVolume(channel, clamped_vol);
                }
                if (g_fmod.System_Update) {
                    (void)g_fmod.System_Update(fmod_system_);
                }
                ActiveTrack tr{};
                tr.handle = handle;
                tr.fmod_sound = sound;
                tr.fmod_channel = channel;
                tr.path = virtual_or_disk_path_utf8;
                tr.volume = clamped_vol;
                tr.effective_volume = clamped_vol;
                tr.loop = do_loop;
                tr.active = true;
                tracks_[handle] = std::move(tr);
                *out_handle = handle;
                logger_logf("INFO", "[AUDIO] Playing OGG '%s' (bytes=%zu, loop=%d, volume=%.2f, handle=%d, output=%s, fmod_rc=0)",
                            virtual_or_disk_path_utf8,
                            audio_bytes.size(),
                            do_loop ? 1 : 0,
                            clamped_vol,
                            handle,
                            fmod_nosound_ ? "nosound" : "default");
                return NM_OK;
            }
            logger_logf("WARN", "[AUDIO] FMOD_System_PlaySound failed for '%s' rc=%d", virtual_or_disk_path_utf8, rc);
            (void)g_fmod.Sound_Release(sound);
        } else {
            logger_logf("WARN", "[AUDIO] FMOD_System_CreateSound failed for '%s' (bytes=%zu) rc=%d",
                        virtual_or_disk_path_utf8, audio_bytes.size(), rc);
        }
    } else if (fmod_system_ != nullptr && !has_bytes) {
        logger_logf("WARN", "[AUDIO] OGG '%s' not found in overlay or disk; returning fallback handle=%d",
                    virtual_or_disk_path_utf8, handle);
    }
#endif

    // Deterministic fallback handle (Linux tests, standalone Wine smoke without fmod.dll, or missing file).
    ActiveTrack tr{};
    tr.handle = handle;
    tr.path = virtual_or_disk_path_utf8;
    tr.volume = clamped_vol;
    tr.effective_volume = clamped_vol;
    tr.loop = do_loop;
    tr.active = true;
    tracks_[handle] = std::move(tr);
    *out_handle = handle;
    logger_logf("INFO", "[AUDIO] Playing OGG '%s' (bytes=%zu, loop=%d, volume=%.2f, handle=%d, mode=fallback)",
                virtual_or_disk_path_utf8,
                audio_bytes.size(),
                do_loop ? 1 : 0,
                clamped_vol,
                handle);
    return NM_OK;
}

float LiveAudioManager::compute_3d_attenuation(
    float base_volume,
    float src_x, float src_y, float src_z,
    float listener_x, float listener_y, float listener_z,
    float min_distance,
    float max_distance) noexcept {
    const float vol = clamp_volume(base_volume);
    if (vol <= 0.0f) return 0.0f;
    const float mn = (std::isfinite(min_distance) && min_distance > 0.0f) ? min_distance : 100.0f;
    const float mx = (std::isfinite(max_distance) && max_distance > mn) ? max_distance : (mn * 10.0f);
    const float dx = src_x - listener_x;
    const float dy = src_y - listener_y;
    const float dz = src_z - listener_z;
    const float dist = std::sqrt(dx * dx + dy * dy + dz * dz);
    if (!std::isfinite(dist) || dist <= mn) return vol;
    if (dist >= mx) return 0.0f;
    const float t = (dist - mn) / (mx - mn);
    return clamp_volume(vol * (1.0f - t));
}

void LiveAudioManager::update_fallback_3d_volumes_locked() {
    for (auto& kv : tracks_) {
        auto& tr = kv.second;
        if (!tr.active || !tr.is_3d || tr.native_3d) continue;
        tr.effective_volume = compute_3d_attenuation(
            tr.volume,
            tr.pos_x, tr.pos_y, tr.pos_z,
            listener_pos_[0], listener_pos_[1], listener_pos_[2],
            tr.min_dist, tr.max_dist);
#if defined(_WIN32)
        if (tr.fmod_channel && g_fmod.Channel_SetVolume) {
            (void)g_fmod.Channel_SetVolume(tr.fmod_channel, tr.effective_volume);
        }
#endif
    }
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
    int32_t*    out_handle) {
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
    const float mn = (std::isfinite(min_distance) && min_distance > 0.0f) ? min_distance : 100.0f;
    const float mx = (std::isfinite(max_distance) && max_distance > mn) ? max_distance : std::max(mn * 10.0f, 1000.0f);
    const bool do_loop = (loop != 0);

    std::vector<uint8_t> audio_bytes;
    bool has_bytes = false;
    if (overlay_) {
        has_bytes = overlay_->resolve_file_overlay_owned(virtual_or_disk_path_utf8, audio_bytes);
    }
    (void)has_bytes;

#if defined(_WIN32)
    if (!has_bytes) {
        std::wstring direct_w = utf8_to_wide_audio(virtual_or_disk_path_utf8);
        has_bytes = read_file_bytes_win32(direct_w, audio_bytes);
        if (!has_bytes && !dll_dir_.empty()) {
            std::string rel = virtual_or_disk_path_utf8;
            std::replace(rel.begin(), rel.end(), '/', '\\');
            has_bytes = read_file_bytes_win32(utf8_to_wide_audio(dll_dir_ + "\\" + rel), audio_bytes);
        }
    }
#endif

    std::lock_guard<std::mutex> lock(mutex_);
    const int32_t handle = next_handle_++;
    const float fallback_eff = compute_3d_attenuation(
        clamped_vol, x, y, z, listener_pos_[0], listener_pos_[1], listener_pos_[2], mn, mx);

#if defined(_WIN32)
    if (ensure_fmod_ready_locked() && has_bytes && !audio_bytes.empty()) {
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
                (void)g_fmod.Sound_SetLoopCount(sound, -1);
            }
            if (use_native_3d && g_fmod.Sound_Set3DMinMaxDistance) {
                (void)g_fmod.Sound_Set3DMinMaxDistance(sound, mn, mx);
            }
            void* channel = nullptr;
            rc = g_fmod.System_PlaySound(fmod_system_, sound, nullptr, use_native_3d ? 1 : 0, &channel);
            if (rc == 0 && channel) {
                if (use_native_3d) {
                    const FmodVec3 pos{x, y, z};
                    const FmodVec3 vel{0.0f, 0.0f, 0.0f};
                    (void)g_fmod.Channel_Set3DMinMaxDistance(channel, mn, mx);
                    (void)g_fmod.Channel_Set3DAttributes(channel, &pos, &vel);
                    if (g_fmod.Channel_SetVolume) {
                        (void)g_fmod.Channel_SetVolume(channel, clamped_vol);
                    }
                    (void)g_fmod.Channel_SetPaused(channel, 0);
                } else if (g_fmod.Channel_SetVolume) {
                    (void)g_fmod.Channel_SetVolume(channel, fallback_eff);
                }
                if (g_fmod.System_Update) {
                    (void)g_fmod.System_Update(fmod_system_);
                }
                ActiveTrack tr{};
                tr.handle = handle;
                tr.fmod_sound = sound;
                tr.fmod_channel = channel;
                tr.path = virtual_or_disk_path_utf8;
                tr.volume = clamped_vol;
                tr.effective_volume = use_native_3d ? clamped_vol : fallback_eff;
                tr.loop = do_loop;
                tr.active = true;
                tr.is_3d = true;
                tr.native_3d = use_native_3d;
                tr.pos_x = x;
                tr.pos_y = y;
                tr.pos_z = z;
                tr.min_dist = mn;
                tr.max_dist = mx;
                tracks_[handle] = std::move(tr);
                *out_handle = handle;
                logger_logf("INFO", "[AUDIO] Playing OGG 3D '%s' (bytes=%zu, loop=%d, volume=%.2f, pos=(%.1f,%.1f,%.1f), handle=%d, output=%s, native_3d=%d, fmod_rc=0)",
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
            logger_logf("WARN", "[AUDIO] FMOD_System_PlaySound(3D) failed for '%s' rc=%d", virtual_or_disk_path_utf8, rc);
            (void)g_fmod.Sound_Release(sound);
        } else {
            logger_logf("WARN", "[AUDIO] FMOD_System_CreateSound(3D) failed for '%s' (bytes=%zu) rc=%d",
                        virtual_or_disk_path_utf8, audio_bytes.size(), rc);
        }
    } else if (fmod_system_ != nullptr && !has_bytes) {
        logger_logf("WARN", "[AUDIO] OGG 3D '%s' not found in overlay or disk; returning fallback handle=%d",
                    virtual_or_disk_path_utf8, handle);
    }
#endif

    ActiveTrack tr{};
    tr.handle = handle;
    tr.path = virtual_or_disk_path_utf8;
    tr.volume = clamped_vol;
    tr.effective_volume = fallback_eff;
    tr.loop = do_loop;
    tr.active = true;
    tr.is_3d = true;
    tr.native_3d = false;
    tr.pos_x = x;
    tr.pos_y = y;
    tr.pos_z = z;
    tr.min_dist = mn;
    tr.max_dist = mx;
    tracks_[handle] = std::move(tr);
    *out_handle = handle;
    logger_logf("INFO", "[AUDIO] Playing OGG 3D '%s' (bytes=%zu, loop=%d, volume=%.2f, pos=(%.1f,%.1f,%.1f), handle=%d, mode=fallback)",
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
    if (it == tracks_.end()) {
        return NM_ERR_NOT_FOUND;
    }
    auto& tr = it->second;
    tr.is_3d = true;
    tr.pos_x = x;
    tr.pos_y = y;
    tr.pos_z = z;
    if (std::isfinite(min_distance) && min_distance > 0.0f) {
        tr.min_dist = min_distance;
    }
    if (std::isfinite(max_distance) && max_distance > tr.min_dist) {
        tr.max_dist = max_distance;
    }
#if defined(_WIN32)
    if (tr.native_3d && tr.fmod_channel && g_fmod.Channel_Set3DAttributes) {
        const FmodVec3 pos{x, y, z};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        (void)g_fmod.Channel_Set3DAttributes(tr.fmod_channel, &pos, &vel);
        if (g_fmod.Channel_Set3DMinMaxDistance) {
            (void)g_fmod.Channel_Set3DMinMaxDistance(tr.fmod_channel, tr.min_dist, tr.max_dist);
        }
        if (fmod_system_ && g_fmod.System_Update) {
            (void)g_fmod.System_Update(fmod_system_);
        }
        return NM_OK;
    }
#endif
    tr.effective_volume = compute_3d_attenuation(
        tr.volume, tr.pos_x, tr.pos_y, tr.pos_z,
        listener_pos_[0], listener_pos_[1], listener_pos_[2],
        tr.min_dist, tr.max_dist);
#if defined(_WIN32)
    if (tr.fmod_channel && g_fmod.Channel_SetVolume) {
        (void)g_fmod.Channel_SetVolume(tr.fmod_channel, tr.effective_volume);
    }
#endif
    return NM_OK;
}

void LiveAudioManager::orthogonalize_listener_axes(
    float& fwd_x, float& fwd_y, float& fwd_z,
    float& up_x,  float& up_y,  float& up_z) noexcept {
    auto normalize3 = [](float& vx, float& vy, float& vz, float dx, float dy, float dz) -> bool {
        const float len = std::sqrt(vx * vx + vy * vy + vz * vz);
        if (std::isfinite(len) && len > 1e-6f) {
            vx /= len; vy /= len; vz /= len;
            return true;
        }
        vx = dx; vy = dy; vz = dz;
        return false;
    };
    (void)normalize3(fwd_x, fwd_y, fwd_z, 0.0f, 1.0f, 0.0f);
    // Gram-Schmidt orthogonalization: remove any component of `up` parallel to `fwd`
    // (FMOD_System_Set3DListenerAttributes rejects non-perpendicular vectors with FMOD_ERR_INVALID_PARAM).
    const float dot = up_x * fwd_x + up_y * fwd_y + up_z * fwd_z;
    up_x -= dot * fwd_x;
    up_y -= dot * fwd_y;
    up_z -= dot * fwd_z;
    if (!normalize3(up_x, up_y, up_z, 0.0f, 0.0f, 1.0f)) {
        // Input `up` was zero or collinear with `fwd` — pick a guaranteed perpendicular fallback axis.
        if (std::fabs(fwd_z) < 0.9f) {
            up_x = 0.0f; up_y = 0.0f; up_z = 1.0f;
        } else {
            up_x = 1.0f; up_y = 0.0f; up_z = 0.0f;
        }
        const float d2 = up_x * fwd_x + up_y * fwd_y + up_z * fwd_z;
        up_x -= d2 * fwd_x;
        up_y -= d2 * fwd_y;
        up_z -= d2 * fwd_z;
        (void)normalize3(up_x, up_y, up_z, 0.0f, 0.0f, 1.0f);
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
    listener_pos_[0] = pos_x; listener_pos_[1] = pos_y; listener_pos_[2] = pos_z;
    listener_fwd_[0] = fwd_x; listener_fwd_[1] = fwd_y; listener_fwd_[2] = fwd_z;
    listener_up_[0]  = up_x;  listener_up_[1]  = up_y;  listener_up_[2]  = up_z;

#if defined(_WIN32)
    if (fmod_system_ && fmod_3d_ready_ && g_fmod.System_Set3DListenerAttributes) {
        const FmodVec3 pos{pos_x, pos_y, pos_z};
        const FmodVec3 vel{0.0f, 0.0f, 0.0f};
        const FmodVec3 fwd{fwd_x, fwd_y, fwd_z};
        const FmodVec3 up{up_x, up_y, up_z};
        (void)g_fmod.System_Set3DListenerAttributes(fmod_system_, 0, &pos, &vel, &fwd, &up);
        if (g_fmod.System_Update) {
            (void)g_fmod.System_Update(fmod_system_);
        }
    }
#endif
    update_fallback_3d_volumes_locked();
    return NM_OK;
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
    int32_t*    out_handle) {
    if (!fmod_event_utf8 || fmod_event_utf8[0] == '\0' || !out_handle) {
        return NM_ERR_INVALID_ARG;
    }

    const float clamped_vol = clamp_volume(volume);
    int32_t handle = 0;
    uint64_t base = 0;
    nm_build_id_t build = NM_BUILD_UNKNOWN;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        handle = next_handle_++;
        base = game_image_base_;
        build = build_id_;
        ActiveTrack tr{};
        tr.handle = handle;
        tr.path = fmod_event_utf8;
        tr.volume = clamped_vol;
        tr.effective_volume = clamped_vol;
        tr.loop = false;
        tr.active = true;
        tracks_[handle] = std::move(tr);

        // Bound fire-and-forget event tracks (those without an FMOD channel/sound) to at most 64 entries.
        constexpr size_t kMaxEventTracks = 64;
        size_t event_count = 0;
        int32_t oldest_event_handle = 0;
        for (const auto& kv : tracks_) {
            if (!kv.second.loop && kv.second.fmod_channel == nullptr && kv.second.fmod_sound == nullptr) {
                ++event_count;
                if (oldest_event_handle == 0 || kv.first < oldest_event_handle) {
                    oldest_event_handle = kv.first;
                }
            }
        }
        if (event_count > kMaxEventTracks && oldest_event_handle != 0 && oldest_event_handle != handle) {
            tracks_.erase(oldest_event_handle);
        }
    }
    (void)base;
    (void)build;

#if defined(_WIN32)
    // Route named FMOD Studio events through PoE's native Audio::GetHolder -> WrapRequest -> SubmitRequest
    // when running inside a live 3.29 client process (08-deep-analysis.md §6).
    if (build != NM_BUILD_SYNTHETIC && build != NM_BUILD_UNKNOWN && base != 0) {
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
                utf8_to_wide_audio(fmod_event_utf8),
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
            logger_logf("INFO", "[AUDIO] Submitted engine audio event '%s' (vol=%.2f, handle=%d, st=%d, rc=%lld)",
                        fmod_event_utf8, clamped_vol, handle, static_cast<int>(st), static_cast<long long>(rc));
        }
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
    if (it->second.fmod_channel) {
        if (g_fmod.Channel_SetVolume) {
            (void)g_fmod.Channel_SetVolume(it->second.fmod_channel, 0.0f);
        }
        if (g_fmod.Channel_Stop) {
            stop_rc = g_fmod.Channel_Stop(it->second.fmod_channel);
        }
    }
    if (it->second.fmod_sound && g_fmod.Sound_Release) {
        release_rc = g_fmod.Sound_Release(it->second.fmod_sound);
    }
    if (fmod_system_ && g_fmod.System_Update) {
        (void)g_fmod.System_Update(fmod_system_);
    }
    tracks_.erase(it);
    logger_logf("INFO", "[AUDIO] Stopped handle=%d (fmod_rc=%d, release_rc=%d)",
                channel_handle, stop_rc, release_rc);
#else
    tracks_.erase(it);
    logger_logf("INFO", "[AUDIO] Stopped handle=%d (fmod_rc=0)", channel_handle);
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
    if (it == tracks_.end()) {
        return NM_ERR_INVALID_ARG;
    }
    it->second.volume = clamped;
    if (it->second.is_3d && !it->second.native_3d) {
        it->second.effective_volume = compute_3d_attenuation(
            clamped, it->second.pos_x, it->second.pos_y, it->second.pos_z,
            listener_pos_[0], listener_pos_[1], listener_pos_[2],
            it->second.min_dist, it->second.max_dist);
    } else {
        it->second.effective_volume = clamped;
    }
#if defined(_WIN32)
    if (it->second.fmod_channel && g_fmod.Channel_SetVolume) {
        (void)g_fmod.Channel_SetVolume(it->second.fmod_channel, it->second.effective_volume);
    }
#endif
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
    if (it->second.fmod_channel && g_fmod.Channel_IsPlaying) {
        int32_t playing = 0;
        const int32_t rc = g_fmod.Channel_IsPlaying(it->second.fmod_channel, &playing);
        if (rc == 0 && playing != 0) {
            *out_playing = 1;
            return NM_OK;
        }
        if (!it->second.loop) {
            if (it->second.fmod_sound && g_fmod.Sound_Release) {
                (void)g_fmod.Sound_Release(it->second.fmod_sound);
            }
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
    if (fmod_system_ && g_fmod.System_Update) {
        (void)g_fmod.System_Update(fmod_system_);
    }
    if (g_fmod.Channel_IsPlaying) {
        for (auto it = tracks_.begin(); it != tracks_.end();) {
            if (!it->second.loop && it->second.fmod_channel != nullptr) {
                int32_t playing = 0;
                const int32_t rc = g_fmod.Channel_IsPlaying(it->second.fmod_channel, &playing);
                if (rc != 0 || playing == 0) {
                    if (it->second.fmod_sound && g_fmod.Sound_Release) {
                        (void)g_fmod.Sound_Release(it->second.fmod_sound);
                    }
                    it = tracks_.erase(it);
                    continue;
                }
            }
            ++it;
        }
    }
#endif
}

void LiveAudioManager::reset() {
    std::lock_guard<std::mutex> lock(mutex_);
    release_fmod_locked();
    dll_dir_.clear();
    game_image_base_ = 0;
    build_id_ = NM_BUILD_UNKNOWN;
    overlay_ = nullptr;
    next_handle_ = 1;
}

} // namespace nativemods
