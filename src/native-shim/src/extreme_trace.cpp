#include "extreme_trace.hpp"

#include "shim_logger.hpp"

#include <algorithm>
#include <array>
#include <cerrno>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <ctime>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#if defined(_WIN32)
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <fcntl.h>
#include <pthread.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace nativemods::trace {

std::atomic<uint32_t> g_trace_mask{0};
std::atomic<bool> g_has_pending_chat{false};

namespace {

// Checked before touching state() so disabled runs allocate zero TraceState memory
// and crash paths never allocate on the heap when tracing was never enabled.
std::atomic<bool> g_trace_initialized{false};
std::atomic<bool> g_rings_allocated{false};

constexpr size_t kRingCapacity = 16384u; // power of 2
constexpr size_t kStageReserve = 256u * 1024u;
constexpr uint64_t kHitchThresholdUs = 50000u; // 50 ms
constexpr uint32_t kHeartbeatInterval = 60u;
constexpr uint64_t kDefaultStreamMaxBytes = 256ULL * 1024ULL * 1024ULL;

// Returns valid UTF-8 sequence length (2..4) for a non-ASCII byte at p, or 0 if invalid.
// Safe on NUL-terminated strings because 0x00 fails continuation-byte checks before advancing.
size_t utf8_valid_seq_len(const unsigned char* p) noexcept {
    const unsigned char b0 = p[0];
    if (b0 >= 0xC2u && b0 <= 0xDFu) {
        return ((p[1] & 0xC0u) == 0x80u) ? 2u : 0u;
    }
    if (b0 == 0xE0u) {
        return (p[1] >= 0xA0u && p[1] <= 0xBFu && (p[2] & 0xC0u) == 0x80u) ? 3u : 0u;
    }
    if ((b0 >= 0xE1u && b0 <= 0xECu) || (b0 >= 0xEEu && b0 <= 0xEFu)) {
        return ((p[1] & 0xC0u) == 0x80u && (p[2] & 0xC0u) == 0x80u) ? 3u : 0u;
    }
    if (b0 == 0xEDu) {
        return (p[1] >= 0x80u && p[1] <= 0x9Fu && (p[2] & 0xC0u) == 0x80u) ? 3u : 0u;
    }
    if (b0 == 0xF0u) {
        return (p[1] >= 0x90u && p[1] <= 0xBFu &&
                (p[2] & 0xC0u) == 0x80u && (p[3] & 0xC0u) == 0x80u) ? 4u : 0u;
    }
    if (b0 >= 0xF1u && b0 <= 0xF3u) {
        return ((p[1] & 0xC0u) == 0x80u &&
                (p[2] & 0xC0u) == 0x80u && (p[3] & 0xC0u) == 0x80u) ? 4u : 0u;
    }
    if (b0 == 0xF4u) {
        return (p[1] >= 0x80u && p[1] <= 0x8Fu &&
                (p[2] & 0xC0u) == 0x80u && (p[3] & 0xC0u) == 0x80u) ? 4u : 0u;
    }
    return 0u;
}

// Inline string copy guaranteed NUL-terminated and UTF-8 boundary-safe on truncation.
template <size_t N>
void copy_cstr(char (&dst)[N], const char* src) noexcept {
    if (!src) {
        dst[0] = '\0';
        return;
    }
    size_t i = 0;
    while (i + 1 < N && src[i] != '\0') {
        dst[i] = src[i];
        ++i;
    }
    if (src[i] != '\0' && i > 0) {
        // Avoid splitting a trailing multi-byte UTF-8 code point at the N-1 clamp.
        size_t k = i;
        while (k > 0 && (static_cast<unsigned char>(dst[k - 1]) & 0xC0u) == 0x80u) {
            --k;
        }
        const size_t cont_count = i - k;
        if (k > 0) {
            const unsigned char lead = static_cast<unsigned char>(dst[k - 1]);
            size_t expected = 1u;
            if ((lead & 0xE0u) == 0xC0u) expected = 2u;
            else if ((lead & 0xF0u) == 0xE0u) expected = 3u;
            else if ((lead & 0xF8u) == 0xF0u) expected = 4u;
            if (expected > 1u && (1u + cont_count) < expected) {
                i = k - 1u;
            }
        }
    }
    dst[i] = '\0';
}

uint64_t current_tid_u64() noexcept {
#if defined(_WIN32)
    const uint64_t tid = static_cast<uint64_t>(GetCurrentThreadId());
    return tid != 0 ? tid : 1ULL;
#else
    return static_cast<uint64_t>(::pthread_self()) | 1ULL;
#endif
}

uint32_t current_tid() noexcept {
#if defined(_WIN32)
    return static_cast<uint32_t>(GetCurrentThreadId());
#else
    return static_cast<uint32_t>(::pthread_self());
#endif
}

double sanitize_finite(double v) noexcept {
    return std::isfinite(v) ? v : 0.0;
}

struct FixedMillis3 {
    const char* sign;
    long long whole;
    long long frac;
};

// Locale-independent 3-decimal fixed-point split for JSON numbers (avoids LC_NUMERIC commas).
FixedMillis3 to_fixed_millis3(double v) noexcept {
    if (!std::isfinite(v)) {
        return {"", 0, 0};
    }
    constexpr double kMaxMs = 9.0e15; // well below INT64_MAX / 1000 (~9.22e15)
    if (v > kMaxMs) v = kMaxMs;
    if (v < -kMaxMs) v = -kMaxMs;
    const bool neg = v < 0.0;
    const double abs_scaled = std::floor(std::fabs(v) * 1000.0 + 0.5);
    const long long total_us = static_cast<long long>(abs_scaled);
    if (total_us == 0) {
        return {"", 0, 0};
    }
    return {neg ? "-" : "", total_us / 1000LL, total_us % 1000LL};
}

// Lock-free owner-tracked spinlock. Unlike std::mutex::try_lock(),
// try_lock_crash_safe() detects self-reentrancy cleanly without UB.
class OwnerSpinLock {
public:
    void lock() noexcept {
        const uint64_t tid = current_tid_u64();
        uint64_t expected = 0;
        while (!owner_.compare_exchange_weak(
                   expected, tid, std::memory_order_acquire, std::memory_order_relaxed)) {
            expected = 0;
            std::this_thread::yield();
        }
    }

    bool try_lock_crash_safe(uint32_t max_spins = 1024u) noexcept {
        const uint64_t tid = current_tid_u64();
        for (uint32_t i = 0; i <= max_spins; ++i) {
            const uint64_t cur = owner_.load(std::memory_order_acquire);
            if (cur == tid) {
                return false;
            }
            if (cur == 0) {
                uint64_t expected = 0;
                if (owner_.compare_exchange_strong(
                        expected, tid, std::memory_order_acquire, std::memory_order_relaxed)) {
                    return true;
                }
            }
            if (i < max_spins) {
                std::this_thread::yield();
            }
        }
        return false;
    }

