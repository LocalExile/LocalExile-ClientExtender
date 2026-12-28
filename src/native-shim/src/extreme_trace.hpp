#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>

namespace nativemods::trace {

// Channel bitmask parsed once from LECE_TRACE (e.g. "input,frame,hooks" or "all").
constexpr uint32_t kChInput = 1u << 0;
constexpr uint32_t kChFrame = 1u << 1;
constexpr uint32_t kChHooks = 1u << 2;
constexpr uint32_t kChUi    = 1u << 3;
constexpr uint32_t kChNet   = 1u << 4;
constexpr uint32_t kChAll   = kChInput | kChFrame | kChHooks | kChUi | kChNet;

// Default ShadowPlay dump hotkey: VK_F9 (0x78).
// Verified unused in PoE default production_Config.ini (take_screenshot=F10/121)
// and LECE defaults (toggle_vk=VK_INSERT/0x2D, snapshot_vk=VK_HOME/0x24).
constexpr uint32_t kDefaultDumpVk = 0x78u; // VK_F9

// Per-producer wait-free SPSC ring identifiers.
enum class Producer : uint8_t {
    UiInput       = 0,
    RenderPresent = 1,
    SimHooks      = 2,
    Count         = 3,
};

enum class SlotKind : uint16_t {
    None         = 0,
    SimFrame     = 1,
    PresentFrame = 2,
    Input        = 3,
    HookEvent    = 4,
    Mark         = 5,
};

enum class InputEv : uint8_t {
    MouseMove   = 0,
    MouseDown   = 1,
    MouseUp     = 2,
    MouseWheel  = 3,
    MouseHWheel = 4,
    KeyDown     = 5,
    KeyUp       = 6,
    FocusLost   = 8,
    FocusGained = 9,
};

struct TraceSlot {
    uint64_t qpc = 0;
    uint64_t sim_frame = 0;
    uint64_t present_frame = 0;
    uint32_t tid = 0;
    uint16_t channel = 0;
    SlotKind kind = SlotKind::None;

    union {
        struct {
            double dt_ms;
            uint8_t hitch;
            uint8_t api; // 0=sim, 1=dx12, 2=vulkan
        } frame;
        struct {
            int32_t x;
            int32_t y;
            int32_t delta;
            uint32_t vk_or_btn;
            uint32_t scan;
            uint8_t ev;    // InputEv
            uint8_t flags; // bit0=repeat, bit1=overlay_active, bit2=want_mouse, bit3=want_kbd
        } input;
        struct {
            char cat[24];
            char id[48];
            char result[24];
            char detail[96];
        } hook;
    } data{};
};

// Fixed-capacity wait-free SPSC ring (power-of-two capacity).
// Used by production writer (3 rings) and directly unit-tested in shim_tests.cpp.
template <typename T, size_t Capacity>
class SpscRing {
    static_assert((Capacity & (Capacity - 1)) == 0 && Capacity >= 2,
                  "Capacity must be a power of 2 >= 2");

public:
    bool try_push(const T& item) noexcept {
        const size_t head = head_.load(std::memory_order_relaxed);
        const size_t next = (head + 1u) & kMask;
        if (next == tail_.load(std::memory_order_acquire)) {
            dropped_.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        buf_[head] = item;
        head_.store(next, std::memory_order_release);
        return true;
    }

    bool try_pop(T& out) noexcept {
        const size_t tail = tail_.load(std::memory_order_relaxed);
        if (tail == head_.load(std::memory_order_acquire)) {
            return false;
        }
        out = buf_[tail];
        tail_.store((tail + 1u) & kMask, std::memory_order_release);
        return true;
    }

    bool empty() const noexcept {
        return tail_.load(std::memory_order_acquire) == head_.load(std::memory_order_acquire);
    }

    uint64_t dropped() const noexcept {
        return dropped_.load(std::memory_order_relaxed);
    }

    void reset() noexcept {
        head_.store(0, std::memory_order_relaxed);
        tail_.store(0, std::memory_order_relaxed);
        dropped_.store(0, std::memory_order_relaxed);
    }

private:
    static constexpr size_t kMask = Capacity - 1u;
    alignas(64) std::atomic<size_t> head_{0};
    alignas(64) std::atomic<size_t> tail_{0};
    alignas(64) std::atomic<uint64_t> dropped_{0};
    alignas(64) T buf_[Capacity]{};
};

// Fixed-capacity lock-free bounded MPSC ring (Vyukov per-slot sequence protocol).
// Allows arbitrary hook threads to enqueue concurrently while one writer drains.
template <typename T, size_t Capacity>
class MpscRing {
    static_assert((Capacity & (Capacity - 1)) == 0 && Capacity >= 2,
                  "Capacity must be a power of 2 >= 2");

public:
    MpscRing() noexcept { reset(); }

