#pragma once

#include "nativemods_abi.h"

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

namespace nativemods {

class OverlayAndChannels;

// Live Win64 audio backend using PoE 3.29.3d's shipped fmod.dll (FMOD Core 2.03,
// dynamically loaded with zero link-time import dependency) for looping .ogg playback,
// plus PoE's own audio manager (0xffaa90 / 0xf0ae0 / 0xff86e0) for FMOD Studio events.
// Gracefully falls back to FMOD_OUTPUTTYPE_NOSOUND when no audio device is available,
// and to tracked handles when fmod.dll is absent (Linux tests / standalone Wine smoke).
class LiveAudioManager {
public:
    LiveAudioManager() = default;
    ~LiveAudioManager();

    LiveAudioManager(const LiveAudioManager&) = delete;
    LiveAudioManager& operator=(const LiveAudioManager&) = delete;

    void configure(
        const std::string& dll_dir_utf8,
        uint64_t           game_image_base,
        nm_build_id_t      build_id,
        OverlayAndChannels* overlay,
        uint64_t           host_epoch = 0);

    void set_accepting(bool accepting) noexcept;

    nm_status_t play_ogg(
        const char* virtual_or_disk_path_utf8,
        float       volume,
        int32_t     loop,
        int32_t*    out_handle,
        uint64_t    expected_host_epoch = 0);

    nm_status_t play_ogg_3d(
        const char* virtual_or_disk_path_utf8,
        float       x,
        float       y,
        float       z,
        float       volume,
        float       min_distance,
        float       max_distance,
        int32_t     loop,
        int32_t*    out_handle,
        uint64_t    expected_host_epoch = 0);

    nm_status_t set_channel_3d_attributes(
        int32_t channel_handle,
        float   x,
        float   y,
        float   z,
        float   min_distance,
        float   max_distance);

    nm_status_t set_listener_3d_attributes(
        float pos_x, float pos_y, float pos_z,
        float fwd_x, float fwd_y, float fwd_z,
        float up_x,  float up_y,  float up_z);

    nm_status_t play_event(
        const char* fmod_event_utf8,
        float       volume,
        int32_t*    out_handle,
        uint64_t    expected_host_epoch = 0);

    nm_status_t stop(int32_t channel_handle);
    nm_status_t set_volume(int32_t channel_handle, float volume);
    nm_status_t is_playing(int32_t channel_handle, int32_t* out_playing);

    // Pure deterministic 3D helpers (used by fallback mode, FMOD listener setup & unit tests).
    // FMOD Core 2.03 default left-handed mode (FMOD_INIT_NORMAL = 0x0, +right = up x fwd):
    // PoE 3.29 is Z-down (world up = (0, 0, -1)) with a left-handed camera basis
    // (dot(cross(screen_up, eye_to_look), screen_right) = +1.0). Using FMOD_INIT_NORMAL (0x0) with
    // true world_up = (0, 0, -1) matches all three camera axes (right, up, forward) with zero elevation flip.
    using FmodSystemSetOutputFn = int32_t(NM_CALL*)(void* system, uint32_t output_type);
    using FmodSystemInitFn      = int32_t(NM_CALL*)(void* system, int32_t max_channels, uint32_t flags, void* extra);
    static constexpr uint32_t kFmodInitNormal    = 0x00000000u;
    static constexpr uint32_t kFmodOutputNoSound = 3u;
    static constexpr uint32_t fmod_init_flags() noexcept { return kFmodInitNormal; }
    static nm_status_t map_fmod_status(int32_t rc) noexcept;
    static void resolve_play_3d_distances(
        float min_distance,
        float max_distance,
        float& out_min,
        float& out_max) noexcept;
    static bool resolve_channel_3d_distances(
        float cur_min,
        float cur_max,
        float min_distance,
        float max_distance,
        float& out_min,
        float& out_max) noexcept;
    static int32_t init_fmod_system_with_fallback(
        void*                 system,
        int32_t               max_channels,
        FmodSystemInitFn      system_init,
        FmodSystemSetOutputFn system_set_output,
        bool*                 out_nosound) noexcept;
    static float compute_3d_attenuation(
        float base_volume,
        float src_x, float src_y, float src_z,
        float listener_x, float listener_y, float listener_z,
        float min_distance,
        float max_distance) noexcept;
    static void orthogonalize_listener_axes(
        float& fwd_x, float& fwd_y, float& fwd_z,
        float& up_x,  float& up_y,  float& up_z) noexcept;

    nm_status_t get_effective_volume(int32_t channel_handle, float* out_volume);