    void unlock() noexcept {
        owner_.store(0, std::memory_order_release);
    }

private:
    std::atomic<uint64_t> owner_{0};
};

class SpinLockGuard {
public:
    explicit SpinLockGuard(OwnerSpinLock& lock) noexcept : lock_(lock) { lock_.lock(); }
    ~SpinLockGuard() noexcept { lock_.unlock(); }
    SpinLockGuard(const SpinLockGuard&) = delete;
    SpinLockGuard& operator=(const SpinLockGuard&) = delete;

private:
    OwnerSpinLock& lock_;
};

class TrySpinLockGuard {
public:
    TrySpinLockGuard(OwnerSpinLock& lock, uint32_t max_spins) noexcept
        : lock_(lock), locked_(lock.try_lock_crash_safe(max_spins)) {}
    ~TrySpinLockGuard() noexcept {
        if (locked_) lock_.unlock();
    }
    bool owns_lock() const noexcept { return locked_; }
    TrySpinLockGuard(const TrySpinLockGuard&) = delete;
    TrySpinLockGuard& operator=(const TrySpinLockGuard&) = delete;

private:
    OwnerSpinLock& lock_;
    bool locked_ = false;
};

#if defined(_WIN32)
HANDLE open_file_no_reparse_w(const wchar_t* wpath) noexcept {
    if (!wpath || wpath[0] == L'\0') return INVALID_HANDLE_VALUE;
    HANDLE h = CreateFileW(
        wpath,
        GENERIC_WRITE,
        FILE_SHARE_READ,
        nullptr,
        OPEN_ALWAYS,
        FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT,
        nullptr);
    if (h == INVALID_HANDLE_VALUE) return INVALID_HANDLE_VALUE;
    if (GetFileType(h) != FILE_TYPE_DISK) {
        CloseHandle(h);
        return INVALID_HANDLE_VALUE;
    }
    BY_HANDLE_FILE_INFORMATION info{};
    const DWORD forbidden = FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY;
    if (!GetFileInformationByHandle(h, &info) ||
        (info.dwFileAttributes & forbidden) != 0 ||
        info.nNumberOfLinks > 1u) {
        CloseHandle(h);
        return INVALID_HANDLE_VALUE;
    }
    if (!SetEndOfFile(h)) {
        CloseHandle(h);
        return INVALID_HANDLE_VALUE;
    }
    return h;
}
#else
int open_file_no_follow(const char* path) noexcept {
    if (!path || path[0] == '\0') return -1;
    int flags = O_WRONLY | O_CREAT | O_NOFOLLOW | O_NONBLOCK;
#ifdef O_CLOEXEC
    flags |= O_CLOEXEC;
#endif
    const int fd = ::open(path, flags, 0600);
    if (fd < 0) return -1;
    struct stat st{};
    if (::fstat(fd, &st) != 0 || !S_ISREG(st.st_mode) || st.st_nlink > 1u) {
        ::close(fd);
        return -1;
    }
    const int cur_flags = ::fcntl(fd, F_GETFL, 0);
    if (cur_flags < 0 || ::fcntl(fd, F_SETFL, cur_flags & ~O_NONBLOCK) != 0) {
        ::close(fd);
        return -1;
    }
    if (::fchmod(fd, 0600) != 0) {
        const int err = errno;
        if (err != ENOTSUP && err != EOPNOTSUPP && err != ENOSYS && err != EINVAL) {
            ::close(fd);
            return -1;
        }
    }
    if (::ftruncate(fd, 0) != 0) {
        ::close(fd);
        return -1;
    }
    return fd;
}
#endif

bool parse_strict_long(const char* s, long min_v, long max_v, long& out) noexcept {
    if (!s || s[0] == '\0' || s[0] == ' ' || s[0] == '\t') return false;
    errno = 0;
    char* end = nullptr;
    const long v = std::strtol(s, &end, 10);
    if (errno != 0 || end == s || *end != '\0') return false;
    if (v < min_v || v > max_v) return false;
    out = v;
    return true;
}

bool parse_strict_ulong(const char* s, int base, unsigned long min_v, unsigned long max_v,
                        unsigned long& out) noexcept {
    if (!s || s[0] == '\0' || s[0] == ' ' || s[0] == '\t' || s[0] == '-') return false;
    errno = 0;
    char* end = nullptr;
    const unsigned long v = std::strtoul(s, &end, base);
    if (errno != 0 || end == s || *end != '\0') return false;
    if (v < min_v || v > max_v) return false;
    out = v;
    return true;
}

uint32_t current_pid() noexcept {
#if defined(_WIN32)
    return static_cast<uint32_t>(GetCurrentProcessId());
#else
    return static_cast<uint32_t>(::getpid());
#endif
}

std::string get_utc_iso_and_tz(int32_t& out_tz_offset_min) {
    out_tz_offset_min = 0;
    char buf[64] = {};
#if defined(_WIN32)
    FILETIME ft{};
    GetSystemTimePreciseAsFileTime(&ft);
    SYSTEMTIME utc{};
    FileTimeToSystemTime(&ft, &utc);
    std::snprintf(buf, sizeof(buf), "%04u-%02u-%02uT%02u:%02u:%02u.%03uZ",
                  utc.wYear, utc.wMonth, utc.wDay,
                  utc.wHour, utc.wMinute, utc.wSecond, utc.wMilliseconds);
    TIME_ZONE_INFORMATION tzi{};
    const DWORD tz_id = GetTimeZoneInformation(&tzi);
    LONG bias = tzi.Bias;
    if (tz_id == TIME_ZONE_ID_DAYLIGHT) bias += tzi.DaylightBias;
    else if (tz_id == TIME_ZONE_ID_STANDARD) bias += tzi.StandardBias;
    out_tz_offset_min = -static_cast<int32_t>(bias);
#else
    using namespace std::chrono;
    const auto now = system_clock::now();
    const auto ms = duration_cast<milliseconds>(now.time_since_epoch()) % 1000;
    const std::time_t tt = system_clock::to_time_t(now);
    std::tm utc_tm{};
    gmtime_r(&tt, &utc_tm);
    std::snprintf(buf, sizeof(buf), "%04d-%02d-%02dT%02d:%02d:%02d.%03lldZ",
                  utc_tm.tm_year + 1900, utc_tm.tm_mon + 1, utc_tm.tm_mday,
                  utc_tm.tm_hour, utc_tm.tm_min, utc_tm.tm_sec,
                  static_cast<long long>(ms.count()));
    std::tm local_tm{};
    localtime_r(&tt, &local_tm);
    out_tz_offset_min = static_cast<int32_t>(local_tm.tm_gmtoff / 60);
#endif
    return std::string(buf);
}

std::string parent_dir_of(const std::string& path) {
    const size_t pos = path.find_last_of("\\/");
    if (pos == std::string::npos) return {};
    return path.substr(0, pos);
}

std::string env_str(const char* name) {
#if defined(_WIN32)
    wchar_t wname[128] = {};
    const int nlen = MultiByteToWideChar(CP_UTF8, 0, name, -1, wname, 128);
    if (nlen <= 0) return {};
    wchar_t buf[1024] = {};
    const DWORD len = GetEnvironmentVariableW(wname, buf, 1024);
    if (len == 0 || len >= 1024) return {};
    const int needed = WideCharToMultiByte(
        CP_UTF8, 0, buf, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, buf, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
#else
    const char* v = std::getenv(name);
    return v ? std::string(v) : std::string();
#endif
}

std::string resolve_trace_dir(const std::string& default_dir_utf8) {
    std::string dir;
    std::string log_path = env_str("LECE_LOG_PATH");
    if (log_path.empty()) log_path = env_str("NATIVEMODS_LOG_PATH");
    if (!log_path.empty()) {
        dir = parent_dir_of(log_path);
    }
    if (dir.empty()) dir = default_dir_utf8;
    if (!dir.empty() && dir.back() != '\\' && dir.back() != '/') {
#if defined(_WIN32)
        dir.push_back('\\');
#else
        dir.push_back('/');
#endif
    }
    return dir;
}

std::string default_trace_path(const std::string& default_dir_utf8, bool is_dump) {
    const std::string dir = resolve_trace_dir(default_dir_utf8);
    char fname[96] = {};
    if (is_dump) {
        std::time_t tt = std::time(nullptr);
        std::tm tm_val{};
#if defined(_WIN32)
        localtime_s(&tm_val, &tt);
#else
        localtime_r(&tt, &tm_val);
#endif
        std::snprintf(fname, sizeof(fname), "lece-trace-dump-%04d%02d%02d-%02d%02d%02d.ndjson",
                      tm_val.tm_year + 1900, tm_val.tm_mon + 1, tm_val.tm_mday,
                      tm_val.tm_hour, tm_val.tm_min, tm_val.tm_sec);
    } else {
        std::snprintf(fname, sizeof(fname), "lece-trace-%u.ndjson", current_pid());
    }
    return dir + fname;
}

std::string default_crash_trace_path(const std::string& default_dir_utf8) {
    const std::string dir = resolve_trace_dir(default_dir_utf8);
    char fname[96] = {};
    std::snprintf(fname, sizeof(fname), "lece_trace_crash_%u.ndjson", current_pid());
    return dir + fname;
}

#if defined(_WIN32)
std::wstring utf8_to_wide(const std::string& s) {
    if (s.empty()) return {};
    const int needed = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, nullptr, 0);
    if (needed <= 1) return {};
    std::wstring out(static_cast<size_t>(needed - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), -1, out.data(), needed);
    return out;
}
#endif

const char* input_ev_name(uint8_t ev) noexcept {
    switch (static_cast<InputEv>(ev)) {
        case InputEv::MouseMove:   return "mouse_move";
        case InputEv::MouseDown:   return "mouse_down";
        case InputEv::MouseUp:     return "mouse_up";
        case InputEv::MouseWheel:  return "mouse_wheel";
        case InputEv::MouseHWheel: return "mouse_hwheel";
        case InputEv::KeyDown:     return "key_down";
        case InputEv::KeyUp:       return "key_up";
        case InputEv::FocusLost:   return "focus_lost";
        case InputEv::FocusGained: return "focus_gained";
    }
    return "unknown";
}

const char* mouse_btn_name(uint32_t btn) noexcept {
    switch (btn) {
        case 0: return "left";
        case 1: return "right";
        case 2: return "middle";
        case 3: return "x1";
        case 4: return "x2";
        default: return "other";
    }
}

double qpc_delta_ms(uint64_t qpc, uint64_t qpc_start, uint64_t freq) noexcept {
    if (freq == 0) return 0.0;
    const int64_t diff = static_cast<int64_t>(qpc) - static_cast<int64_t>(qpc_start);
    return static_cast<double>(diff) * 1000.0 / static_cast<double>(freq);
}

struct TraceState {
    std::atomic<bool> initialized{false};
    std::atomic<bool> stop_requested{false};
    std::atomic<bool> dump_requested{false};
    std::atomic<uint32_t> active_emitters{0};
    std::atomic<uint64_t> sim_frame{0};
    std::atomic<uint64_t> present_frame{0};
    std::atomic<uint64_t> last_reported_dropped{0};
    std::atomic<uint32_t> dump_vk{kDefaultDumpVk};

    uint64_t qpc_start = 0;
    uint64_t freq = 0;
    int32_t tz_offset_min = 0;
    std::string utc_start;
    std::string out_path;
    std::string default_dir;
    uint32_t mask = 0;
    uint32_t ring_sec = 0;
    size_t ring_max_bytes = 64u * 1024u * 1024u;
    uint64_t stream_max_bytes = kDefaultStreamMaxBytes;
    uint64_t stream_bytes_written = 0;
    bool stream_stopped = false;
    std::string meta_line;

    CursorDeltaFilter cursor_filter;

    // 3 wait-free per-producer SPSC rings + 1 lock-free MPSC ring for arbitrary hook threads.
    // Once allocated, rings live for process lifetime (only reset on re-init) so permanent
    // callbacks (e.g. Vulkan wrap_queue_present) or late crash dumps can never UAF.
    std::unique_ptr<SpscRing<TraceSlot, kRingCapacity>>
        rings[static_cast<size_t>(Producer::Count)];
    std::unique_ptr<MpscRing<TraceSlot, kRingCapacity>> event_ring;

    // Background writer thread state.
    std::thread writer;
    std::mutex lifecycle_mutex;

#if defined(_WIN32)
    HANDLE file_handle = INVALID_HANDLE_VALUE;
#else
    FILE* file_ptr = nullptr;
#endif

    // Pre-validated crash dump output path (narrow UTF-8 for POSIX / wide for Win32).
    char crash_path[512] = {};
#if defined(_WIN32)
    wchar_t crash_path_w[512] = {};
#endif
    std::atomic<bool> has_crash_path{false};
    std::atomic<bool> crash_dumped{false};

    // Owner-tracked spinlocks for draining rings and mutating ShadowPlay RAM ring.
    // Crash handler uses try_lock_crash_safe() to avoid UB on self-reentrancy.
    OwnerSpinLock drain_lock;

    struct RingLine {
        uint64_t qpc = 0;
        std::string line;
    };
    OwnerSpinLock ram_ring_lock;
    std::deque<RingLine> ram_ring;
    size_t ram_ring_bytes = 0;

    // Pending UI-thread local chat notification (never invoke UI APIs from writer thread or SEH).
    std::mutex pending_chat_mutex;
    std::string pending_chat;

    void queue_pending_chat(std::string msg) {
        {
            std::lock_guard<std::mutex> lock(pending_chat_mutex);
            pending_chat = std::move(msg);
        }
        g_has_pending_chat.store(true, std::memory_order_release);
    }