    bool try_push(const T& item) noexcept {
        size_t pos = enqueue_pos_.load(std::memory_order_relaxed);
        for (;;) {
            Cell& cell = cells_[pos & kMask];
            const size_t seq = cell.seq.load(std::memory_order_acquire);
            const intptr_t diff = static_cast<intptr_t>(seq) - static_cast<intptr_t>(pos);
            if (diff == 0) {
                if (enqueue_pos_.compare_exchange_weak(
                        pos, pos + 1u, std::memory_order_relaxed)) {
                    cell.data = item;
                    cell.seq.store(pos + 1u, std::memory_order_release);
                    return true;
                }
            } else if (diff < 0) {
                dropped_.fetch_add(1, std::memory_order_relaxed);
                return false;
            } else {
                pos = enqueue_pos_.load(std::memory_order_relaxed);
            }
        }
    }

    bool try_pop(T& out) noexcept {
        const size_t pos = dequeue_pos_.load(std::memory_order_relaxed);
        Cell& cell = cells_[pos & kMask];
        const size_t seq = cell.seq.load(std::memory_order_acquire);
        const intptr_t diff = static_cast<intptr_t>(seq) - static_cast<intptr_t>(pos + 1u);
        if (diff != 0) {
            return false;
        }
        out = cell.data;
        cell.seq.store(pos + Capacity, std::memory_order_release);
        dequeue_pos_.store(pos + 1u, std::memory_order_relaxed);
        return true;
    }

    uint64_t dropped() const noexcept {
        return dropped_.load(std::memory_order_relaxed);
    }

    void reset() noexcept {
        enqueue_pos_.store(0, std::memory_order_relaxed);
        dequeue_pos_.store(0, std::memory_order_relaxed);
        dropped_.store(0, std::memory_order_relaxed);
        for (size_t i = 0; i < Capacity; ++i) {
            cells_[i].seq.store(i, std::memory_order_relaxed);
        }
    }

private:
    struct alignas(64) Cell {
        std::atomic<size_t> seq{0};
        T data{};
    };
    static constexpr size_t kMask = Capacity - 1u;
    alignas(64) std::atomic<size_t> enqueue_pos_{0};
    alignas(64) std::atomic<size_t> dequeue_pos_{0};
    alignas(64) std::atomic<uint64_t> dropped_{0};
    alignas(64) Cell cells_[Capacity]{};
};

// Cursor delta filter state (UI thread only, lock-free, zero allocation).
struct CursorDeltaFilter {
    int32_t threshold_px = 8;
    bool has_last_raw = false;
    bool has_last_emitted = false;
    int32_t last_raw_x = 0;
    int32_t last_raw_y = 0;
    int32_t last_emitted_x = 0;
    int32_t last_emitted_y = 0;

    // Returns true if a mouse_move at (x, y) should be emitted.
    bool on_move(int32_t x, int32_t y) noexcept;

    // Called immediately before a click/button event.
    // If the cursor moved since the last emitted position, writes the pending position and returns true.
    bool flush_before_button(int32_t click_x, int32_t click_y,
                             int32_t& out_x, int32_t& out_y) noexcept;