    // Pin the wrapper and resolve any loaded Studio exports before taking the host's initialization lock. Capture
    // registers nothing without it.
    static void prepare_game_studio_capture(void* exe_module) noexcept;
    // Points the exe's delay-load import of FMOD Studio's System::update at a wrapper that, after each real update on
    // the game's own thread, reads the game's sound-effect volume, so mod sounds can follow the game's volume
    // sliders. True when the import was registered for capture; capture may still be pending delay-load resolution.
    static bool  capture_game_studio_system(void* exe_module) noexcept;
    // Same; only the Studio export itself is wrapped now, so the loader range is ignored.
    static bool  capture_game_studio_system(void* exe_module, uintptr_t loader_begin, uintptr_t loader_end) noexcept;
    static bool  start_game_studio_capture_monitor() noexcept;
    static void stop_game_studio_capture() noexcept;
    static void* game_studio_system() noexcept;
    // The game's combined sound-effect and master volume read after its latest update, or NaN before the first successful read.
    static float game_sfx_volume() noexcept;

    using StudioGetVcaFn       = int32_t(NM_CALL*)(void* studio_system, const char* path, void** out_vca);
    using StudioVcaGetVolumeFn = int32_t(NM_CALL*)(void* vca, float* out_volume, float* out_final_volume);
    // Slider value (0..1) of the game's VCA at path into *out. *cached_vca keeps the VCA between calls and is looked
    // up again when reading through it fails. False, *out untouched, when it cannot be read.
    static bool read_vca_slider(void* studio_system, const char* path, void** cached_vca,
                                      StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume, float* out) noexcept;
    // Whether LECE's master volume should change to the published game volume (NaN = never read: keep it).
    static bool game_volume_changed(float published, float applied) noexcept;
    // Whether a change is worth a log line: a step of 0.05 or more since the last line, or reaching 0 or 1.
    static bool game_volume_change_worth_logging(float logged, float now) noexcept;

    // Tests only: the Studio functions the wrapper reads with (null = from fmodstudio.dll), and a full reset.
    static void set_studio_api_for_tests(StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume) noexcept;
    static void set_studio_api_for_tests(StudioGetVcaFn get_vca, StudioVcaGetVolumeFn get_volume,
                                         void* update_export) noexcept;
    static void reset_game_studio_capture_for_tests() noexcept;
    // One monitor pass, run now instead of on the timer.
    static void run_capture_check_for_tests() noexcept;
    std::mutex& mutex_for_tests() noexcept { return mutex_; }
    using ChannelSet3DAttrTestFn = int32_t(NM_CALL*)(void* channel, const void* pos, const void* vel);
    using ChannelSet3DMinMaxDistTestFn = int32_t(NM_CALL*)(void* channel, float min_distance, float max_distance);
    static ChannelSet3DAttrTestFn set_channel_3d_attr_fn_for_tests(ChannelSet3DAttrTestFn fn) noexcept;
    static ChannelSet3DMinMaxDistTestFn set_channel_3d_minmax_fn_for_tests(ChannelSet3DMinMaxDistTestFn fn) noexcept;
    int32_t seed_native_3d_track_for_tests(float x, float y, float z, float min_dist, float max_dist,
                                           bool is_fake_for_tests = true);
    bool get_track_3d_for_tests(int32_t handle, float& out_x, float& out_y, float& out_z,
                                float& out_min, float& out_max);
#if defined(_WIN32)
    static void store_loaded_3d_exports_for_tests(ChannelSet3DAttrTestFn attr_fn,
                                                  ChannelSet3DMinMaxDistTestFn dist_fn) noexcept;
    static ChannelSet3DAttrTestFn get_real_channel_3d_attr_fn_for_tests() noexcept;
    static ChannelSet3DMinMaxDistTestFn get_real_channel_3d_minmax_fn_for_tests() noexcept;
    static ChannelSet3DAttrTestFn get_active_channel_3d_attr_fn_for_tests() noexcept;
    static ChannelSet3DMinMaxDistTestFn get_active_channel_3d_minmax_fn_for_tests() noexcept;
    struct FmodPlay3DTestApi {
        int32_t(NM_CALL* create_sound)(void* sys, const char* name, uint32_t mode, void* exinfo, void** out_sound) = nullptr;
        int32_t(NM_CALL* play_sound)(void* sys, void* sound, void* group, int32_t paused, void** out_channel) = nullptr;
        int32_t(NM_CALL* sound_set_loop_count)(void* sound, int32_t count) = nullptr;
        int32_t(NM_CALL* sound_release)(void* sound) = nullptr;
        int32_t(NM_CALL* sound_set_3d_minmax)(void* sound, float mn, float mx) = nullptr;
        int32_t(NM_CALL* channel_stop)(void* channel) = nullptr;
        int32_t(NM_CALL* channel_set_volume)(void* channel, float volume) = nullptr;
        int32_t(NM_CALL* channel_set_paused)(void* channel, int32_t paused) = nullptr;
        int32_t(NM_CALL* channel_is_playing)(void* channel, int32_t* out_playing) = nullptr;
        int32_t(NM_CALL* system_update)(void* sys) = nullptr;
        int32_t(NM_CALL* system_release)(void* sys) = nullptr;
        int32_t(NM_CALL* system_get_master_group)(void* sys, void** group) = nullptr;
        int32_t(NM_CALL* group_set_volume)(void* group, float volume) = nullptr;
        int32_t(NM_CALL* system_set_listener)(void* sys, int32_t listener, const void* pos, const void* vel,
                                             const void* fwd, const void* up) = nullptr;
    };
    void seed_fmod_for_play_3d_tests(void* fake_system, bool fmod_3d_ready, const FmodPlay3DTestApi& api,
                                     OverlayAndChannels* overlay, FmodPlay3DTestApi* out_prev = nullptr) noexcept;
    void clear_fmod_for_play_3d_tests(const FmodPlay3DTestApi* restore = nullptr) noexcept;
    size_t orphan_count_for_tests() noexcept;
    bool has_fmod_system_for_tests() noexcept;
#endif
    void set_next_handle_for_tests(int32_t next_handle) noexcept;