    void allocate_rings() {
        for (size_t i = 0; i < static_cast<size_t>(Producer::Count); ++i) {
            if (!rings[i]) {
                rings[i] = std::make_unique<SpscRing<TraceSlot, kRingCapacity>>();
            } else {
                rings[i]->reset();
            }
        }
        if (!event_ring) {
            event_ring = std::make_unique<MpscRing<TraceSlot, kRingCapacity>>();
        } else {
            event_ring->reset();
        }
        g_rings_allocated.store(true, std::memory_order_release);
    }

    bool open_output_file(const std::string& path) {
        close_output_file();
#if defined(_WIN32)
        const std::wstring wpath = utf8_to_wide(path);
        if (wpath.empty()) return false;
        HANDLE h = open_file_no_reparse_w(wpath.c_str());
        if (h == INVALID_HANDLE_VALUE) return false;
        file_handle = h;
        return true;
#else
        const int fd = open_file_no_follow(path.c_str());
        if (fd < 0) return false;
        FILE* fp = ::fdopen(fd, "wb");
        if (!fp) {
            ::close(fd);
            return false;
        }
        file_ptr = fp;
        return true;
#endif
    }

    bool write_raw(const char* data, size_t len) noexcept {
        if (!data || len == 0) return true;
#if defined(_WIN32)
        if (file_handle == INVALID_HANDLE_VALUE) return false;
        size_t off = 0;
        while (off < len) {
            const DWORD chunk = static_cast<DWORD>(
                std::min(len - off, static_cast<size_t>(0x40000000u)));
            DWORD written = 0;
            if (!WriteFile(file_handle, data + off, chunk, &written, nullptr) || written == 0) {
                return false;
            }
            off += static_cast<size_t>(written);
        }
        return true;
#else
        if (!file_ptr) return false;
        size_t off = 0;
        while (off < len) {
            const size_t written = std::fwrite(data + off, 1, len - off, file_ptr);
            if (written == 0) return false;
            off += written;
        }
        return true;
#endif
    }

    bool close_output_file() noexcept {
        bool ok = true;
#if defined(_WIN32)
        if (file_handle != INVALID_HANDLE_VALUE) {
            if (!FlushFileBuffers(file_handle)) ok = false;
            if (!CloseHandle(file_handle)) ok = false;
            file_handle = INVALID_HANDLE_VALUE;
        }
#else
        if (file_ptr) {
            if (std::fflush(file_ptr) != 0) ok = false;
            if (std::fclose(file_ptr) != 0) ok = false;
            file_ptr = nullptr;
        }
#endif
        return ok;
    }

    void build_meta_line() {
        std::string ch_list;
        auto add_ch = [&](uint32_t bit, const char* name) {
            if ((mask & bit) != 0u) {
                if (!ch_list.empty()) ch_list.push_back(',');
                ch_list.push_back('"');
                ch_list += name;
                ch_list.push_back('"');
            }
        };
        add_ch(kChInput, "input");
        add_ch(kChFrame, "frame");
        add_ch(kChHooks, "hooks");
        add_ch(kChUi, "ui");
        add_ch(kChNet, "net");

        char buf[512] = {};
        std::snprintf(
            buf, sizeof(buf),
            "{\"type\":\"meta\",\"v\":1,\"pid\":%u,\"qpc\":%llu,\"qpc_start\":%llu,"
            "\"qpc_freq\":%llu,\"utc\":\"%s\",\"tz_offset_min\":%d,"
            "\"channels\":[%s],\"mode\":\"%s\",\"ring_sec\":%u,\"dump_vk\":%u}\n",
            current_pid(),
            static_cast<unsigned long long>(qpc_start),
            static_cast<unsigned long long>(qpc_start),
            static_cast<unsigned long long>(freq),
            utc_start.c_str(),
            static_cast<int>(tz_offset_min),
            ch_list.c_str(),
            ring_sec > 0 ? "ring" : "file",
            static_cast<unsigned>(ring_sec),
            static_cast<unsigned>(dump_vk.load(std::memory_order_relaxed)));
        meta_line.assign(buf);
    }

    void push_ram_ring_batch(std::vector<RingLine>& lines) {
        if (lines.empty()) return;
        SpinLockGuard lock(ram_ring_lock);
        const uint64_t max_age_ticks = static_cast<uint64_t>(ring_sec) * freq;
        for (auto& item : lines) {
            const uint64_t qpc = item.qpc;
            ram_ring_bytes += item.line.size();
            ram_ring.push_back(std::move(item));
            while (!ram_ring.empty()) {
                const bool too_old = (max_age_ticks > 0 && qpc > ram_ring.front().qpc &&
                                      (qpc - ram_ring.front().qpc) > max_age_ticks);
                const bool too_big = (ram_ring_bytes > ring_max_bytes && ram_ring.size() > 1);
                if (!too_old && !too_big) break;
                ram_ring_bytes -= ram_ring.front().line.size();
                ram_ring.pop_front();
            }
        }
    }

    void dump_ram_ring_to_file() {
        std::string target = out_path.empty() ? default_trace_path(default_dir, true) : out_path;
        const size_t sep = target.find_last_of("\\/");
        const std::string base = (sep == std::string::npos) ? target : target.substr(sep + 1);
        char chat_buf[320] = {};

        // Snapshot under ram_ring_lock and release BEFORE blocking disk I/O so crash dumps
        // and push_ram_ring_batch() are never stalled by file open/write/flush.
        std::vector<std::string> snapshot;
        {
            SpinLockGuard lock(ram_ring_lock);
            snapshot.reserve(ram_ring.size());
            for (const auto& entry : ram_ring) {
                snapshot.push_back(entry.line);
            }
        }
        const size_t count = snapshot.size();

        if (!open_output_file(target)) {
            logger_logf("WARN", "[TRACE] ShadowPlay dump failed to open '%s'",
                        target.c_str());
            std::snprintf(chat_buf, sizeof(chat_buf),
                          "Trace dump failed: cannot open %s", base.c_str());
            queue_pending_chat(chat_buf);
            return;
        }

        bool ok = write_raw(meta_line.data(), meta_line.size());
        std::string stage;
        stage.reserve(kStageReserve);
        for (const auto& line : snapshot) {
            if (!ok) break;
            stage.append(line);
            if (stage.size() >= kStageReserve) {
                if (!write_raw(stage.data(), stage.size())) {
                    ok = false;
                    break;
                }
                stage.clear();
            }
        }
        if (ok && !stage.empty()) {
            ok = write_raw(stage.data(), stage.size());
        }
        const bool closed_ok = close_output_file();
        ok = ok && closed_ok;

        if (ok) {
            logger_logf("INFO", "[TRACE] ShadowPlay dump wrote %zu lines to '%s'",
                        count, target.c_str());
            std::snprintf(chat_buf, sizeof(chat_buf),
                          "Trace dumped: %s (%zu events)", base.c_str(), count);
            queue_pending_chat(chat_buf);
        } else {
            logger_logf("WARN", "[TRACE] ShadowPlay dump write/flush failed for '%s'",
                        target.c_str());
            std::snprintf(chat_buf, sizeof(chat_buf),
                          "Trace dump failed: write error on %s", base.c_str());
            queue_pending_chat(chat_buf);
        }
    }

    void stop_streaming(const char* reason) noexcept {
        if (stream_stopped) return;
        stream_stopped = true;
        g_trace_mask.store(0, std::memory_order_release);
        stop_requested.store(true, std::memory_order_release);
        const bool closed_ok = close_output_file();
        try {
            if (!closed_ok) {
                if (!out_path.empty()) {
                    logger_logf("WARN", "[TRACE] Failed to flush/close output file '%s'",
                                out_path.c_str());
                } else {
                    logger_logf("WARN", "[TRACE] Failed to flush/close output file");
                }
            }
            if (ring_sec > 0) {
                if (!out_path.empty()) {
                    logger_logf("WARN", "[TRACE] Writer stopped (%s) on '%s'",
                                reason, out_path.c_str());
                } else {
                    logger_logf("WARN", "[TRACE] Writer stopped (%s)", reason);
                }
            } else {
                logger_logf("WARN", "[TRACE] Streaming stopped (%s) after %llu bytes on '%s'",
                            reason,
                            static_cast<unsigned long long>(stream_bytes_written),
                            out_path.c_str());
            }
        } catch (...) {
        }
    }

    void drain_once(std::vector<TraceSlot>& batch, std::string& stage) {
        batch.clear();
        if (ring_sec == 0 && stream_stopped) {
            return;
        }
        // Hold drain_lock across pop + sort + push/write so emergency_dump_on_crash()
        // never observes an orphaned in-flight batch between pop and commit.
        // Lock order is strictly drain_lock -> ram_ring_lock (never reversed).
        TrySpinLockGuard drain_guard(drain_lock, 0u);
        if (!drain_guard.owns_lock()) {
            return;
        }
        for (size_t i = 0; i < static_cast<size_t>(Producer::Count); ++i) {
            if (!rings[i]) continue;
            TraceSlot slot{};
            while (rings[i]->try_pop(slot)) {
                batch.push_back(slot);
            }
        }
        if (event_ring) {
            TraceSlot slot{};
            while (event_ring->try_pop(slot)) {
                batch.push_back(slot);
            }
        }
        if (batch.empty()) return;

        // QPC merge-sort across all SPSC + MPSC producer rings.
        std::stable_sort(batch.begin(), batch.end(), [](const TraceSlot& a, const TraceSlot& b) {
            return a.qpc < b.qpc;
        });

        if (ring_sec > 0) {
            std::vector<RingLine> formatted;
            formatted.reserve(batch.size());
            for (const auto& slot : batch) {
                formatted.push_back(RingLine{slot.qpc, format_slot_ndjson(slot, qpc_start, freq)});
            }
            push_ram_ring_batch(formatted);
        } else {
            stage.clear();
            for (const auto& slot : batch) {
                const std::string line = format_slot_ndjson(slot, qpc_start, freq);
                if (stream_bytes_written + stage.size() + line.size() > stream_max_bytes) {
                    if (!stage.empty()) {
                        if (write_raw(stage.data(), stage.size())) {
                            stream_bytes_written += stage.size();
                        }
                        stage.clear();
                    }
                    stop_streaming("max file size reached");
                    return;
                }
                stage.append(line);
                if (stage.size() >= kStageReserve) {
                    if (!write_raw(stage.data(), stage.size())) {
                        stage.clear();
                        stop_streaming("write error");
                        return;
                    }
                    stream_bytes_written += stage.size();
                    stage.clear();
                }
            }
            if (!stage.empty()) {
                if (!write_raw(stage.data(), stage.size())) {
                    stage.clear();
                    stop_streaming("write error");
                    return;
                }
                stream_bytes_written += stage.size();
                stage.clear();
            }
        }
    }