    void reset(int32_t threshold = 8) noexcept;
};

// Fast-path global mask (0 when LECE_TRACE is unset).
extern std::atomic<uint32_t> g_trace_mask;

// Fast-path flag indicating a trace status chat message is queued for the UI thread.
extern std::atomic<bool> g_has_pending_chat;

inline bool enabled(uint32_t ch_bit) noexcept {
    return (g_trace_mask.load(std::memory_order_relaxed) & ch_bit) != 0u;
}

inline bool has_pending_chat() noexcept {
    return g_has_pending_chat.load(std::memory_order_relaxed);
}

// Drain a pending trace status chat message (returns true once per queued message).
// Thread-safe; meant to be polled from the UI thread (WndProc).
bool take_pending_chat(std::string& out);

// Config for programmatic init (used by unit tests and env-driven init).
struct Config {
    uint32_t mask = 0;
    std::string out_path;
    std::string default_dir;
    int32_t move_threshold_px = 8;
    uint32_t ring_sec = 0; // >0 enables ShadowPlay RAM ring mode
    size_t ring_max_bytes = 64u * 1024u * 1024u;
    uint64_t stream_max_bytes = 256ULL * 1024ULL * 1024ULL;
    uint32_t dump_vk = kDefaultDumpVk;
};

// Parse LECE_TRACE channel string (e.g. "input,frame,hooks", "all", "").
uint32_t parse_channels(const char* spec) noexcept;

// Parse env strings strictly (rejects trailing garbage, negatives, and out-of-range values).
Config parse_env_config(const char* spec, const char* out_path, const char* move_px,
                        const char* ring_sec, const char* dump_vk,
                        const std::string& default_dir_utf8,
                        const char* max_mb = nullptr);

// Privacy filter: returns true only for non-sensitive hotkey/navigation/modifier VKs.
// Printable text keys, digits, space, backspace, numpad, OEM punctuation, and WM_CHAR are excluded.
bool is_non_sensitive_key_vk(uint32_t vk) noexcept;

// Initialize from environment variables (LECE_TRACE, LECE_TRACE_OUT, LECE_TRACE_MOVE_PX,
// LECE_TRACE_RING_SEC, LECE_TRACE_DUMP_VK). Safe to call once outside DllMain loader lock.
// default_dir_utf8 is used to place lece-trace-<pid>.ndjson next to nativemods-shim.log.
void init(const std::string& default_dir_utf8);

// Explicit init for tests.
void init_with_config(const Config& cfg);

// Drain remaining slots, flush buffer to disk (or ring), and stop writer thread.
// Pass in_loader_lock=true when invoked from DllMain(DLL_PROCESS_DETACH) to avoid joining
// under LdrpLoaderLock.
void shutdown(bool in_loader_lock = false);

// Non-blocking detach path for DllMain(DLL_PROCESS_DETACH) process termination.
void detach_for_process_exit() noexcept;

// Request a ShadowPlay ring-buffer dump (non-blocking flag picked up by writer thread).
void request_dump() noexcept;

// Synchronous crash-safe auto-dump for fatal/unhandled crashes.
// At most once per process, lock-safe (try-lock only), zero heap allocation.
// Writes meta line, any drained RAM ring lines + pending SPSC slots, and a final
// {"type":"crash","code":"0x...","addr":"0x..."} record to <out_path>.crash.ndjson
// or <trace_dir>/lece_trace_crash_<pid>.ndjson.
void emergency_dump_on_crash(uint32_t exception_code, uintptr_t exception_addr) noexcept;

// Returns true if the given Windows SEH/exception code should trigger a crash dump
// (filters out harmless/handled C++, CLR, thread-naming, debug print, and breakpoint codes).
bool is_fatal_exception_code(uint32_t code) noexcept;

// Returns configured dump hotkey VK (0 if disabled or trace uninitialized).
uint32_t dump_vk() noexcept;

// Returns configured trace output path (empty if uninitialized or ring mode without fixed path).
std::string output_path();

// Returns total dropped events across all producer rings.
uint64_t total_dropped() noexcept;

// Returns current monotonic present_frame counter.
uint64_t current_present_frame() noexcept;

// Returns monotonic QPC ticks and frequency.
uint64_t qpc_now() noexcept;
uint64_t qpc_freq() noexcept;

// Hot-path emitters (wait-free, zero allocation, zero mutex, zero disk I/O).
void record_sim_frame(uint64_t sim_frame, double dt_ms) noexcept;
void record_present_frame(uint8_t api /* 1=dx12, 2=vulkan */) noexcept;
void record_wndproc(uint32_t msg, uintptr_t wparam, intptr_t lparam,
                    bool overlay_active, bool want_mouse, bool want_kbd) noexcept;
void record_event(uint32_t ch_bit, const char* cat, const char* id,
                  const char* result, const char* detail) noexcept;

// Pure helpers exposed for unit testing.
std::string json_escape(const char* s);
std::string format_slot_ndjson(const TraceSlot& slot, uint64_t qpc_start, uint64_t freq);

// Generic trace event macro — zero cost when channel is disabled.
#define LECE_TRACE_EVENT(cat, id, result, detail)                               \
    do {                                                                        \
        if (::nativemods::trace::enabled(::nativemods::trace::kChHooks)) {      \
            ::nativemods::trace::record_event(                                  \
                ::nativemods::trace::kChHooks, (cat), (id), (result), (detail));\
        }                                                                       \
    } while (0)

} // namespace nativemods::trace