    void tick_update();
    bool reset();

private:
    struct ActiveTrack {
        int32_t     handle = 0;
        void*       fmod_sound = nullptr;
        void*       fmod_channel = nullptr;
        std::string path;
        float       volume = 1.0f;
        float       effective_volume = 1.0f;
        bool        loop = false;
        bool        active = false;
        bool        committed = true;
        bool        is_3d = false;
        bool        native_3d = false;
        bool        is_fake_for_tests = false;
        bool        owns_fmod_handles = true;
        bool        stop_failure_logged = false;
        bool        fallback_volume_failure_logged = false;
        float       pos_x = 0.0f;
        float       pos_y = 0.0f;
        float       pos_z = 0.0f;
        float       min_dist = 100.0f;
        float       max_dist = 1000.0f;
    };

    enum class FmodReadyState { Ready, Unavailable, Failed };
    FmodReadyState ensure_fmod_ready_locked();
    bool release_fmod_locked();
    int32_t update_fallback_3d_volumes_locked();
    void apply_game_volume_locked();
    void evict_excess_event_tracks_locked(int32_t protected_handle, std::vector<int32_t>* out_evicted = nullptr);
    int32_t allocate_handle_locked() noexcept;
#if defined(_WIN32)
    void update_fmod_system_locked(const char* context) noexcept;
    void retry_orphan_fmod_handles_locked() noexcept;
    bool record_orphan_fmod_handles_locked(void* sound, void* channel) noexcept;
#endif

    std::mutex                             mutex_;
    std::condition_variable                event_cv_;
    uint32_t                               active_event_submits_ = 0;
    std::atomic<bool>                      accepting_{true};
    bool                                   teardown_pending_ = false;
    uint64_t                               host_epoch_ = 0;
    std::atomic<uint64_t>                  lifecycle_epoch_{1};
    std::string                            dll_dir_;
    uint64_t                               game_image_base_ = 0;
    nm_build_id_t                          build_id_ = NM_BUILD_UNKNOWN;
    OverlayAndChannels*                    overlay_ = nullptr;
    int32_t                                next_handle_ = 1;
    std::unordered_map<int32_t, ActiveTrack> tracks_;
#if defined(_WIN32)
    std::vector<std::pair<void*, void*>>   orphaned_fmod_handles_; // (sound, channel) whose cleanup failed
#endif
    float                                  listener_pos_[3] = {0.0f, 0.0f, 0.0f};
    float                                  listener_fwd_[3] = {0.0f, 1.0f, 0.0f};
    float                                  listener_up_[3]  = {0.0f, 0.0f, -1.0f};
    uint64_t                               listener_attr_fail_count_ = 0;
    uint64_t                               system_update_fail_count_ = 0;
    uint64_t                               set_volume_fail_count_ = 0;

#if defined(_WIN32)
    void* fmod_module_ = nullptr;
    void* fmod_system_ = nullptr;
    bool  fmod_init_attempted_ = false;
    bool  fmod_init_failed_ = false;
    bool  fmod_nosound_ = false;
    bool  fmod_3d_ready_ = false;
    float applied_game_volume_ = 1.0f;
    float logged_game_volume_ = 1.0f;
#endif
};

} // namespace nativemods