    void writer_loop() noexcept {
        try {
            std::vector<TraceSlot> batch;
            batch.reserve(1024);
            std::string stage;
            stage.reserve(kStageReserve);

            while (!stop_requested.load(std::memory_order_acquire)) {
                drain_once(batch, stage);
                if (dump_requested.exchange(false, std::memory_order_acq_rel) && ring_sec > 0) {
                    dump_ram_ring_to_file();
                }
                if (batch.empty()) {
                    std::this_thread::sleep_for(std::chrono::milliseconds(2));
                }
            }

            // Final drain on orderly shutdown.
            drain_once(batch, stage);
            if (ring_sec > 0) {
                if (dump_requested.exchange(false, std::memory_order_acq_rel) || !out_path.empty()) {
                    dump_ram_ring_to_file();
                }
            } else {
                if (!close_output_file()) {
                    logger_logf("WARN", "[TRACE] Close/flush failed on orderly shutdown for '%s'",
                                out_path.c_str());
                }
            }
        } catch (...) {
            stop_streaming("writer exception");
        }
    }
};

TraceState& state() {
#if defined(_WIN32)
    static TraceState* const inst = new TraceState();
    return *inst;
#else
    static TraceState inst;
    return inst;
#endif
}

#if defined(_WIN32)
void writer_thread_entry(TraceState* st) {
    st->writer_loop();
}
#endif

struct EmitterGuard {
    TraceState& st;
    explicit EmitterGuard(TraceState& s) noexcept : st(s) {
        st.active_emitters.fetch_add(1u, std::memory_order_seq_cst);
    }
    ~EmitterGuard() noexcept {
        st.active_emitters.fetch_sub(1u, std::memory_order_release);
    }
    EmitterGuard(const EmitterGuard&) = delete;
    EmitterGuard& operator=(const EmitterGuard&) = delete;
};

bool push_slot(Producer prod, const TraceSlot& slot) noexcept {
    auto& st = state();
    const size_t idx = static_cast<size_t>(prod);
    if (idx >= static_cast<size_t>(Producer::Count) || !st.rings[idx]) return false;
    return st.rings[idx]->try_push(slot);
}

bool push_event_slot(const TraceSlot& slot) noexcept {
    auto& st = state();
    if (!st.event_ring) return false;
    return st.event_ring->try_push(slot);
}

} // namespace

uint64_t qpc_now() noexcept {
#if defined(_WIN32)
    LARGE_INTEGER now{};
    QueryPerformanceCounter(&now);
    return static_cast<uint64_t>(now.QuadPart);
#else
    using namespace std::chrono;
    return static_cast<uint64_t>(
        duration_cast<nanoseconds>(steady_clock::now().time_since_epoch()).count());
#endif
}

uint64_t qpc_freq() noexcept {
#if defined(_WIN32)
    static const uint64_t f = []() -> uint64_t {
        LARGE_INTEGER q{};
        QueryPerformanceFrequency(&q);
        return static_cast<uint64_t>(q.QuadPart > 0 ? q.QuadPart : 1);
    }();
    return f;
#else
    return 1000000000ULL;
#endif
}

bool CursorDeltaFilter::on_move(int32_t x, int32_t y) noexcept {
    last_raw_x = x;
    last_raw_y = y;
    has_last_raw = true;
    if (!has_last_emitted) {
        last_emitted_x = x;
        last_emitted_y = y;
        has_last_emitted = true;
        return true;
    }
    const int64_t dx = std::abs(static_cast<int64_t>(x) - static_cast<int64_t>(last_emitted_x));
    const int64_t dy = std::abs(static_cast<int64_t>(y) - static_cast<int64_t>(last_emitted_y));
    if (dx + dy >= static_cast<int64_t>(threshold_px)) {
        last_emitted_x = x;
        last_emitted_y = y;
        return true;
    }
    return false;
}

bool CursorDeltaFilter::flush_before_button(int32_t click_x, int32_t click_y,
                                            int32_t& out_x, int32_t& out_y) noexcept {
    last_raw_x = click_x;
    last_raw_y = click_y;
    has_last_raw = true;
    if (!has_last_emitted || click_x != last_emitted_x || click_y != last_emitted_y) {
        out_x = click_x;
        out_y = click_y;
        last_emitted_x = click_x;
        last_emitted_y = click_y;
        has_last_emitted = true;
        return true;
    }
    return false;
}

void CursorDeltaFilter::reset(int32_t threshold) noexcept {
    threshold_px = threshold > 0 ? threshold : 0;
    has_last_raw = false;
    has_last_emitted = false;
    last_raw_x = 0;
    last_raw_y = 0;
    last_emitted_x = 0;
    last_emitted_y = 0;
}

uint32_t parse_channels(const char* spec) noexcept {
    if (!spec || spec[0] == '\0') return 0;
    uint32_t mask = 0;
    const char* p = spec;
    while (*p != '\0') {
        while (*p == ' ' || *p == '\t' || *p == ',') ++p;
        if (*p == '\0') break;
        const char* start = p;
        while (*p != '\0' && *p != ',' && *p != ' ' && *p != '\t') ++p;
        const size_t len = static_cast<size_t>(p - start);
        auto match = [&](const char* tok) -> bool {
            return std::strlen(tok) == len && std::strncmp(start, tok, len) == 0;
        };
        if (match("all") || match("1")) mask |= kChAll;
        else if (match("input")) mask |= kChInput;
        else if (match("frame")) mask |= kChFrame;
        else if (match("hooks") || match("hook")) mask |= kChHooks;
        else if (match("ui")) mask |= kChUi;
        else if (match("net")) mask |= kChNet;
    }
    return mask;
}

bool is_non_sensitive_key_vk(uint32_t vk) noexcept {
    // Allowlist only non-printable hotkey, navigation, and modifier virtual keys.
    // Printable letters (A-Z), digits (0-9), space, backspace, numpad, OEM punctuation,
    // IME, and VK_PACKET are intentionally excluded so typed text/passwords never enter the ring.
    if (vk >= 0x70u && vk <= 0x87u) return true; // VK_F1..VK_F24
    if (vk >= 0x21u && vk <= 0x28u) return true; // VK_PRIOR..VK_DOWN
    if (vk >= 0xA0u && vk <= 0xA5u) return true; // VK_LSHIFT..VK_RMENU
    switch (vk) {
        case 0x09u: // VK_TAB
        case 0x0Du: // VK_RETURN
        case 0x10u: // VK_SHIFT
        case 0x11u: // VK_CONTROL
        case 0x12u: // VK_MENU (Alt)
        case 0x13u: // VK_PAUSE
        case 0x14u: // VK_CAPITAL
        case 0x1Bu: // VK_ESCAPE
        case 0x2Cu: // VK_SNAPSHOT
        case 0x2Du: // VK_INSERT
        case 0x2Eu: // VK_DELETE
        case 0x5Bu: // VK_LWIN
        case 0x5Cu: // VK_RWIN
        case 0x5Du: // VK_APPS
        case 0x90u: // VK_NUMLOCK
        case 0x91u: // VK_SCROLL
            return true;
        default:
            return false;
    }
}

std::string json_escape(const char* s) {
    if (!s) return {};
    std::string out;
    out.reserve(std::strlen(s) + 8);
    const unsigned char* p = reinterpret_cast<const unsigned char*>(s);
    while (*p != '\0') {
        const unsigned char c = *p;
        if (c < 0x80u) {
            switch (c) {
                case '\"': out += "\\\""; break;
                case '\\': out += "\\\\"; break;
                case '\b': out += "\\b"; break;
                case '\f': out += "\\f"; break;
                case '\n': out += "\\n"; break;
                case '\r': out += "\\r"; break;
                case '\t': out += "\\t"; break;
                default:
                    if (c < 0x20u) {
                        char hex[8] = {};
                        std::snprintf(hex, sizeof(hex), "\\u%04x", static_cast<unsigned>(c));
                        out += hex;
                    } else {
                        out.push_back(static_cast<char>(c));
                    }
                    break;
            }
            ++p;
        } else {
            const size_t seq = utf8_valid_seq_len(p);
            if (seq > 0u) {
                out.append(reinterpret_cast<const char*>(p), seq);
                p += seq;
            } else {
                out += "\\ufffd";
                ++p;
            }
        }
    }
    return out;
}

std::string format_slot_ndjson(const TraceSlot& slot, uint64_t qpc_start, uint64_t freq) {
    const FixedMillis3 t_ms = to_fixed_millis3(qpc_delta_ms(slot.qpc, qpc_start, freq));
    char buf[768] = {};
    switch (slot.kind) {
        case SlotKind::SimFrame: {
            const FixedMillis3 dt_ms = to_fixed_millis3(slot.data.frame.dt_ms);
            std::snprintf(
                buf, sizeof(buf),
                "{\"type\":\"frame\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"src\":\"sim\",\"dt_ms\":%s%lld.%03lld,\"hitch\":%s,\"dropped\":%llu}\n",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                dt_ms.sign, dt_ms.whole, dt_ms.frac,
                slot.data.frame.hitch ? "true" : "false",
                static_cast<unsigned long long>(total_dropped()));
            return std::string(buf);
        }

        case SlotKind::PresentFrame: {
            const FixedMillis3 dt_ms = to_fixed_millis3(slot.data.frame.dt_ms);
            std::snprintf(
                buf, sizeof(buf),
                "{\"type\":\"frame\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"src\":\"present\",\"api\":\"%s\",\"dt_ms\":%s%lld.%03lld,\"hitch\":%s,\"dropped\":%llu}\n",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                slot.data.frame.api == 1 ? "dx12" : (slot.data.frame.api == 2 ? "vulkan" : "unknown"),
                dt_ms.sign, dt_ms.whole, dt_ms.frac,
                slot.data.frame.hitch ? "true" : "false",
                static_cast<unsigned long long>(total_dropped()));
            return std::string(buf);
        }

        case SlotKind::Input: {
            const auto ev = static_cast<InputEv>(slot.data.input.ev);
            const bool repeat = (slot.data.input.flags & 0x01u) != 0u;
            const bool overlay_active = (slot.data.input.flags & 0x02u) != 0u;
            const bool want_mouse = (slot.data.input.flags & 0x04u) != 0u;
            const bool want_kbd = (slot.data.input.flags & 0x08u) != 0u;
            if (ev == InputEv::MouseMove) {
                std::snprintf(
                    buf, sizeof(buf),
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"x\":%d,\"y\":%d,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.x, slot.data.input.y,
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::MouseDown || ev == InputEv::MouseUp) {
                std::snprintf(
                    buf, sizeof(buf),
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"x\":%d,\"y\":%d,\"btn\":\"%s\",\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.x, slot.data.input.y,
                    mouse_btn_name(slot.data.input.vk_or_btn),
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::MouseWheel || ev == InputEv::MouseHWheel) {
                std::snprintf(
                    buf, sizeof(buf),
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"delta\":%d,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.delta,
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::KeyDown || ev == InputEv::KeyUp) {
                std::snprintf(
                    buf, sizeof(buf),
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"vk\":%u,\"scan\":%u,\"rep\":%s,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.vk_or_btn, slot.data.input.scan,
                    repeat ? "true" : "false",
                    (overlay_active && want_kbd) ? "true" : "false");
            } else {
                std::snprintf(
                    buf, sizeof(buf),
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\"}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev));
            }
            return std::string(buf);
        }

        case SlotKind::HookEvent: {
            const std::string cat = json_escape(slot.data.hook.cat);
            const std::string id = json_escape(slot.data.hook.id);
            const std::string res = json_escape(slot.data.hook.result);
            const std::string det = json_escape(slot.data.hook.detail);
            std::string out;
            out.reserve(160 + cat.size() + id.size() + res.size() + det.size());
            std::snprintf(
                buf, sizeof(buf),
                "{\"type\":\"hook\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"tid\":%u,\"cat\":\"",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                slot.tid);
            out += buf;
            out += cat;
            out += "\",\"id\":\"";
            out += id;
            out += "\",\"result\":\"";
            out += res;
            out += "\",\"detail\":\"";
            out += det;
            out += "\"}\n";
            return out;
        }

        default:
            return {};
    }
}

void init_with_config(const Config& cfg) {
    if (cfg.mask == 0) {
        shutdown(false);
        g_trace_mask.store(0, std::memory_order_relaxed);
        return;
    }

    auto& st = state();
    std::lock_guard<std::mutex> lock(st.lifecycle_mutex);
    if (st.initialized.load(std::memory_order_acquire)) return;

    st.mask = cfg.mask;
    st.default_dir = cfg.default_dir;
    st.freq = qpc_freq();
    st.qpc_start = qpc_now();
    st.utc_start = get_utc_iso_and_tz(st.tz_offset_min);
    st.ring_sec = cfg.ring_sec;
    st.ring_max_bytes = cfg.ring_max_bytes > 0 ? cfg.ring_max_bytes : (64u * 1024u * 1024u);
    st.stream_max_bytes = cfg.stream_max_bytes > 0 ? cfg.stream_max_bytes : kDefaultStreamMaxBytes;
    st.stream_bytes_written = 0;
    st.stream_stopped = false;
    st.dump_vk.store(cfg.dump_vk, std::memory_order_relaxed);
    st.cursor_filter.reset(cfg.move_threshold_px);
    st.sim_frame.store(0, std::memory_order_relaxed);
    st.present_frame.store(0, std::memory_order_relaxed);
    st.last_reported_dropped.store(0, std::memory_order_relaxed);
    st.stop_requested.store(false, std::memory_order_relaxed);
    st.dump_requested.store(false, std::memory_order_relaxed);
    st.crash_dumped.store(false, std::memory_order_relaxed);
    {
        SpinLockGuard ring_lock(st.ram_ring_lock);
        st.ram_ring.clear();
        st.ram_ring_bytes = 0;
    }
    {
        std::lock_guard<std::mutex> chat_lock(st.pending_chat_mutex);
        st.pending_chat.clear();
    }
    g_has_pending_chat.store(false, std::memory_order_release);

    st.out_path = cfg.out_path;
    if (st.ring_sec == 0 && st.out_path.empty()) {
        st.out_path = default_trace_path(st.default_dir, false);
    }

    const std::string crash_target = cfg.out_path.empty()
                                         ? default_crash_trace_path(st.default_dir)
                                         : (cfg.out_path + ".crash.ndjson");

    st.crash_path[0] = '\0';
#if defined(_WIN32)
    st.crash_path_w[0] = L'\0';
    bool crash_ok = false;
    if (!crash_target.empty() && crash_target.size() < sizeof(st.crash_path)) {
        const std::wstring cwp = utf8_to_wide(crash_target);
        if (!cwp.empty() && cwp.size() < std::size(st.crash_path_w)) {
            copy_cstr(st.crash_path, crash_target.c_str());
            std::wmemcpy(st.crash_path_w, cwp.data(), cwp.size());
            st.crash_path_w[cwp.size()] = L'\0';
            crash_ok = true;
        }
    }
    if (!crash_ok && !crash_target.empty()) {
        logger_logf("WARN", "[TRACE] Crash path exceeds buffer or invalid UTF-8; crash dump disabled");
    }
    st.has_crash_path.store(crash_ok, std::memory_order_release);
#else
    bool crash_ok = false;
    if (!crash_target.empty() && crash_target.size() < sizeof(st.crash_path)) {
        copy_cstr(st.crash_path, crash_target.c_str());
        crash_ok = true;
    } else if (!crash_target.empty()) {
        logger_logf("WARN", "[TRACE] Crash path exceeds %zu bytes; crash dump disabled",
                    sizeof(st.crash_path) - 1u);
    }
    st.has_crash_path.store(crash_ok, std::memory_order_release);
#endif

    st.build_meta_line();
    st.allocate_rings();

    if (st.ring_sec == 0) {
        if (!st.open_output_file(st.out_path) ||
            !st.write_raw(st.meta_line.data(), st.meta_line.size())) {
            (void)st.close_output_file();
            logger_logf("WARN", "[TRACE] Failed to open/write trace output '%s'", st.out_path.c_str());
            g_trace_mask.store(0, std::memory_order_relaxed);
            return;
        }
        st.stream_bytes_written = st.meta_line.size();
    }

#if defined(_WIN32)
    // Permanently pin our own DLL once Extreme Trace is active so FreeLibrary can never
    // unmap LocalExile.ClientHost.dll while writer_loop() runs or during shutdown(false).
    // Skip pinning when statically linked into the main EXE (e.g. nativemods_shim_tests.exe).
    HMODULE self_mod = nullptr;
    const BOOL got_mod = GetModuleHandleExW(
        GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
        reinterpret_cast<LPCWSTR>(&writer_thread_entry),
        &self_mod);
    if (!got_mod || self_mod == nullptr) {
        if (st.ring_sec == 0) {
            (void)st.close_output_file();
        }
        logger_logf("WARN", "[TRACE] Failed to resolve self module (%lu); trace disabled",
                    static_cast<unsigned long>(GetLastError()));
        g_trace_mask.store(0, std::memory_order_relaxed);
        return;
    }
    if (self_mod != GetModuleHandleW(nullptr)) {
        HMODULE pinned_mod = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&writer_thread_entry),
                &pinned_mod)) {
            if (st.ring_sec == 0) {
                (void)st.close_output_file();
            }
            logger_logf("WARN", "[TRACE] Failed to pin module (%lu); trace disabled",
                        static_cast<unsigned long>(GetLastError()));
            g_trace_mask.store(0, std::memory_order_relaxed);
            return;
        }
    }
#endif

    // Spawn writer BEFORE publishing initialized/mask so no emitter can observe
    // initialized==true if std::thread construction throws. Fail closed without rethrowing.
    try {
#if defined(_WIN32)
        st.writer = std::thread(writer_thread_entry, &st);
#else
        st.writer = std::thread([&st]() { st.writer_loop(); });
#endif
    } catch (const std::exception& ex) {
        if (st.ring_sec == 0) {
            (void)st.close_output_file();
        }
        st.has_crash_path.store(false, std::memory_order_release);
        g_trace_mask.store(0, std::memory_order_relaxed);
        logger_logf("WARN", "[TRACE] Failed to start writer thread (%s); trace disabled", ex.what());
        return;
    } catch (...) {
        if (st.ring_sec == 0) {
            (void)st.close_output_file();
        }
        st.has_crash_path.store(false, std::memory_order_release);
        g_trace_mask.store(0, std::memory_order_relaxed);
        logger_logf("WARN", "[TRACE] Failed to start writer thread (unknown error); trace disabled");
        return;
    }

    st.initialized.store(true, std::memory_order_seq_cst);
    g_trace_initialized.store(true, std::memory_order_release);
    g_trace_mask.store(cfg.mask, std::memory_order_release);

    logger_logf("INFO",
                "[TRACE] Enabled mask=0x%X mode=%s out='%s' move_px=%d ring_sec=%u dump_vk=0x%X",
                cfg.mask,
                cfg.ring_sec > 0 ? "ring" : "file",
                st.out_path.c_str(),
                cfg.move_threshold_px,
                cfg.ring_sec,
                cfg.dump_vk);
}

Config parse_env_config(const char* spec, const char* out_path, const char* move_px,
                        const char* ring_sec, const char* dump_vk_str,
                        const std::string& default_dir_utf8,
                        const char* max_mb_str) {
    Config cfg{};
    cfg.mask = parse_channels(spec);
    cfg.default_dir = default_dir_utf8;
    if (out_path && out_path[0] != '\0') {
        cfg.out_path = out_path;
    }

    long parsed_move = 0;
    if (parse_strict_long(move_px, 0, 1024, parsed_move)) {
        cfg.move_threshold_px = static_cast<int32_t>(parsed_move);
    }

    long parsed_ring = 0;
    if (parse_strict_long(ring_sec, 1, 3600, parsed_ring)) {
        cfg.ring_sec = static_cast<uint32_t>(parsed_ring);
    }

    unsigned long parsed_vk = 0;
    if (dump_vk_str && dump_vk_str[0] != '\0') {
        const bool is_hex = (dump_vk_str[0] == '0' &&
                             (dump_vk_str[1] == 'x' || dump_vk_str[1] == 'X'));
        if (parse_strict_ulong(dump_vk_str, is_hex ? 16 : 10, 0, 0xFFul, parsed_vk)) {
            cfg.dump_vk = static_cast<uint32_t>(parsed_vk);
        }
    }

    long parsed_max_mb = 0;
    if (parse_strict_long(max_mb_str, 1, 16384, parsed_max_mb)) {
        cfg.stream_max_bytes = static_cast<uint64_t>(parsed_max_mb) * 1024ULL * 1024ULL;
    }
    return cfg;
}

void init(const std::string& default_dir_utf8) {
    const std::string spec = env_str("LECE_TRACE");
    if (parse_channels(spec.c_str()) == 0) return;

    const std::string out_path = env_str("LECE_TRACE_OUT");
    const std::string move_px = env_str("LECE_TRACE_MOVE_PX");
    const std::string ring_sec = env_str("LECE_TRACE_RING_SEC");
    const std::string dump_vk_str = env_str("LECE_TRACE_DUMP_VK");
    const std::string max_mb_str = env_str("LECE_TRACE_MAX_MB");

    const Config cfg = parse_env_config(
        spec.c_str(), out_path.c_str(), move_px.c_str(),
        ring_sec.c_str(), dump_vk_str.c_str(), default_dir_utf8,
        max_mb_str.c_str());
    init_with_config(cfg);
}

void detach_for_process_exit() noexcept {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return;
    auto& st = state();
    g_trace_mask.store(0, std::memory_order_release);
    st.initialized.store(false, std::memory_order_seq_cst);
    g_trace_initialized.store(false, std::memory_order_release);
    st.stop_requested.store(true, std::memory_order_release);
}

void shutdown(bool in_loader_lock) {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return;

    auto& st = state();
    if (in_loader_lock) {
        // Under Windows LdrpLoaderLock (DllMain DLL_PROCESS_DETACH), joining st.writer
        // deadlocks on LdrShutdownThread. Once active, GET_MODULE_HANDLE_EX_FLAG_PIN
        // keeps LocalExile.ClientHost.dll mapped for process lifetime so FreeLibrary
        // cannot reach here; signal stop and detach defensively.
        g_trace_mask.store(0, std::memory_order_release);
        st.initialized.store(false, std::memory_order_seq_cst);
        g_trace_initialized.store(false, std::memory_order_release);
        st.stop_requested.store(true, std::memory_order_release);
        if (st.lifecycle_mutex.try_lock()) {
            if (st.writer.joinable()) {
                st.writer.detach();
            }
            st.lifecycle_mutex.unlock();
        }
        return;
    }

    std::lock_guard<std::mutex> lock(st.lifecycle_mutex);
    if (!st.initialized.load(std::memory_order_acquire)) return;

    // Clear visibility flags FIRST with seq_cst Dekker handshake against EmitterGuard
    // so no emitter can observe initialized==true while we observe active_emitters==0.
    g_trace_mask.store(0, std::memory_order_release);
    st.initialized.store(false, std::memory_order_seq_cst);
    g_trace_initialized.store(false, std::memory_order_release);

    while (st.active_emitters.load(std::memory_order_seq_cst) != 0u) {
        std::this_thread::yield();
    }

    st.stop_requested.store(true, std::memory_order_release);
    if (st.writer.joinable()) {
        st.writer.join();
    }
}

void request_dump() noexcept {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return;
    auto& st = state();
    if (!st.initialized.load(std::memory_order_acquire)) return;
    st.dump_requested.store(true, std::memory_order_release);
}

bool take_pending_chat(std::string& out) {
    if (!g_has_pending_chat.load(std::memory_order_acquire)) {
        return false;
    }
    auto& st = state();
    std::lock_guard<std::mutex> lock(st.pending_chat_mutex);
    if (!g_has_pending_chat.load(std::memory_order_relaxed) || st.pending_chat.empty()) {
        g_has_pending_chat.store(false, std::memory_order_release);
        return false;
    }
    out = std::move(st.pending_chat);
    st.pending_chat.clear();
    g_has_pending_chat.store(false, std::memory_order_release);
    return true;
}

bool is_fatal_exception_code(uint32_t code) noexcept {
    // Filter out harmless / handled C++, CLR, thread-naming, debug print, guard-page,
    // and breakpoint codes, and require NTSTATUS Error severity (top 2 bits == 0b11).
    if ((code & 0xC0000000u) != 0xC0000000u) {
        return false;
    }
    switch (code) {
        case 0xE06D7363u: // MSVC C++ exception
        case 0xE0434352u: // CoreCLR managed exception
        case 0xE0434F4Du: // Legacy CLR exception
            return false;
        default:
            return true;
    }
}

namespace {

size_t json_escape_buf(const char* src, char* dst, size_t dst_cap) noexcept {
    if (!dst || dst_cap == 0) return 0;
    if (!src) {
        dst[0] = '\0';
        return 0;
    }
    size_t pos = 0;
    const unsigned char* p = reinterpret_cast<const unsigned char*>(src);
    while (*p != '\0') {
        const unsigned char c = *p;
        if (c < 0x80u) {
            const char* esc = nullptr;
            switch (c) {
                case '\"': esc = "\\\""; break;
                case '\\': esc = "\\\\"; break;
                case '\b': esc = "\\b"; break;
                case '\f': esc = "\\f"; break;
                case '\n': esc = "\\n"; break;
                case '\r': esc = "\\r"; break;
                case '\t': esc = "\\t"; break;
                default: break;
            }
            if (esc) {
                if (pos + 2 >= dst_cap) break;
                dst[pos++] = esc[0];
                dst[pos++] = esc[1];
            } else if (c < 0x20u) {
                if (pos + 6 >= dst_cap) break;
                static constexpr char kHex[] = "0123456789abcdef";
                dst[pos++] = '\\';
                dst[pos++] = 'u';
                dst[pos++] = '0';
                dst[pos++] = '0';
                dst[pos++] = kHex[(c >> 4) & 0xFu];
                dst[pos++] = kHex[c & 0xFu];
            } else {
                if (pos + 1 >= dst_cap) break;
                dst[pos++] = static_cast<char>(c);
            }
            ++p;
        } else {
            const size_t seq = utf8_valid_seq_len(p);
            if (seq > 0u) {
                if (pos + seq >= dst_cap) break;
                for (size_t i = 0; i < seq; ++i) {
                    dst[pos++] = static_cast<char>(p[i]);
                }
                p += seq;
            } else {
                if (pos + 6 >= dst_cap) break;
                std::memcpy(dst + pos, "\\ufffd", 6);
                pos += 6;
                ++p;
            }
        }
    }
    dst[pos] = '\0';
    return pos;
}

size_t format_slot_ndjson_buf(const TraceSlot& slot, uint64_t qpc_start, uint64_t freq,
                              char* buf, size_t buf_cap) noexcept {
    if (!buf || buf_cap == 0) return 0;
    const FixedMillis3 t_ms = to_fixed_millis3(qpc_delta_ms(slot.qpc, qpc_start, freq));
    int n = 0;
    switch (slot.kind) {
        case SlotKind::SimFrame: {
            const FixedMillis3 dt_ms = to_fixed_millis3(slot.data.frame.dt_ms);
            n = std::snprintf(
                buf, buf_cap,
                "{\"type\":\"frame\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"src\":\"sim\",\"dt_ms\":%s%lld.%03lld,\"hitch\":%s,\"dropped\":%llu}\n",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                dt_ms.sign, dt_ms.whole, dt_ms.frac,
                slot.data.frame.hitch ? "true" : "false",
                static_cast<unsigned long long>(total_dropped()));
            break;
        }
        case SlotKind::PresentFrame: {
            const FixedMillis3 dt_ms = to_fixed_millis3(slot.data.frame.dt_ms);
            n = std::snprintf(
                buf, buf_cap,
                "{\"type\":\"frame\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"src\":\"present\",\"api\":\"%s\",\"dt_ms\":%s%lld.%03lld,\"hitch\":%s,\"dropped\":%llu}\n",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                slot.data.frame.api == 1 ? "dx12" : (slot.data.frame.api == 2 ? "vulkan" : "unknown"),
                dt_ms.sign, dt_ms.whole, dt_ms.frac,
                slot.data.frame.hitch ? "true" : "false",
                static_cast<unsigned long long>(total_dropped()));
            break;
        }
        case SlotKind::Input: {
            const auto ev = static_cast<InputEv>(slot.data.input.ev);
            const bool repeat = (slot.data.input.flags & 0x01u) != 0u;
            const bool overlay_active = (slot.data.input.flags & 0x02u) != 0u;
            const bool want_mouse = (slot.data.input.flags & 0x04u) != 0u;
            const bool want_kbd = (slot.data.input.flags & 0x08u) != 0u;
            if (ev == InputEv::MouseMove) {
                n = std::snprintf(
                    buf, buf_cap,
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"x\":%d,\"y\":%d,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.x, slot.data.input.y,
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::MouseDown || ev == InputEv::MouseUp) {
                n = std::snprintf(
                    buf, buf_cap,
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"x\":%d,\"y\":%d,\"btn\":\"%s\",\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.x, slot.data.input.y,
                    mouse_btn_name(slot.data.input.vk_or_btn),
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::MouseWheel || ev == InputEv::MouseHWheel) {
                n = std::snprintf(
                    buf, buf_cap,
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"delta\":%d,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.delta,
                    (overlay_active && want_mouse) ? "true" : "false");
            } else if (ev == InputEv::KeyDown || ev == InputEv::KeyUp) {
                n = std::snprintf(
                    buf, buf_cap,
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\",\"vk\":%u,\"scan\":%u,\"rep\":%s,\"overlay_want\":%s}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev),
                    slot.data.input.vk_or_btn, slot.data.input.scan,
                    repeat ? "true" : "false",
                    (overlay_active && want_kbd) ? "true" : "false");
            } else {
                n = std::snprintf(
                    buf, buf_cap,
                    "{\"type\":\"input\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                    "\"tid\":%u,\"ev\":\"%s\"}\n",
                    static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                    static_cast<unsigned long long>(slot.sim_frame),
                    static_cast<unsigned long long>(slot.present_frame),
                    slot.tid, input_ev_name(slot.data.input.ev));
            }
            break;
        }
        case SlotKind::HookEvent: {
            // Static buffers sized for 6x worst-case \u00xx/\ufffd expansion;
            // keeps crash-path stack usage minimal (guarded by one-shot crash_dumped).
            static char cat[24 * 6];
            static char id[48 * 6];
            static char res[24 * 6];
            static char det[96 * 6];
            json_escape_buf(slot.data.hook.cat, cat, sizeof(cat));
            json_escape_buf(slot.data.hook.id, id, sizeof(id));
            json_escape_buf(slot.data.hook.result, res, sizeof(res));
            json_escape_buf(slot.data.hook.detail, det, sizeof(det));
            n = std::snprintf(
                buf, buf_cap,
                "{\"type\":\"hook\",\"qpc\":%llu,\"t_ms\":%s%lld.%03lld,\"sf\":%llu,\"pf\":%llu,"
                "\"tid\":%u,\"cat\":\"%s\",\"id\":\"%s\",\"result\":\"%s\",\"detail\":\"%s\"}\n",
                static_cast<unsigned long long>(slot.qpc), t_ms.sign, t_ms.whole, t_ms.frac,
                static_cast<unsigned long long>(slot.sim_frame),
                static_cast<unsigned long long>(slot.present_frame),
                slot.tid, cat, id, res, det);
            break;
        }
        default:
            return 0;
    }
    if (n <= 0) return 0;
    return static_cast<size_t>(std::min(n, static_cast<int>(buf_cap - 1)));
}

bool write_crash_bytes(
#if defined(_WIN32)
    HANDLE h,
#else
    int fd,
#endif
    const char* data, size_t len) noexcept {
    if (!data || len == 0) return true;
#if defined(_WIN32)
    size_t off = 0;
    while (off < len) {
        const DWORD chunk = static_cast<DWORD>(
            std::min(len - off, static_cast<size_t>(0x40000000u)));
        DWORD written = 0;
        if (!WriteFile(h, data + off, chunk, &written, nullptr) || written == 0) {
            return false;
        }
        off += static_cast<size_t>(written);
    }
    return true;
#else
    size_t off = 0;
    while (off < len) {
        const ssize_t w = ::write(fd, data + off, len - off);
        if (w < 0) {
            if (errno == EINTR) continue;
            return false;
        }
        if (w == 0) return false;
        off += static_cast<size_t>(w);
    }
    return true;
#endif
}

size_t format_stack_overflow_crash_record(uintptr_t addr, char* out, size_t cap) noexcept {
    // Minimal stack-free hex formatter (avoids snprintf on an exhausted stack).
    static constexpr char kPrefix[] = "{\"type\":\"crash\",\"code\":\"0xC00000FD\",\"addr\":\"0x";
    static constexpr char kSuffix[] = "\"}\n";
    static constexpr char kHex[] = "0123456789ABCDEF";
    constexpr size_t kPreLen = sizeof(kPrefix) - 1u;
    constexpr size_t kSufLen = sizeof(kSuffix) - 1u;
    if (!out || cap < kPreLen + 16u + kSufLen + 1u) return 0;
    std::memcpy(out, kPrefix, kPreLen);
    size_t pos = kPreLen;
    uint64_t v = static_cast<uint64_t>(addr);
    if (v == 0) {
        out[pos++] = '0';
    } else {
        int shift = 60;
        while (shift > 0 && ((v >> shift) & 0xFu) == 0) {
            shift -= 4;
        }
        for (; shift >= 0; shift -= 4) {
            out[pos++] = kHex[(v >> shift) & 0xFu];
        }
    }
    std::memcpy(out + pos, kSuffix, kSufLen);
    pos += kSufLen;
    out[pos] = '\0';
    return pos;
}

} // namespace

void emergency_dump_on_crash(uint32_t exception_code, uintptr_t exception_addr) noexcept {
    // Fast zero-allocation guard: if tracing was never enabled, do not touch state().
    if (!g_trace_initialized.load(std::memory_order_acquire)) {
        return;
    }
    auto& st = state();
    // Run at most once per process to prevent re-entrant crash loops.
    if (st.crash_dumped.exchange(true, std::memory_order_acq_rel)) {
        return;
    }
    if (!st.initialized.load(std::memory_order_acquire)) {
        return;
    }
    if (!st.has_crash_path.load(std::memory_order_acquire)) {
        return;
    }

    // Stop hot-path recording and signal writer thread to exit.
    // Never touch writer-owned file_handle/file_ptr here; write a fresh crash file instead.
    g_trace_mask.store(0, std::memory_order_release);
    st.stop_requested.store(true, std::memory_order_release);

#if defined(_WIN32)
    HANDLE h = open_file_no_reparse_w(st.crash_path_w);
    if (h == INVALID_HANDLE_VALUE) {
        return;
    }
#else
    const int h = open_file_no_follow(st.crash_path);
    if (h < 0) {
        return;
    }
#endif

    // 1. Pre-built immutable meta line.
    (void)write_crash_bytes(h, st.meta_line.data(), st.meta_line.size());

    // On EXCEPTION_STACK_OVERFLOW (0xC00000FD), avoid snprintf and ring draining on an
    // exhausted stack: write only the pre-built meta line and a minimal crash marker.
    constexpr uint32_t kExceptionStackOverflow = 0xC00000FDu;
    if (exception_code == kExceptionStackOverflow) {
        static char s_overflow_rec[96];
        const size_t n = format_stack_overflow_crash_record(
            exception_addr, s_overflow_rec, sizeof(s_overflow_rec));
        if (n > 0) {
            (void)write_crash_bytes(h, s_overflow_rec, n);
        }
#if defined(_WIN32)
        FlushFileBuffers(h);
        CloseHandle(h);
#else
        ::close(h);
#endif
        return;
    }

    // Acquire drain_lock before ram_ring_lock so lock order is strictly
    // drain_lock -> ram_ring_lock and no in-flight drain_once() batch is dropped.
    {
        TrySpinLockGuard drain_guard(st.drain_lock, 1024u);

        // 2. Buffered ShadowPlay RAM ring lines (owner-tracked spinlock; safe on self-reentry).
        if (st.ram_ring_lock.try_lock_crash_safe()) {
            for (const auto& entry : st.ram_ring) {
                (void)write_crash_bytes(h, entry.line.data(), entry.line.size());
            }
            st.ram_ring_lock.unlock();
        }

        // 3. Pending SPSC + MPSC ring slots (static formatting buffer keeps stack small).
        if (drain_guard.owns_lock()) {
            static char s_crash_line_buf[2048];
            for (size_t i = 0; i < static_cast<size_t>(Producer::Count); ++i) {
                if (!st.rings[i]) continue;
                TraceSlot slot{};
                while (st.rings[i]->try_pop(slot)) {
                    const size_t n = format_slot_ndjson_buf(
                        slot, st.qpc_start, st.freq, s_crash_line_buf, sizeof(s_crash_line_buf));
                    if (n > 0) {
                        (void)write_crash_bytes(h, s_crash_line_buf, n);
                    }
                }
            }
            if (st.event_ring) {
                TraceSlot slot{};
                while (st.event_ring->try_pop(slot)) {
                    const size_t n = format_slot_ndjson_buf(
                        slot, st.qpc_start, st.freq, s_crash_line_buf, sizeof(s_crash_line_buf));
                    if (n > 0) {
                        (void)write_crash_bytes(h, s_crash_line_buf, n);
                    }
                }
            }
        }
    }

    // 4. Final crash marker record.
    static char s_crash_rec[192];
    const int cn = std::snprintf(
        s_crash_rec, sizeof(s_crash_rec),
        "{\"type\":\"crash\",\"code\":\"0x%08X\",\"addr\":\"0x%llX\"}\n",
        static_cast<unsigned>(exception_code),
        static_cast<unsigned long long>(exception_addr));
    if (cn > 0) {
        (void)write_crash_bytes(
            h, s_crash_rec,
            static_cast<size_t>(std::min(cn, static_cast<int>(sizeof(s_crash_rec) - 1))));
    }

#if defined(_WIN32)
    FlushFileBuffers(h);
    CloseHandle(h);
#else
    ::close(h);
#endif
}

uint32_t dump_vk() noexcept {
    if (!g_trace_initialized.load(std::memory_order_relaxed)) return 0u;
    return state().dump_vk.load(std::memory_order_relaxed);
}

std::string output_path() {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return {};
    auto& st = state();
    std::lock_guard<std::mutex> lock(st.lifecycle_mutex);
    return st.out_path;
}

uint64_t total_dropped() noexcept {
    if (!g_rings_allocated.load(std::memory_order_acquire)) return 0u;
    auto& st = state();
    uint64_t total = 0;
    for (size_t i = 0; i < static_cast<size_t>(Producer::Count); ++i) {
        if (st.rings[i]) total += st.rings[i]->dropped();
    }
    if (st.event_ring) total += st.event_ring->dropped();
    return total;
}

uint64_t current_present_frame() noexcept {
    if (!g_trace_initialized.load(std::memory_order_relaxed)) return 0u;
    return state().present_frame.load(std::memory_order_relaxed);
}

void record_sim_frame(uint64_t sim_frame, double dt_ms) noexcept {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return;
    auto& st = state();
    EmitterGuard guard(st);
    if (!st.initialized.load(std::memory_order_seq_cst)) return;
    st.sim_frame.store(sim_frame, std::memory_order_relaxed);
    if (!enabled(kChFrame)) return;

    const double safe_dt_ms = sanitize_finite(dt_ms);
    const bool hitch = (safe_dt_ms * 1000.0) >= static_cast<double>(kHitchThresholdUs);
    const bool heartbeat = (sim_frame % kHeartbeatInterval) == 0 || sim_frame == 1;
    const uint64_t cur_dropped = total_dropped();
    const uint64_t prev_dropped = st.last_reported_dropped.load(std::memory_order_relaxed);
    const bool new_drops = cur_dropped > prev_dropped;
    if (!hitch && !heartbeat && !new_drops) return;
    if (new_drops) {
        st.last_reported_dropped.store(cur_dropped, std::memory_order_relaxed);
    }

    TraceSlot slot{};
    slot.qpc = qpc_now();
    slot.sim_frame = sim_frame;
    slot.present_frame = st.present_frame.load(std::memory_order_relaxed);
    slot.tid = current_tid();
    slot.channel = static_cast<uint16_t>(kChFrame);
    slot.kind = SlotKind::SimFrame;
    slot.data.frame.dt_ms = safe_dt_ms;
    slot.data.frame.hitch = hitch ? 1 : 0;
    slot.data.frame.api = 0;
    push_slot(Producer::SimHooks, slot);
}

void record_present_frame(uint8_t api) noexcept {
    if (!g_trace_initialized.load(std::memory_order_acquire)) return;
    auto& st = state();
    EmitterGuard guard(st);
    if (!st.initialized.load(std::memory_order_seq_cst)) return;
    const uint64_t pf = st.present_frame.fetch_add(1, std::memory_order_relaxed) + 1;
    if (!enabled(kChFrame)) return;

    static thread_local uint64_t s_last_present_qpc = 0;
    const uint64_t now = qpc_now();
    double dt_ms = 0.0;
    if (s_last_present_qpc != 0 && st.freq > 0 && now >= s_last_present_qpc) {
        dt_ms = static_cast<double>(now - s_last_present_qpc) * 1000.0 /
                static_cast<double>(st.freq);
    }
    s_last_present_qpc = now;

    const bool hitch = (dt_ms * 1000.0) >= static_cast<double>(kHitchThresholdUs);
    const bool heartbeat = (pf % kHeartbeatInterval) == 0 || pf == 1;
    if (!hitch && !heartbeat) return;

    TraceSlot slot{};
    slot.qpc = now;
    slot.sim_frame = st.sim_frame.load(std::memory_order_relaxed);
    slot.present_frame = pf;
    slot.tid = current_tid();
    slot.channel = static_cast<uint16_t>(kChFrame);
    slot.kind = SlotKind::PresentFrame;
    slot.data.frame.dt_ms = dt_ms;
    slot.data.frame.hitch = hitch ? 1 : 0;
    slot.data.frame.api = api;
    push_slot(Producer::RenderPresent, slot);
}

void record_wndproc(uint32_t msg, uintptr_t wparam, intptr_t lparam,
                    bool overlay_active, bool want_mouse, bool want_kbd) noexcept {
    if (!enabled(kChInput)) return;
    auto& st = state();
    EmitterGuard guard(st);
    if (!st.initialized.load(std::memory_order_seq_cst)) return;

    // Win32 WM_* message constants (defined inline so Linux host tests can exercise this path).
    constexpr uint32_t kWmSetFocus       = 0x0007u;
    constexpr uint32_t kWmKillFocus      = 0x0008u;
    constexpr uint32_t kWmKeyDown        = 0x0100u;
    constexpr uint32_t kWmKeyUp          = 0x0101u;
    constexpr uint32_t kWmSysKeyDown     = 0x0104u;
    constexpr uint32_t kWmSysKeyUp       = 0x0105u;
    constexpr uint32_t kWmMouseMove      = 0x0200u;
    constexpr uint32_t kWmLButtonDown    = 0x0201u;
    constexpr uint32_t kWmLButtonUp      = 0x0202u;
    constexpr uint32_t kWmLButtonDblClk  = 0x0203u;
    constexpr uint32_t kWmRButtonDown    = 0x0204u;
    constexpr uint32_t kWmRButtonUp      = 0x0205u;
    constexpr uint32_t kWmRButtonDblClk  = 0x0206u;
    constexpr uint32_t kWmMButtonDown    = 0x0207u;
    constexpr uint32_t kWmMButtonUp      = 0x0208u;
    constexpr uint32_t kWmMButtonDblClk  = 0x0209u;
    constexpr uint32_t kWmMouseWheel     = 0x020Au;
    constexpr uint32_t kWmXButtonDown    = 0x020Bu;
    constexpr uint32_t kWmXButtonUp      = 0x020Cu;
    constexpr uint32_t kWmXButtonDblClk  = 0x020Du;
    constexpr uint32_t kWmMouseHWheel    = 0x020Eu;

    const uint8_t base_flags = static_cast<uint8_t>(
        (overlay_active ? 0x02u : 0u) |
        (want_mouse ? 0x04u : 0u) |
        (want_kbd ? 0x08u : 0u));

    auto make_base_slot = [&]() -> TraceSlot {
        TraceSlot s{};
        s.qpc = qpc_now();
        s.sim_frame = st.sim_frame.load(std::memory_order_relaxed);
        s.present_frame = st.present_frame.load(std::memory_order_relaxed);
        s.tid = current_tid();
        s.channel = static_cast<uint16_t>(kChInput);
        s.kind = SlotKind::Input;
        s.data.input.flags = base_flags;
        return s;
    };

    const int32_t lx = static_cast<int32_t>(static_cast<int16_t>(lparam & 0xFFFF));
    const int32_t ly = static_cast<int32_t>(static_cast<int16_t>((lparam >> 16) & 0xFFFF));

    switch (msg) {
        case kWmMouseMove: {
            if (!st.cursor_filter.on_move(lx, ly)) return;
            TraceSlot s = make_base_slot();
            s.data.input.ev = static_cast<uint8_t>(InputEv::MouseMove);
            s.data.input.x = lx;
            s.data.input.y = ly;
            push_slot(Producer::UiInput, s);
            return;
        }
        case kWmLButtonDown:
        case kWmLButtonDblClk:
        case kWmLButtonUp:
        case kWmRButtonDown:
        case kWmRButtonDblClk:
        case kWmRButtonUp:
        case kWmMButtonDown:
        case kWmMButtonDblClk:
        case kWmMButtonUp:
        case kWmXButtonDown:
        case kWmXButtonDblClk:
        case kWmXButtonUp: {
            int32_t fx = 0, fy = 0;
            if (st.cursor_filter.flush_before_button(lx, ly, fx, fy)) {
                TraceSlot mv = make_base_slot();
                mv.data.input.ev = static_cast<uint8_t>(InputEv::MouseMove);
                mv.data.input.x = fx;
                mv.data.input.y = fy;
                push_slot(Producer::UiInput, mv);
            }
            uint32_t btn = 0;
            bool is_down = true;
            if (msg == kWmRButtonDown || msg == kWmRButtonDblClk || msg == kWmRButtonUp) {
                btn = 1;
            } else if (msg == kWmMButtonDown || msg == kWmMButtonDblClk || msg == kWmMButtonUp) {
                btn = 2;
            } else if (msg == kWmXButtonDown || msg == kWmXButtonDblClk || msg == kWmXButtonUp) {
                btn = (((wparam >> 16) & 0xFFFFu) == 1u) ? 3u : 4u;
            }
            if (msg == kWmLButtonUp || msg == kWmRButtonUp ||
                msg == kWmMButtonUp || msg == kWmXButtonUp) {
                is_down = false;
            }
            TraceSlot s = make_base_slot();
            s.data.input.ev = static_cast<uint8_t>(is_down ? InputEv::MouseDown : InputEv::MouseUp);
            s.data.input.x = lx;
            s.data.input.y = ly;
            s.data.input.vk_or_btn = btn;
            push_slot(Producer::UiInput, s);
            return;
        }
        case kWmMouseWheel:
        case kWmMouseHWheel: {
            TraceSlot s = make_base_slot();
            s.data.input.ev = static_cast<uint8_t>(
                msg == kWmMouseWheel ? InputEv::MouseWheel : InputEv::MouseHWheel);
            s.data.input.delta = static_cast<int32_t>(
                static_cast<int16_t>((wparam >> 16) & 0xFFFFu));
            push_slot(Producer::UiInput, s);
            return;
        }
        case kWmKeyDown:
        case kWmSysKeyDown:
        case kWmKeyUp:
        case kWmSysKeyUp: {
            const uint32_t vk = static_cast<uint32_t>(wparam & 0xFFFFu);
            if (!is_non_sensitive_key_vk(vk)) return;
            const bool is_down = (msg == kWmKeyDown || msg == kWmSysKeyDown);
            const bool repeat = (static_cast<uint64_t>(lparam) & (1ULL << 30)) != 0;
            TraceSlot s = make_base_slot();
            s.data.input.ev = static_cast<uint8_t>(is_down ? InputEv::KeyDown : InputEv::KeyUp);
            s.data.input.vk_or_btn = vk;
            s.data.input.scan = static_cast<uint32_t>((static_cast<uint64_t>(lparam) >> 16) & 0x1FFu);
            if (repeat) s.data.input.flags |= 0x01u;
            push_slot(Producer::UiInput, s);
            return;
        }
        case kWmSetFocus:
        case kWmKillFocus: {
            TraceSlot s = make_base_slot();
            s.data.input.ev = static_cast<uint8_t>(
                msg == kWmSetFocus ? InputEv::FocusGained : InputEv::FocusLost);
            push_slot(Producer::UiInput, s);
            return;
        }
        default:
            // WM_CHAR / WM_DEADCHAR / WM_SYSCHAR / WM_UNICHAR / WM_IME_CHAR are never recorded.
            return;
    }
}

void record_event(uint32_t ch_bit, const char* cat, const char* id,
                  const char* result, const char* detail) noexcept {
    if (!enabled(ch_bit)) return;
    auto& st = state();
    EmitterGuard guard(st);
    if (!st.initialized.load(std::memory_order_seq_cst)) return;
    TraceSlot slot{};
    slot.qpc = qpc_now();
    slot.sim_frame = st.sim_frame.load(std::memory_order_relaxed);
    slot.present_frame = st.present_frame.load(std::memory_order_relaxed);
    slot.tid = current_tid();
    slot.channel = static_cast<uint16_t>(ch_bit);
    slot.kind = SlotKind::HookEvent;
    copy_cstr(slot.data.hook.cat, cat);
    copy_cstr(slot.data.hook.id, id);
    copy_cstr(slot.data.hook.result, result);
    copy_cstr(slot.data.hook.detail, detail);
    push_event_slot(slot);
}

} // namespace nativemods::trace
