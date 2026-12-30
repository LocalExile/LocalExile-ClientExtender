#include "live_engine_hooks.hpp"

#include "address_table.hpp"
#include "action_services.hpp"
#include "exception_wall.hpp"
#include "fast_label_layout.hpp"
#include "game_allocator.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "overlay_and_channels.hpp"
#include "phase6_services.hpp"
#include "shim_logger.hpp"
#include "ui_mount_guard.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include "readable_cache.hpp"
#include <cstring>
#include <cwchar>
#include <limits>
#include <memory>
#include <mutex>
#include <new>
#include <optional>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

namespace {

#if defined(_WIN32)
nm_hook_handle_t g_shader_diag_hook_handle = NM_HOOK_INVALID;
void arm_shader_diag_hook(
    nm_build_id_t build_id,
    uint64_t image_base,
    HookEngine& hooks);
nm_hook_handle_t g_loading_screen_hook_handle = NM_HOOK_INVALID;
void arm_loading_screen_hook(
    nm_build_id_t build_id,
    uint64_t image_base,
    HookEngine& hooks);
#endif
bool reset_shader_diag_hook() noexcept;
bool reset_loading_screen_hook() noexcept;

// Encodes UTF-8 string into PoE 3.29 C->S 0x0015 chat wire format (spikes/agent.js#L234-L239).
std::vector<uint8_t> encode_poe_chat_wire(const char* text_utf8) {
    std::vector<uint32_t> codepoints;
    size_t encoded_size = 0;
    if (text_utf8) {
        const auto* p = reinterpret_cast<const uint8_t*>(text_utf8);
        while (*p != 0 && codepoints.size() < UINT16_MAX) {
            uint32_t cp = 0;
            if ((*p & 0x80u) == 0) {
                cp = *p++;
            } else if ((*p & 0xE0u) == 0xC0u && p[1] != 0) {
                cp = ((p[0] & 0x1Fu) << 6) | (p[1] & 0x3Fu);
                p += 2;
            } else if ((*p & 0xF0u) == 0xE0u && p[1] != 0 && p[2] != 0) {
                cp = ((p[0] & 0x0Fu) << 12) | ((p[1] & 0x3Fu) << 6) | (p[2] & 0x3Fu);
                p += 3;
            } else if ((*p & 0xF8u) == 0xF0u && p[1] != 0 && p[2] != 0 && p[3] != 0) {
                cp = ((p[0] & 0x07u) << 18) | ((p[1] & 0x3Fu) << 12) | ((p[2] & 0x3Fu) << 6) | (p[3] & 0x3Fu);
                p += 4;
            } else {
                cp = *p++;
            }
            codepoints.push_back(cp);
            encoded_size += cp < 0x80u ? 1 : 3;
        }
    }

    const auto char_count = static_cast<uint16_t>(codepoints.size());
    std::vector<uint8_t> out(4 + encoded_size + 1);
    out[0] = 0x00u;
    out[1] = 0x15u;
    out[2] = static_cast<uint8_t>(char_count >> 8);
    out[3] = static_cast<uint8_t>(char_count);
    size_t pos = 4;
    for (const uint32_t cp : codepoints) {
        if (cp < 0x80u) {
            out[pos++] = static_cast<uint8_t>(cp);
        } else {
            out[pos++] = 0x80u;
            out[pos++] = static_cast<uint8_t>(cp);
            out[pos++] = static_cast<uint8_t>(cp >> 8);
        }
    }
    out[pos] = 0x00u;
    return out;
}

// Encodes C->S 0x02CA ruleset packet matching Game.exe 0x141fa7c10 + CompactIntWriter 0x14089f790.
std::vector<uint8_t> encode_poe_ruleset_wire(uint32_t ruleset_id, const uint8_t* payload, uint32_t length) {
    // Two opcode bytes, a ruleset id and a one-, two- or three-byte compact length.
    const size_t header_size = length <= 0x7Fu ? 4 : length <= 0x3FFFu ? 5 : 6;
    const size_t payload_size = payload ? length : 0;
    std::vector<uint8_t> out(header_size + payload_size);
    out[0] = 0x02u;
    out[1] = 0xCAu;
    out[2] = static_cast<uint8_t>(ruleset_id);
    if (header_size == 5) {
        out[3] = static_cast<uint8_t>(0x80u | (length >> 8));
    } else if (header_size == 6) {
        out[3] = static_cast<uint8_t>(0xC0u | ((length >> 16) & 0x1Fu));
        out[4] = static_cast<uint8_t>(length >> 8);
    }
    out[header_size - 1] = static_cast<uint8_t>(length);
    if (payload_size != 0) {
        std::memcpy(out.data() + header_size, payload, payload_size);
    }
    return out;
}

std::vector<uint8_t> encode_poe_raw_wire(uint16_t opcode, const uint8_t* payload, uint32_t length) {
    const size_t payload_size = payload ? length : 0;
    std::vector<uint8_t> out(2 + payload_size);
    out[0] = static_cast<uint8_t>(opcode >> 8);
    out[1] = static_cast<uint8_t>(opcode);
    if (payload_size != 0) {
        std::memcpy(out.data() + 2, payload, payload_size);
    }
    return out;
}

std::atomic<bool>       g_startup_overlays_ready{true};
std::mutex              g_startup_overlays_mutex;
std::condition_variable g_startup_overlays_cv;

const uint8_t* checked_ptr_add(const void* base, size_t offset, size_t width) noexcept {
    if (!base || width == 0) return nullptr;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(base);
    constexpr uintptr_t kMaxAddr = std::numeric_limits<uintptr_t>::max();
    if (offset > kMaxAddr - addr) return nullptr;
    const uintptr_t field = addr + offset;
    if (width > kMaxAddr - field) return nullptr;
    return reinterpret_cast<const uint8_t*>(field);
}

#if defined(_WIN32)

struct WStringView {
    const wchar_t* ptr;
    uint64_t       len;
};

struct MsvcWString {
    union {
        wchar_t  buf[8];
        wchar_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};
static_assert(sizeof(MsvcWString) == 32, "MSVC std::wstring must be 32 bytes");

// Verified exact layout of FileSystem::ReadWholeFile / ReadVariant5 output struct (0x140e568f4..0x140e56a79).
struct FsReadResult {
    uint8_t  ok;
    uint8_t  pad[7];
    uint8_t* begin;
    uint8_t* end;
    uint8_t* cap;
    // Empty MSVC std::string SSO (32 bytes)
    char     err_buf[16];
    uint64_t err_len;
    uint64_t err_cap;
};
static_assert(sizeof(FsReadResult) == 0x40, "FsReadResult must be 0x40 bytes");

using HashToWStringViewFn = WStringView*(NM_CALL*)(const uint64_t* path_hash, WStringView* out_view);
using FsExistsFn          = uint8_t(NM_CALL*)(void* fs, const WStringView* path);
using FsSizeFn            = uint64_t(NM_CALL*)(void* fs, const uint64_t* path_hash);
using FsReadRangeFn       = uint64_t(NM_CALL*)(void* fs, const uint64_t* path_hash, uint64_t offset, uint64_t count, void* dst_buf);
using FsReadWholeFn       = FsReadResult*(NM_CALL*)(void* fs, FsReadResult* out, const uint64_t* path_hash);
using UiControlLoadFn     = void(NM_CALL*)(void* control, const void* wstring_path);
using ChatListenerFn      = void(NM_CALL*)(void* panel, void* message);
using RulesetS2cFilterFn  = uint8_t(NM_CALL*)(void* client, void** msg_ptr_ptr);
using MessagePumpFn       = uint8_t(NM_CALL*)(void* pump, void* stream);
using RegisterGroupFn     = void(NM_CALL*)(void* pump, void* handler_group);
using TbTextChangedFn     = void(NM_CALL*)(void* textbox);
using TbKeyDownFn         = void(NM_CALL*)(void* textbox, void* input_event);

// Active global pointers shared by Win64 detours (set on install, cleared on reset).
std::atomic<OverlayAndChannels*> g_live_overlay{nullptr};
std::atomic<GameAllocator*>      g_live_alloc{nullptr};
std::atomic<HashToWStringViewFn> g_hash_to_wv{nullptr};
HookOriginal<FsExistsFn>         g_orig_fs_exists;
HookOriginal<FsSizeFn>           g_orig_fs_size;
HookOriginal<FsReadRangeFn>      g_orig_fs_read_range;
HookOriginal<FsReadWholeFn>      g_orig_fs_read_whole;
HookOriginal<FsReadWholeFn>      g_orig_fs_read_v5;
HookOriginal<UiControlLoadFn>    g_orig_ui_control_load;
HookOriginal<ChatListenerFn>     g_orig_chat_listener;
HookOriginal<RulesetS2cFilterFn> g_orig_ruleset_s2c;
HookOriginal<MessagePumpFn>      g_orig_message_pump;
std::atomic<RegisterGroupFn>     g_register_handler_group{nullptr};
HookOriginal<TbTextChangedFn>    g_orig_tb_text_changed;
HookOriginal<TbKeyDownFn>        g_orig_tb_key_down;
std::atomic<void*>               g_last_registered_pump{nullptr};
std::mutex                       g_pumps_mutex;
std::unordered_set<void*>        g_registered_pumps;
std::atomic<void*>               g_captured_ui_root{nullptr};
std::atomic<bool>                g_trace_files{false};
// LECE_OVERLAY_STATS=1: periodic totals of overlay hits/misses and time spent serving (measures a big loose overlay).
std::atomic<bool>                g_overlay_stats{false};
std::atomic<uint64_t>            g_stat_hits{0};
std::atomic<uint64_t>            g_stat_bytes{0};
std::atomic<uint64_t>            g_stat_misses{0};
std::atomic<uint64_t>            g_stat_serve_us{0};
std::atomic<uint64_t>            g_stat_logged_misses{0};
std::atomic<uint64_t>            g_cached_app_global_addr{0};
std::atomic<nm_build_id_t>       g_live_build_id{NM_BUILD_UNKNOWN};

size_t resolve_offset_or(nm_build_id_t build_id, std::string_view name, size_t fallback) noexcept {
    if (build_id != NM_BUILD_UNKNOWN && build_id != NM_BUILD_SYNTHETIC) {
        if (const EmbeddedOffset* off = find_offset(build_id, name)) {
            return off->offset;
        }
    }
    return fallback;
}

uint64_t resolve_vtable_addr(nm_build_id_t build_id, uint64_t image_base, std::string_view sym_name) noexcept {
    if (build_id == NM_BUILD_UNKNOWN || build_id == NM_BUILD_SYNTHETIC || image_base == 0) {
        return 0ull;
    }
    const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
    if (!sym || sym->rva == 0) {
        return 0ull;
    }
    return image_base + sym->rva;
}

constexpr size_t                 kFsMissCacheSize = 16384u;
std::atomic<uint64_t>            g_fs_miss_cache[kFsMissCacheSize];

std::mutex                       g_hit_log_mutex;
std::unordered_set<std::string>  g_logged_overlay_hits;

inline uint64_t fs_miss_tag(uint64_t path_hash, uint64_t generation) noexcept {
    uint64_t x = path_hash ^ (generation * 0x9E3779B97F4A7C15ULL);
    x ^= x >> 30;
    x *= 0xBF58476D1CE4E5B9ULL;
    x ^= x >> 27;
    x *= 0x94D049BB133111EBULL;
    x ^= x >> 31;
    return (x == 0) ? 1ULL : x;
}

inline size_t fs_miss_slot(uint64_t path_hash) noexcept {
    const uint64_t mixed = (path_hash ^ (path_hash >> 33)) * 0xFF51AFD7ED558CCDULL;
    return static_cast<size_t>(mixed & (kFsMissCacheSize - 1u));
}

thread_local bool                t_in_fs_hook = false;

struct ScopedFsReentrancyGuard {
    bool entered = false;
    ScopedFsReentrancyGuard() {
        if (!t_in_fs_hook) {
            t_in_fs_hook = true;
            entered = true;
        }
    }
    ~ScopedFsReentrancyGuard() {
        if (entered) {
            t_in_fs_hook = false;
        }
    }
};

bool is_ptr_readable(const void* p, size_t len) {
    if (!p || len == 0) return false;
    const uintptr_t start = reinterpret_cast<uintptr_t>(p);
    if (len > std::numeric_limits<uintptr_t>::max() - start) return false;
    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(p, &mbi, sizeof(mbi)) == 0) return false;
    if (mbi.State != MEM_COMMIT) return false;
    const DWORD prot = mbi.Protect & 0xFFu;
    if (prot == PAGE_NOACCESS || (mbi.Protect & PAGE_GUARD) != 0) return false;
    const uintptr_t end = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
    return (start + len) <= end;
}

nm_status_t verify_control_vtable_guarded(void* control, uint64_t expected_vt) {
    if (!control) return NM_ERR_INVALID_ARG;
    if (expected_vt == 0) return NM_OK;
    struct VtCtx { void* ctrl; uint64_t expected_vt; } ctx{control, expected_vt};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<VtCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, sizeof(void*))) return -1;
        const uint64_t actual = reinterpret_cast<uint64_t>(*reinterpret_cast<void* const*>(c->ctrl));
        return (actual == c->expected_vt) ? 0 : -10;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -10) return NM_ERR_INVALID_ARG;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
}

bool is_textbox_control_vtable(nm_build_id_t build_id, uint64_t image_base, uint64_t actual_vt) {
    if (!actual_vt) return false;
    const uint64_t expected = resolve_vtable_addr(build_id, image_base, "ui.vtable_textbox");
    const uint64_t alt = resolve_vtable_addr(build_id, image_base, "ui.vtable_textbox_alt");
    if ((expected && actual_vt == expected) || (alt && actual_vt == alt)) return true;
    const auto* vt_bytes = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(actual_vt));
    if (ptr_readable_cached(vt_bytes, 7 * sizeof(void*))) {
        const EmbeddedSymbol* as_text = find_symbol(build_id, "ui.textbox_as_text_input");
        if (as_text && as_text->rva != 0) {
            uint64_t fn = 0;
            std::memcpy(&fn, vt_bytes + 6 * sizeof(void*), sizeof(fn));
            if (fn == image_base + as_text->rva) return true;
        }
    }
    return false;
}

bool is_textbox_control(nm_build_id_t build_id, uint64_t image_base, void* control) {
    if (!control || !ptr_readable_cached(control, sizeof(void*))) return false;
    uint64_t actual = 0;
    std::memcpy(&actual, control, sizeof(actual));
    return is_textbox_control_vtable(build_id, image_base, actual);
}

// A hookable TextBox vtable must have the stock TextBox slot layout (slot 17 SetWidth, slot 18 SetHeight) so we
// never install a detour into an unrelated table when an alternate/derived vtable shares only the get/set layout.
bool is_hookable_textbox_vtable(nm_build_id_t build_id, uint64_t image_base, uint64_t vt_addr) {
    if (!vt_addr || !image_base) return false;
    const EmbeddedSymbol* sw = find_symbol(build_id, "ui.control_set_width");
    const EmbeddedSymbol* sh = find_symbol(build_id, "ui.control_set_height");
    if (!sw || !sh || sw->rva == 0 || sh->rva == 0) return false;
    const auto* vt_bytes = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(vt_addr));
    if (!ptr_readable_cached(vt_bytes, 130 * sizeof(void*))) return false;
    uint64_t slot17 = 0;
    uint64_t slot18 = 0;
    std::memcpy(&slot17, vt_bytes + 17 * sizeof(void*), sizeof(slot17));
    std::memcpy(&slot18, vt_bytes + 18 * sizeof(void*), sizeof(slot18));
    return slot17 == image_base + sw->rva && slot18 == image_base + sh->rva;
}

std::string wview_to_utf8(const wchar_t* ptr, size_t len, size_t max_len = 65536) {
    if (!ptr || len == 0 || len > max_len) return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
}

std::wstring utf8_to_wide_hooks(const char* s) {
    if (!s || s[0] == '\0') return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s, -1, nullptr, 0);
    if (n <= 1) return {};
    std::wstring w(static_cast<size_t>(n - 1), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s, -1, w.data(), n);
    return w;
}

std::string read_msvc_wstring_utf8(const void* addr) {
    if (!is_ptr_readable(addr, sizeof(MsvcWString))) return {};
    const auto* ws = static_cast<const MsvcWString*>(addr);
    if (ws->size == 0 || ws->size > 65536) return {};
    const wchar_t* chars = (ws->cap >= 8) ? ws->ptr : ws->buf;
    if (!chars || !is_ptr_readable(chars, static_cast<size_t>(ws->size) * sizeof(wchar_t))) return {};
    return wview_to_utf8(chars, static_cast<size_t>(ws->size));
}

bool resolve_hash_to_utf8(const uint64_t* path_hash, std::string& out_path) {
    out_path.clear();
    auto fn = g_hash_to_wv.load(std::memory_order_acquire);
    if (!fn || !path_hash) return false;
    WStringView wv{nullptr, 0};
    WStringView* res = fn(path_hash, &wv);
    if (!res || !res->ptr || res->len == 0 || res->len > 4096) return false;
    out_path = wview_to_utf8(res->ptr, static_cast<size_t>(res->len));
    return !out_path.empty();
}

void log_overlay_hit_once(const char* hook_name, const std::string& path, size_t byte_count) {
    if (!g_trace_files.load(std::memory_order_relaxed)) return;
    std::string key = std::string(hook_name) + ":" + OverlayAndChannels::normalize_virtual_path(path.c_str());
    bool should_log = false;
    {
        std::lock_guard<std::mutex> lock(g_hit_log_mutex);
        if (g_logged_overlay_hits.size() < 4096 && g_logged_overlay_hits.insert(key).second) {
            should_log = true;
        }
    }
    if (should_log) {
        if (std::strcmp(hook_name, "exists") == 0) {
            logger_logf("INFO", "[OVERLAY] Found '%s' via exists", path.c_str());
            return;
        }
        if (std::strcmp(hook_name, "size") == 0) {
            logger_logf("INFO", "[OVERLAY] Size '%s' (%zu bytes)", path.c_str(), byte_count);
            return;
        }
        logger_logf("INFO", "[OVERLAY] Served '%s' (%zu bytes via %s)", path.c_str(), byte_count, hook_name);
    }
}

void log_overlay_read(const char* hook_name, const std::string& path, size_t byte_count) {
    if (!byte_count) return;
    log_overlay_hit_once(hook_name, path, byte_count);
    if (g_overlay_stats.load(std::memory_order_relaxed)) {
        g_stat_bytes.fetch_add(byte_count, std::memory_order_relaxed);
        if (g_stat_hits.fetch_add(1, std::memory_order_relaxed) % 2000 == 1999) {
            logger_logf("INFO", "[OVERLAY-STATS] hits=%llu MB=%llu misses=%llu serve_ms=%llu",
                        static_cast<unsigned long long>(g_stat_hits.load()),
                        static_cast<unsigned long long>(g_stat_bytes.load() >> 20),
                        static_cast<unsigned long long>(g_stat_misses.load()),
                        static_cast<unsigned long long>(g_stat_serve_us.load() / 1000));
        }
    }
}

void count_overlay_miss() {
    if (g_overlay_stats.load(std::memory_order_relaxed)) {
        g_stat_misses.fetch_add(1, std::memory_order_relaxed);
    }
}

struct ServeTimer {
    using Clock = std::chrono::steady_clock;
    bool enabled = g_overlay_stats.load(std::memory_order_relaxed);
    const Clock::time_point start = enabled ? Clock::now() : Clock::time_point{};
    ~ServeTimer() { finish(); }
    void finish() {
        if (enabled) {
            enabled = false;
            g_stat_serve_us.fetch_add(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(
                                          std::chrono::steady_clock::now() - start).count()),
                                      std::memory_order_relaxed);
        }
    }
};

void maybe_trace_miss(const char* hook_name, const std::string& path) {
    if (!g_trace_files.load(std::memory_order_relaxed)) return;
    const std::string norm = OverlayAndChannels::normalize_virtual_path(path.c_str());
    if (norm.find("mods/") != std::string::npos || norm.find("maxwell") != std::string::npos ||
        norm.find("siphon") != std::string::npos || norm.find(".dat") != std::string::npos) {
        logger_logf("INFO", "[OVERLAY-TRACE] miss '%s' (%s)", norm.c_str(), hook_name);
    }
}

// Fast-path filter for path_hash-keyed FileSystem hooks.
// Returns true ONLY when the path is a candidate overlay (or an unfiltered C callback is registered),
// populating out_utf8. Filter misses skip the overlay registry mutex, callback dispatch
// and disk reads. Stats mode may resolve a sampled miss for logging.
bool resolve_hash_if_overlay_candidate(
    const char*         hook_name,
    const OverlayIndex* idx,
    const uint64_t*     path_hash,
    std::string&        out_utf8) {
    out_utf8.clear();
    if (!idx || idx->empty || !path_hash) {
        return false;
    }

    const bool tracing = g_trace_files.load(std::memory_order_relaxed);
    if (!idx->has_unfiltered_callbacks) {
        const uint64_t ph = *path_hash;
        const uint64_t tag = fs_miss_tag(ph, idx->generation);
        const size_t slot = fs_miss_slot(ph);
        if (!tracing && g_fs_miss_cache[slot].load(std::memory_order_relaxed) == tag) {
            count_overlay_miss();
            return false;
        }

        auto fn = g_hash_to_wv.load(std::memory_order_acquire);
        if (!fn) return false;
        WStringView wv{nullptr, 0};
        WStringView* res = fn(path_hash, &wv);
        if (!res || !res->ptr || res->len == 0 || res->len > 4096) {
            return false;
        }

        const uint64_t ci_h = OverlayAndChannels::hash_virtual_path_ci_wide(
            res->ptr, static_cast<size_t>(res->len));
        if (!idx->might_contain_ci_hash(ci_h)) {
            count_overlay_miss();
            if (g_overlay_stats.load(std::memory_order_relaxed) &&
                g_stat_logged_misses.load(std::memory_order_relaxed) < 300 &&
                g_stat_logged_misses.fetch_add(1, std::memory_order_relaxed) < 300) {
                const std::string utf8 = wview_to_utf8(res->ptr, static_cast<size_t>(res->len));
                logger_logf("INFO", "[OVERLAY-STATS] miss '%s' (%s)", utf8.c_str(), hook_name);
            }
            g_fs_miss_cache[slot].store(tag, std::memory_order_relaxed);
            if (tracing) {
                const std::string utf8 = wview_to_utf8(res->ptr, static_cast<size_t>(res->len));
                maybe_trace_miss(hook_name, utf8);
            }
            return false;
        }

        out_utf8 = wview_to_utf8(res->ptr, static_cast<size_t>(res->len));
        return !out_utf8.empty();
    }

    return resolve_hash_to_utf8(path_hash, out_utf8);
}

// --- Route A FileSystem Detours ---

uint8_t NM_CALL detour_fs_exists(void* fs, const WStringView* path) {
    ActiveWork work;
    auto orig = g_orig_fs_exists.load();
    auto* ov = work.admitted() ? g_live_overlay.load(std::memory_order_acquire) : nullptr;
    if (ov && path && path->ptr && path->len > 0 && path->len < 4096) {
        LiveEngineHooks::wait_for_startup_overlays();
        auto idx_guard = ov->acquire_index();
        const OverlayIndex* idx = idx_guard.get();
        if (idx && !idx->empty) {
            const bool tracing = g_trace_files.load(std::memory_order_relaxed);
            bool candidate = idx->has_unfiltered_callbacks;
            if (!candidate) {
                const uint64_t ci_h = OverlayAndChannels::hash_virtual_path_ci_wide(
                    path->ptr, static_cast<size_t>(path->len));
                candidate = idx->might_contain_ci_hash(ci_h);
            }
            if (candidate || tracing) {
                ScopedFsReentrancyGuard guard;
                if (guard.entered) {
                    const std::string utf8 = wview_to_utf8(path->ptr, static_cast<size_t>(path->len));
                    if (candidate && !utf8.empty()) {
                        if (ov->has_file_overlay(utf8.c_str(), nullptr) == NM_OK) {
                            log_overlay_hit_once("exists", utf8, 0);
                            return 1;
                        }
                    }
                    if (tracing) {
                        maybe_trace_miss("exists", utf8);
                    }
                }
            }
        }
    }
    return orig ? orig(fs, path) : 0;
}

uint64_t NM_CALL detour_fs_size(void* fs, const uint64_t* path_hash) {
    ActiveWork work;
    auto orig = g_orig_fs_size.load();
    auto* ov = work.admitted() ? g_live_overlay.load(std::memory_order_acquire) : nullptr;
    if (ov && path_hash) {
        LiveEngineHooks::wait_for_startup_overlays();
        auto idx_guard = ov->acquire_index();
        const OverlayIndex* idx = idx_guard.get();
        if (idx && !idx->empty) {
            ScopedFsReentrancyGuard guard;
            if (guard.entered) {
                std::string utf8;
                if (resolve_hash_if_overlay_candidate("size", idx, path_hash, utf8)) {
                    size_t sz = 0;
                    if (ov->has_file_overlay(utf8.c_str(), &sz) == NM_OK) {
                        log_overlay_hit_once("size", utf8, sz);
                        return static_cast<uint64_t>(sz);
                    }
                    maybe_trace_miss("size", utf8);
                }
            }
        }
    }
    return orig ? orig(fs, path_hash) : 0;
}

uint64_t NM_CALL detour_fs_read_range(
    void*           fs,
    const uint64_t* path_hash,
    uint64_t        offset,
    uint64_t        count,
    void*           dst_buf) {
    ActiveWork work;
    auto orig = g_orig_fs_read_range.load();
    auto* ov = work.admitted() ? g_live_overlay.load(std::memory_order_acquire) : nullptr;
    if (ov && path_hash) {
        LiveEngineHooks::wait_for_startup_overlays();
        auto idx_guard = ov->acquire_index();
        const OverlayIndex* idx = idx_guard.get();
        if (idx && !idx->empty) {
            ScopedFsReentrancyGuard guard;
            if (guard.entered) {
                std::string utf8;
                if (resolve_hash_if_overlay_candidate("read_range", idx, path_hash, utf8)) {
                    ServeTimer timer;
                    uint64_t copied = 0;
                    if (ov->read_disk_overlay_range(utf8.c_str(), offset, count, dst_buf, &copied)) {
                        timer.finish();
                        log_overlay_read("read_range", utf8, static_cast<size_t>(copied));
                        return copied;
                    }
                    // Report any bytes already written rather than mixing them with a fallback.
                    if (copied != 0) {
                        timer.finish();
                        log_overlay_read("read_range", utf8, static_cast<size_t>(copied));
                        return copied;
                    }
                    std::vector<uint8_t> bytes;
                    if (ov->resolve_file_overlay_owned(utf8.c_str(), bytes)) {
                        if (!dst_buf || count == 0 || offset >= bytes.size()) {
                            timer.finish();
                            log_overlay_read("read_range", utf8, 0);
                            return 0;
                        }
                        const uint64_t avail = static_cast<uint64_t>(bytes.size()) - offset;
                        const uint64_t to_copy = std::min<uint64_t>(count, avail);
                        std::memcpy(dst_buf, bytes.data() + offset, static_cast<size_t>(to_copy));
                        timer.finish();
                        log_overlay_read("read_range", utf8, static_cast<size_t>(to_copy));
                        return to_copy;
                    }
                    maybe_trace_miss("read_range", utf8);
                }
            }
        }
    }
    return orig ? orig(fs, path_hash, offset, count, dst_buf) : 0;
}

FsReadResult* serve_whole_file_common(
    const char*     hook_name,
    const HookOriginal<FsReadWholeFn>& original,
    void*           fs,
    FsReadResult*   out,
    const uint64_t* path_hash) {
    ActiveWork work;
    auto orig = original.load();
    auto* ov = work.admitted() ? g_live_overlay.load(std::memory_order_acquire) : nullptr;
    auto* alloc = g_live_alloc.load(std::memory_order_acquire);
    if (ov && alloc && out && path_hash) {
        LiveEngineHooks::wait_for_startup_overlays();
        auto idx_guard = ov->acquire_index();
        const OverlayIndex* idx = idx_guard.get();
        if (idx && !idx->empty) {
            ScopedFsReentrancyGuard guard;
            if (guard.entered) {
                std::string utf8;
                if (resolve_hash_if_overlay_candidate(hook_name, idx, path_hash, utf8)) {
                    ServeTimer timer;
                    std::vector<uint8_t> bytes;
                    if (ov->resolve_file_overlay_owned(utf8.c_str(), bytes)) {
                        void* game_buf = nullptr;
                        if (alloc->alloc(bytes.size(), 16, NM_DEFAULT_ALLOC_TAG, &game_buf) == NM_OK && game_buf) {
                            if (!bytes.empty()) {
                                std::memcpy(game_buf, bytes.data(), bytes.size());
                            }
                            std::memset(out, 0, sizeof(*out));
                            out->ok = 1;
                            out->begin = static_cast<uint8_t*>(game_buf);
                            out->end = out->begin + bytes.size();
                            out->cap = out->end;
                            out->err_len = 0;
                            out->err_cap = 15; // Valid empty MSVC std::string SSO
                            timer.finish();
                            log_overlay_read(hook_name, utf8, bytes.size());
                            return out;
                        }
                        logger_logf("ERROR", "[OVERLAY] GameAllocator::alloc(%zu) failed for '%s'", bytes.size(), utf8.c_str());
                    } else {
                        maybe_trace_miss(hook_name, utf8);
                    }
                }
            }
        }
    }
    return orig ? orig(fs, out, path_hash) : out;
}

FsReadResult* NM_CALL detour_fs_read_whole(void* fs, FsReadResult* out, const uint64_t* path_hash) {
    return serve_whole_file_common("read_whole", g_orig_fs_read_whole, fs, out, path_hash);
}

FsReadResult* NM_CALL detour_fs_read_v5(void* fs, FsReadResult* out, const uint64_t* path_hash) {
    return serve_whole_file_common("read_v5", g_orig_fs_read_v5, fs, out, path_hash);
}

// --- UI Control::Load Root Observer Detour ---

void NM_CALL detour_ui_control_load(void* control, const void* wstring_path) {
    ActiveWork work;
    auto orig = g_orig_ui_control_load.load();
    if (work.admitted() && control) {
        // Runs for every Control::Load (hundreds per area load): an uncached VirtualQuery per hop
        // cost 0.3-0.6 ms each, so walk with the cached check inside the exception wall instead.
        struct WalkCtx { void* cur; size_t parent_off; void* root; } ctx{control,
            resolve_offset_or(g_live_build_id.load(std::memory_order_acquire), "ui.control.parent", 0x1E0u), nullptr};
        auto walk = [](void* raw) -> int64_t {
            auto* c = static_cast<WalkCtx*>(raw);
            for (int hops = 0; hops < 64; ++hops) {
                const uint8_t* slot = static_cast<const uint8_t*>(c->cur) + c->parent_off;
                if (!ptr_readable_cached(slot, sizeof(void*))) return -1;
                void* parent = *reinterpret_cast<void* const*>(slot);
                if (!parent) {
                    c->root = c->cur;
                    return 0;
                }
                c->cur = parent;
            }
            return -2;
        };
        int64_t rc = 0;
        nm_exception_info_t ex{};
        if (invoke_guarded(walk, &ctx, &rc, &ex) == NM_OK && rc == 0 && ctx.root) {
            void* prev = g_captured_ui_root.exchange(ctx.root, std::memory_order_acq_rel);
            if (prev != ctx.root) {
                logger_logf("INFO", "[UI] Captured native UI root %p", ctx.root);
            }
        }
    }
    if (orig) {
        orig(control, wstring_path);
    }
}

// --- Chat S->C 0x17 Interceptor Detour ---

void NM_CALL detour_chat_panel_listener(void* panel, void* message) {
    ActiveWork work;
    auto orig = g_orig_chat_listener.load();
    auto* ov = work.admitted() ? g_live_overlay.load(std::memory_order_acquire) : nullptr;
    if (ov && message) {
        const nm_build_id_t bid = g_live_build_id.load(std::memory_order_acquire);
        const size_t sender_off = resolve_offset_or(bid, "network.chat_message.sender", 0x00u);
        const size_t text_off = resolve_offset_or(bid, "network.chat_message.text", 0x20u);
        const std::string text = read_msvc_wstring_utf8(static_cast<const uint8_t*>(message) + text_off);
        const bool is_nm = text.size() >= 5 && std::strncmp(text.c_str(), NM_CHAT_FALLBACK_PREFIX, 5) == 0;
        if (is_nm || ov->has_chat_handlers()) {
            const std::string sender = read_msvc_wstring_utf8(static_cast<const uint8_t*>(message) + sender_off);
            if (ov->dispatch_chat_rx(sender.c_str(), text.c_str()) != 0) {
                logger_logf("INFO", "[NET] Intercepted S->C chat message (len=%zu, nm_prefix=%d)", text.size(), is_nm ? 1 : 0);
                return;
            }
        }
    }
    if (orig) {
        orig(panel, message);
    }
}

// --- Network 0x02FC+ HandlerGroup & MessagePump Detour ---

void* NM_CALL nm_handler_group_dtor(void* self, uint64_t /*flags*/) { return self; }

uint8_t NM_CALL nm_handler_group_on_message(void* /*self*/, uint16_t opcode, void* stream) {
    ActiveWork work;
    if (!work.admitted() || opcode < NM_OPCODE_RESERVED_MIN) {
        return 0;
    }
    auto* ov = g_live_overlay.load(std::memory_order_acquire);
    if (!ov || !ov->has_opcode_handlers()) {
        return 0;
    }
    int32_t handled = 0;
    (void)ov->dispatch_opcode_rx(opcode, stream, nullptr, 0, &handled);
    return handled ? 1 : 0;
}

void* g_nm_handler_group_vtable[2] = {
    reinterpret_cast<void*>(&nm_handler_group_dtor),
    reinterpret_cast<void*>(&nm_handler_group_on_message),
};

struct NmMessageHandlerGroup {
    void** vtable;
} g_nm_handler_group{g_nm_handler_group_vtable};

void pin_self_module_for_live_hooks_once() noexcept {
    static std::once_flag once;
    std::call_once(once, []() {
        HMODULE pinned = nullptr;
        (void)GetModuleHandleExA(
            GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
            reinterpret_cast<LPCSTR>(&g_nm_handler_group),
            &pinned);
    });
}

uint8_t NM_CALL detour_network_message_pump(void* pump, void* stream) {
    ActiveWork work;
    auto orig = g_orig_message_pump.load();
    if (!work.admitted()) return orig ? orig(pump, stream) : 0;
    if (pump && g_last_registered_pump.load(std::memory_order_acquire) != pump) {
        auto reg_fn = g_register_handler_group.load(std::memory_order_acquire);
        if (reg_fn) {
            bool need_register = false;
            {
                std::lock_guard<std::mutex> lock(g_pumps_mutex);
                if (g_registered_pumps.insert(pump).second) {
                    need_register = true;
                }
            }
            if (need_register) {
                pin_self_module_for_live_hooks_once();
                reg_fn(pump, &g_nm_handler_group);
                logger_logf("INFO", "[NET] Registered 0x02FC+ HandlerGroup on MessagePump %p", pump);
            }
            g_last_registered_pump.store(pump, std::memory_order_release);
        }
    }

    const bool obs_raw = Phase6Services::has_packet_observers(NM_PKT_OBS_S2C_RAW);
    size_t rx_head0 = 0;
    size_t rx_avail0 = 0;
    const uint8_t* ring_begin0 = nullptr;
    const uint8_t* ring_end0 = nullptr;
    bool snap_ok = false;
    const nm_build_id_t bid = g_live_build_id.load(std::memory_order_acquire);
    size_t off_head = 0x268u;
    size_t off_avail = 0x270u;
    size_t off_ring_begin = 0x298u;
    size_t off_ring_end = 0x2A0u;
    size_t off_last_op = 0x1A0u;
    if (obs_raw && stream && ptr_readable_cached(stream, 0x2A8u)) {
        off_head       = resolve_offset_or(bid, "network.socket_stream.rx_head", 0x268u);
        off_avail      = resolve_offset_or(bid, "network.socket_stream.rx_avail", 0x270u);
        off_ring_begin = resolve_offset_or(bid, "network.socket_stream.rx_ring_begin", 0x298u);
        off_ring_end   = resolve_offset_or(bid, "network.socket_stream.rx_ring_end", 0x2A0u);
        off_last_op    = resolve_offset_or(bid, "network.socket_stream.last_rx_opcode", 0x1A0u);
        struct PreSnapCtx {
            const uint8_t*  sb;
            size_t          off_head, off_avail, off_ring_begin, off_ring_end;
            size_t*         rx_head0;
            size_t*         rx_avail0;
            const uint8_t** ring_begin0;
            const uint8_t** ring_end0;
        } pctx{static_cast<const uint8_t*>(stream), off_head, off_avail, off_ring_begin, off_ring_end,
               &rx_head0, &rx_avail0, &ring_begin0, &ring_end0};
        auto read_pre = [](void* raw) -> int64_t {
            auto* c = static_cast<PreSnapCtx*>(raw);
            std::memcpy(c->rx_head0, c->sb + c->off_head, sizeof(*c->rx_head0));
            std::memcpy(c->rx_avail0, c->sb + c->off_avail, sizeof(*c->rx_avail0));
            std::memcpy(c->ring_begin0, c->sb + c->off_ring_begin, sizeof(*c->ring_begin0));
            std::memcpy(c->ring_end0, c->sb + c->off_ring_end, sizeof(*c->ring_end0));
            return 0;
        };
        if (invoke_guarded(read_pre, &pctx, nullptr, nullptr) == NM_OK) {
            snap_ok = (ring_begin0 != nullptr && ring_end0 > ring_begin0);
        }
    }

    const uint8_t ret = orig ? orig(pump, stream) : 0u;

    if (ret != 0u && snap_ok && stream && ptr_readable_cached(stream, 0x2A8u)) {
        size_t rx_avail1 = 0;
        const uint8_t* ring_begin = nullptr;
        const uint8_t* ring_end = nullptr;
        uint32_t last_op = 0;
        struct PostSnapCtx {
            const uint8_t*  sb;
            size_t          off_avail, off_ring_begin, off_ring_end, off_last_op;
            size_t*         rx_avail1;
            const uint8_t** ring_begin;
            const uint8_t** ring_end;
            uint32_t*       last_op;
        } qctx{static_cast<const uint8_t*>(stream), off_avail, off_ring_begin, off_ring_end, off_last_op,
               &rx_avail1, &ring_begin, &ring_end, &last_op};
        auto read_post = [](void* raw) -> int64_t {
            auto* c = static_cast<PostSnapCtx*>(raw);
            std::memcpy(c->rx_avail1, c->sb + c->off_avail, sizeof(*c->rx_avail1));
            std::memcpy(c->ring_begin, c->sb + c->off_ring_begin, sizeof(*c->ring_begin));
            std::memcpy(c->ring_end, c->sb + c->off_ring_end, sizeof(*c->ring_end));
            std::memcpy(c->last_op, c->sb + c->off_last_op, sizeof(*c->last_op));
            return 0;
        };
        // Guard against stale readable cache or mid-message ring reallocation (AUD-N010).
        if (invoke_guarded(read_post, &qctx, nullptr, nullptr) == NM_OK &&
            rx_avail0 > rx_avail1 && ring_begin == ring_begin0 && ring_end == ring_end0) {
            const size_t wire_len = rx_avail0 - rx_avail1;
            const size_t ring_cap = static_cast<size_t>(ring_end - ring_begin);
            Phase6Services::notify_s2c_raw_ring_observed(
                ring_begin, ring_cap, rx_head0, wire_len, static_cast<uint16_t>(last_op & 0xFFFFu));
        }
    }
    return ret;
}

// --- Ruleset S->C 0x2c9 Filter Detour ---

uint8_t NM_CALL detour_ruleset_s2c_filter(void* client, void** msg_ptr_ptr) {
    ActiveWork work;
    auto orig = g_orig_ruleset_s2c.load();
    if (!work.admitted()) return orig ? orig(client, msg_ptr_ptr) : 0;
    auto* ov = g_live_overlay.load(std::memory_order_acquire);
    if (msg_ptr_ptr && ptr_readable_cached(msg_ptr_ptr, sizeof(void*))) {
        constexpr size_t kMaxRulesetPacketBytes = 64u * 1024u * 1024u;
        struct RulesetReadCtx {
            void**          msg_ptr_ptr;
            uint32_t        ruleset_id = 0;
            const uint8_t*  begin = nullptr;
            uint32_t        len = 0;
            bool            matched = false;
        } rctx{msg_ptr_ptr};
        auto read_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<RulesetReadCtx*>(raw);
            const auto* msg = static_cast<const uint8_t*>(*c->msg_ptr_ptr);
            if (!msg || !ptr_readable_cached(msg, 0x98)) return 0;
            const uint16_t opcode = *reinterpret_cast<const uint16_t*>(msg + 0x08);
            if (opcode != NM_OPCODE_RULESET_S2C) return 0;
            const uint32_t ruleset_id = *reinterpret_cast<const uint32_t*>(msg + 0x90);
            const auto* begin = *reinterpret_cast<const uint8_t* const*>(msg + 0x10);
            const auto* end   = *reinterpret_cast<const uint8_t* const*>(msg + 0x18);
            if (begin == nullptr || end == nullptr || end < begin) return 0;
            const size_t span = static_cast<size_t>(end - begin);
            if (span > kMaxRulesetPacketBytes) return 0;
            if (span > 0 && (!ptr_readable_cached(begin, 1) || !ptr_readable_cached(end - 1, 1))) {
                return 0;
            }
            c->ruleset_id = ruleset_id;
            c->begin = begin;
            c->len = static_cast<uint32_t>(span);
            c->matched = true;
            return 0;
        };
        if (invoke_guarded(read_fn, &rctx, nullptr, nullptr) == NM_OK && rctx.matched) {
            if (Phase6Services::has_packet_observers(NM_PKT_OBS_RULESET_S2C)) {
                Phase6Services::notify_s2c_ruleset_observed(rctx.ruleset_id, rctx.begin, rctx.len);
            }
            if (ov && ov->has_ruleset_handler(rctx.ruleset_id)) {
                logger_logf("INFO", "[NET] Dispatched S->C 0x2c9 ruleset=0x%02X (%u bytes)", rctx.ruleset_id, rctx.len);
                (void)ov->dispatch_ruleset_rx(rctx.ruleset_id, rctx.begin, rctx.len);
                return 1;
            }
        }
    }
    return orig ? orig(client, msg_ptr_ptr) : 0;
}

// --- Native UI Click Handler Vtable (matches spikes/agent.js#L110-L136) ---

struct UiClickHandlerRecord {
    uint64_t               token;
    void*                  control;
    nm_ui_event_callback_t cb;
    void*                  user_data;
    // Stable across resubscriptions, unlike the caller's unsubscribe token.
    const uint64_t         event_id = token;
};

struct UiWindowCacheKey {
    void*       parent;
    std::string path;
    bool operator==(const UiWindowCacheKey& o) const {
        return parent == o.parent && path == o.path;
    }
};
struct UiWindowCacheKeyHash {
    size_t operator()(const UiWindowCacheKey& k) const {
        const size_t h1 = std::hash<void*>{}(k.parent);
        const size_t h2 = std::hash<std::string>{}(k.path);
        return h1 ^ (h2 + 0x9e3779b97f4a7c15ull + (h1 << 6) + (h1 >> 2));
    }
};

std::mutex                                                      g_ui_handlers_mutex;
uint64_t                                                        g_ui_next_token = 1;
std::unordered_map<uint64_t, UiClickHandlerRecord>              g_ui_handlers;
std::unordered_map<uint64_t, UiClickHandlerRecord*>             g_ui_token_map;
std::unordered_map<void*, UiClickHandlerRecord*>                g_ui_button_slots;
std::unordered_map<void*, UiClickHandlerRecord*>                g_ui_checkbox_slots;
std::unordered_map<void*, UiClickHandlerRecord*>                g_ui_tb_changed_slots;
std::unordered_map<void*, UiClickHandlerRecord*>                g_ui_tb_submitted_slots;
nm_hook_handle_t                                                g_tb_changed_vt_hook = NM_HOOK_INVALID;
nm_hook_handle_t                                                g_tb_changed_vt_hook_alt = NM_HOOK_INVALID;
nm_hook_handle_t                                                g_tb_submitted_vt_hook = NM_HOOK_INVALID;
nm_hook_handle_t                                                g_tb_submitted_vt_hook_alt = NM_HOOK_INVALID;
std::mutex                                                      g_ui_windows_mutex;
void*                                                           g_ui_windows_root = nullptr;
struct UiLoadedWindow {
    void*        control = nullptr;
    std::wstring id;  // the control's id right after LECE loaded it; empty if it could not be read
};
std::unordered_map<UiWindowCacheKey, UiLoadedWindow, UiWindowCacheKeyHash> g_ui_loaded_windows;

// Called with g_ui_handlers_mutex held. References survive map rehashes.
// The native event list can outlive every record in this map, so it stores
// only a monotonic ID. Never reset g_ui_next_token during host replacement.
UiClickHandlerRecord* add_ui_handler_locked(void* control, nm_ui_event_callback_t cb, void* user_data) {
    const uint64_t id = g_ui_next_token++;
    return &g_ui_handlers.emplace(id, UiClickHandlerRecord{id, control, cb, user_data}).first->second;
}

std::atomic_ref<uint64_t> ui_event_id(void* entry) {
    return std::atomic_ref<uint64_t>(*reinterpret_cast<uint64_t*>(static_cast<uint8_t*>(entry) + 8));
}

void NM_CALL detour_tb_text_changed(void* textbox) {
    ActiveWork work;
    auto orig = g_orig_tb_text_changed.load();
    if (orig) {
        orig(textbox);
    }
    if (!work.admitted() || !textbox) return;
    nm_ui_event_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = g_ui_tb_changed_slots.find(textbox);
        if (it != g_ui_tb_changed_slots.end() && it->second != nullptr) {
            cb = it->second->cb;
            ud = it->second->user_data;
        }
    }
    if (cb) {
        struct Ctx { void* ctrl; nm_ui_event_callback_t cb; void* ud; } ctx{textbox, cb, ud};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->ctrl, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
}

void NM_CALL detour_tb_key_down(void* textbox, void* input_event) {
    ActiveWork work;
    auto orig = g_orig_tb_key_down.load();
    if (orig) {
        orig(textbox, input_event);
    }
    if (!work.admitted() || !textbox || !input_event || !is_ptr_readable(input_event, 8)) return;
    const auto* ev_bytes = static_cast<const uint8_t*>(input_event);
    const uint8_t event_kind = ev_bytes[0];
    uint32_t vk = 0;
    std::memcpy(&vk, ev_bytes + 4, sizeof(vk));
    if (event_kind != 0 || vk != 0x0Du) { // VK_RETURN key down
        return;
    }

    nm_ui_event_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = g_ui_tb_submitted_slots.find(textbox);
        if (it != g_ui_tb_submitted_slots.end() && it->second != nullptr) {
            cb = it->second->cb;
            ud = it->second->user_data;
        }
    }
    if (cb) {
        struct Ctx { void* ctrl; nm_ui_event_callback_t cb; void* ud; } ctx{textbox, cb, ud};
        auto fn = [](void* raw) -> int64_t {
            auto* c = static_cast<Ctx*>(raw);
            c->cb(c->ctrl, c->ud);
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(fn, &ctx, nullptr, &ex);
    }
}

void invalidate_control_cache_and_handlers(void* control) {
    if (!control) return;
    {
        std::lock_guard<std::mutex> lock(g_ui_windows_mutex);
        for (auto it = g_ui_loaded_windows.begin(); it != g_ui_loaded_windows.end();) {
            if (it->second.control == control || it->first.parent == control) {
                it = g_ui_loaded_windows.erase(it);
            } else {
                ++it;
            }
        }
    }
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto clear_slot = [&](std::unordered_map<void*, UiClickHandlerRecord*>& m) {
            auto it = m.find(control);
            if (it != m.end()) {
                if (it->second) {
                    it->second->cb = nullptr;
                    it->second->user_data = nullptr;
                }
                m.erase(it);
            }
        };
        clear_slot(g_ui_button_slots);
        clear_slot(g_ui_checkbox_slots);
        clear_slot(g_ui_tb_changed_slots);
        clear_slot(g_ui_tb_submitted_slots);
    }
}

void* NM_CALL ui_event_destroy(void* self, uint64_t /*flags*/) { return self; }
uint64_t NM_CALL ui_event_size(void* /*self*/) { return 0x10ull; }
uint64_t NM_CALL ui_event_kind(void* /*self*/) { return 2ull; }
void NM_CALL ui_event_invoke(void* entry_slot) {
    ActiveWork work;
    if (!work.admitted() || !entry_slot) return;
    const auto id = ui_event_id(entry_slot).load(std::memory_order_acquire);

    struct InvokeCtx {
        void*                  control;
        nm_ui_event_callback_t cb;
        void*                  user_data;
    } ctx{nullptr, nullptr, nullptr};

    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = g_ui_handlers.find(id);
        if (it == g_ui_handlers.end()) return;
        ctx.control   = it->second.control;
        ctx.cb        = it->second.cb;
        ctx.user_data = it->second.user_data;
    }
    if (!ctx.cb) return;

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<InvokeCtx*>(raw);
        c->cb(c->control, c->user_data);
        return 0;
    };
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, nullptr, &ex);
}

void* g_ui_event_vtable[4] = {
    reinterpret_cast<void*>(&ui_event_destroy),
    reinterpret_cast<void*>(&ui_event_size),
    reinterpret_cast<void*>(&ui_event_kind),
    reinterpret_cast<void*>(&ui_event_invoke),
};

// event_list_get returns a temporary shared_ptr on both lookup and creation.
// Keep it outside the guarded operation so early returns and faults release it too.
struct UiEventListRef {
    void* pair[2]{};

    UiEventListRef() = default;
    UiEventListRef(const UiEventListRef&) = delete;
    UiEventListRef& operator=(const UiEventListRef&) = delete;
    ~UiEventListRef() {
        if (!pair[1]) return;
        auto release = [](void* raw) -> int64_t {
            using ReleaseFn = void(NM_CALL*)(void*);
            auto* block = static_cast<uint8_t*>(raw);
            auto** vt = *reinterpret_cast<void***>(block);
            if (InterlockedDecrement(reinterpret_cast<volatile LONG*>(block + 8)) == 0) {
                reinterpret_cast<ReleaseFn>(vt[0])(block);
                if (InterlockedDecrement(reinterpret_cast<volatile LONG*>(block + 0xC)) == 0) {
                    reinterpret_cast<ReleaseFn>(vt[1])(block);
                }
            }
            return 0;
        };
        nm_exception_info_t ex{};
        (void)invoke_guarded(release, pair[1], nullptr, &ex);
    }
};

// Whether a control's native event list still holds the record: a button or checkbox the game destroyed can leave its
// address to a new one, which needs an entry of its own.
bool ui_event_list_holds(void* event_key, const UiClickHandlerRecord* rec, uint64_t get_addr) {
    struct Ctx {
        void* key;
        const UiClickHandlerRecord* rec;
        uint64_t get;
        UiEventListRef shared{};
    } ctx{event_key, rec, get_addr};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_cached(c->key, sizeof(void*))) return 0;
        using EventGetFn = void*(NM_CALL*)(void*, void*, uint8_t);
        using StepFn     = uint64_t(NM_CALL*)(void*);
        reinterpret_cast<EventGetFn>(static_cast<uintptr_t>(c->get))(c->key, c->shared.pair, 0);
        int64_t held = 0;
        if (auto* list = static_cast<uint8_t*>(c->shared.pair[0])) {
            auto* p = *reinterpret_cast<uint8_t**>(list + 8);
            for (int n = 0; n < 64 && held == 0; ++n) {
                void* vt = *reinterpret_cast<void**>(p);
                if (!vt) break;
                if (vt == static_cast<void*>(g_ui_event_vtable) &&
                    ui_event_id(p).load(std::memory_order_acquire) == c->rec->event_id) held = 1;
                p += reinterpret_cast<StepFn>(reinterpret_cast<void**>(vt)[1])(p);
            }
        }
        return held;
    };
    int64_t held = 0;
    nm_exception_info_t ex{};
    return invoke_guarded(fn, &ctx, &held, &ex) == NM_OK && held != 0;
}

// The record a slot map keeps for the control, if its event list still holds it. The game's list is asked without the
// handlers lock: the game holds a lock of its own there, and takes ours when it runs a handler.
const UiClickHandlerRecord* held_ui_record(
    const std::unordered_map<void*, UiClickHandlerRecord*>& slots, void* control, size_t event_off, uint64_t get_addr) {
    const UiClickHandlerRecord* rec = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = slots.find(control);
        if (it != slots.end()) rec = it->second;
    }
    return rec && ui_event_list_holds(static_cast<uint8_t*>(control) + event_off, rec, get_addr) ? rec : nullptr;
}

bool is_control_in_parent_children(nm_build_id_t build_id, void* parent, void* target) {
    if (!parent || !target) return false;
    const size_t begin_off = resolve_offset_or(build_id, "ui.control.children_begin", 0xC0u);
    const size_t end_off = resolve_offset_or(build_id, "ui.control.children_end", 0xC8u);
    auto* parent_bytes = static_cast<const uint8_t*>(parent);
    if (!is_ptr_readable(parent_bytes + begin_off, sizeof(void*)) ||
        !is_ptr_readable(parent_bytes + end_off, sizeof(void*))) {
        return false;
    }
    auto* begin = *reinterpret_cast<void* const* const*>(parent_bytes + begin_off);
    auto* end   = *reinterpret_cast<void* const* const*>(parent_bytes + end_off);
    if (!begin || !end || end < begin) return false;
    const size_t count = static_cast<size_t>(end - begin);
    if (count == 0 || count > 2048 || !is_ptr_readable(begin, count * sizeof(void*))) return false;
    for (size_t i = 0; i < count; ++i) {
        if (begin[i] == target) {
            return true;
        }
    }
    return false;
}

bool control_id_equals(nm_build_id_t build_id, const void* control, const wchar_t* target, size_t target_len,
                       bool ignore_ascii_case = false) {
    if (!control || !target || target_len == 0) return false;
    const size_t id_off = resolve_offset_or(build_id, "ui.control.id", 0x1B8u);
    const auto* ws_addr = static_cast<const uint8_t*>(control) + id_off;
    if (!ptr_readable_cached(ws_addr, sizeof(MsvcWString))) return false;
    const auto* ws = reinterpret_cast<const MsvcWString*>(ws_addr);
    if (ws->size != target_len || ws->size > 4096) return false;
    const wchar_t* chars = (ws->cap >= 8) ? ws->ptr : ws->buf;
    if (!chars || !ptr_readable_cached(chars, target_len * sizeof(wchar_t))) return false;
    if (!ignore_ascii_case) return std::wmemcmp(chars, target, target_len) == 0;
    auto lower = [](wchar_t c) { return (c >= L'A' && c <= L'Z') ? static_cast<wchar_t>(c - L'A' + L'a') : c; };
    for (size_t i = 0; i < target_len; ++i) {
        if (lower(chars[i]) != lower(target[i])) return false;
    }
    return true;
}

// The control's id, or empty when it cannot be read. Unguarded memory reads: call inside invoke_guarded.
// A fault during the copy (after the readability checks) only leaks the half-built string.
std::wstring read_control_id(nm_build_id_t build_id, const void* control) {
    if (!control) return {};
    const size_t id_off = resolve_offset_or(build_id, "ui.control.id", 0x1B8u);
    const auto* ws_addr = static_cast<const uint8_t*>(control) + id_off;
    if (!ptr_readable_cached(ws_addr, sizeof(MsvcWString))) return {};
    const auto* ws = reinterpret_cast<const MsvcWString*>(ws_addr);
    if (ws->size == 0 || ws->size > 4096) return {};
    const wchar_t* chars = (ws->cap >= 8) ? ws->ptr : ws->buf;
    if (!chars || !ptr_readable_cached(chars, ws->size * sizeof(wchar_t))) return {};
    return std::wstring(chars, ws->size);
}

// Direct child of `parent` whose id is `id`, the same scope the game's Control::Load checks for duplicates. Ignores
// ASCII case so a clash the game might see is never missed (a false hit only refuses a mount).
// Unguarded memory reads: call inside invoke_guarded.
void* find_direct_child_by_id(nm_build_id_t build_id, void* parent, const std::wstring& id) {
    if (!parent || id.empty()) return nullptr;
    const size_t begin_off = resolve_offset_or(build_id, "ui.control.children_begin", 0xC0u);
    const size_t end_off = resolve_offset_or(build_id, "ui.control.children_end", 0xC8u);
    auto* parent_bytes = static_cast<const uint8_t*>(parent);
    if (!ptr_readable_cached(parent_bytes + begin_off, sizeof(void*)) ||
        !ptr_readable_cached(parent_bytes + end_off, sizeof(void*))) {
        return nullptr;
    }
    auto* begin = *reinterpret_cast<void* const* const*>(parent_bytes + begin_off);
    auto* end   = *reinterpret_cast<void* const* const*>(parent_bytes + end_off);
    if (!begin || !end || end <= begin) return nullptr;
    const size_t count = static_cast<size_t>(end - begin);
    if (count > 2048 || !ptr_readable_cached(begin, count * sizeof(void*))) return nullptr;  // same cap as is_control_in_parent_children
    for (size_t i = 0; i < count; ++i) {
        if (begin[i] && control_id_equals(build_id, begin[i], id.c_str(), id.size(), true)) return begin[i];
    }
    return nullptr;
}

void* find_child_recursive_by_segment(nm_build_id_t build_id, void* parent, const wchar_t* seg, size_t seg_len, int depth) {
    if (!parent || !seg || seg_len == 0 || depth > 16) return nullptr;
    const size_t begin_off = resolve_offset_or(build_id, "ui.control.children_begin", 0xC0u);
    const size_t end_off = resolve_offset_or(build_id, "ui.control.children_end", 0xC8u);
    const auto* parent_bytes = static_cast<const uint8_t*>(parent);
    if (!ptr_readable_cached(parent_bytes + begin_off, sizeof(void*)) ||
        !ptr_readable_cached(parent_bytes + end_off, sizeof(void*))) {
        return nullptr;
    }
    auto* begin = *reinterpret_cast<void* const* const*>(parent_bytes + begin_off);
    auto* end   = *reinterpret_cast<void* const* const*>(parent_bytes + end_off);
    if (!begin || !end || end < begin) return nullptr;
    const size_t count = static_cast<size_t>(end - begin);
    if (count == 0 || count > 512 || !ptr_readable_cached(begin, count * sizeof(void*))) return nullptr;

    // Pass 1: direct children first (matches native Control::Find priority).
    for (size_t i = 0; i < count; ++i) {
        void* child = begin[i];
        if (child && control_id_equals(build_id, child, seg, seg_len)) {
            return child;
        }
    }
    // Pass 2: descend through unnamed or intermediate containers.
    for (size_t i = 0; i < count; ++i) {
        void* child = begin[i];
        if (child) {
            if (void* nested = find_child_recursive_by_segment(build_id, child, seg, seg_len, depth + 1)) {
                return nested;
            }
        }
    }
    return nullptr;
}

void* find_child_fallback_dot_path(nm_build_id_t build_id, void* parent, const std::wstring& dot_path) {
    if (!parent || dot_path.empty()) return nullptr;
    void* current = parent;
    size_t pos = 0;
    while (pos < dot_path.size() && current != nullptr) {
        const size_t dot = dot_path.find(L'.', pos);
        const size_t seg_len = (dot == std::wstring::npos) ? (dot_path.size() - pos) : (dot - pos);
        if (seg_len > 0) {
            current = find_child_recursive_by_segment(build_id, current, dot_path.c_str() + pos, seg_len, 0);
        }
        if (dot == std::wstring::npos) break;
        pos = dot + 1;
    }
    return current;
}

// Resolves and caches the live App global pointer address via network.app_global_ref (0x00f3b30).
uint64_t resolve_app_global_addr(nm_build_id_t build_id, uint64_t image_base) {
    uint64_t cached = g_cached_app_global_addr.load(std::memory_order_acquire);
    if (cached != 0) {
        return cached;
    }
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return 0;
    }
    const EmbeddedSymbol* ref_sym = find_symbol(build_id, "network.app_global_ref");
    if (!ref_sym || ref_sym->rva == 0) return 0;
    const uint64_t ref_addr = image_base + ref_sym->rva;
    if (!is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(ref_addr)), 13)) return 0;
    if (verify_memory_bytes(ref_addr, "488b05????????488907488b05") != NM_OK) return 0;

    int32_t disp32 = 0;
    std::memcpy(&disp32, reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(ref_addr)) + 3, sizeof(disp32));
    const uint64_t app_global_addr = static_cast<uint64_t>(static_cast<int64_t>(ref_addr + 7) + disp32);
    if (!is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(app_global_addr)), sizeof(void*))) return 0;

    g_cached_app_global_addr.store(app_global_addr, std::memory_order_release);
    return app_global_addr;
}

// Resolves the live game InstanceClient & SocketStream pointers via network.app_global_ref (0x00f3b30).
// `allow_pending` prefers the pending InstanceClient at App+0x340 once S->C 0x0011 has installed its
// Salsa20 cipher at SocketStream+0x1B8 so pre-area C->S 0x02CA ClientHandshake completes before 0x001d.
// `readable` lets a caller that reads inside invoke_guarded use the cached check.
LiveConnectionOffsets resolve_live_connection_offsets(nm_build_id_t build_id) {
    LiveConnectionOffsets off{};
    off.pending_instance_off = resolve_offset_or(build_id, "network.app.pending_instance_client", 0x340u);
    off.active_instance_off  = resolve_offset_or(build_id, "network.app.instance_client", 0x348u);
    off.sock_off             = resolve_offset_or(build_id, "network.instance_client.socket", 0xC288u);
    off.state_off            = resolve_offset_or(build_id, "network.instance_client.state", 0xC3A0u);
    off.connect_stamp_off    = resolve_offset_or(build_id, "network.instance_client.connect_stamp", 0xC400u);
    off.cipher_off           = resolve_offset_or(build_id, "network.socket.cipher", 0x1B8u);
    off.write_open_off       = resolve_offset_or(build_id, "network.socket.write_open", 0x250u);
    return off;
}

bool resolve_live_connection_ptrs(nm_build_id_t build_id, uint64_t image_base, void** out_instance, void** out_sock,
                                  uint64_t* out_connect_stamp = nullptr, bool allow_pending = true,
                                  bool (*readable)(const void*, size_t) = is_ptr_readable) {
    if (out_instance) *out_instance = nullptr;
    if (out_sock) *out_sock = nullptr;
    if (out_connect_stamp) *out_connect_stamp = 0;

    const uint64_t app_global_addr = resolve_app_global_addr(build_id, image_base);
    if (app_global_addr == 0) return false;
    if (!readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(app_global_addr)), sizeof(void*))) return false;

    void* app = nullptr;
    std::memcpy(&app, reinterpret_cast<const void*>(static_cast<uintptr_t>(app_global_addr)), sizeof(app));
    const LiveConnectionOffsets offsets = resolve_live_connection_offsets(build_id);
    return select_live_connection_ptrs(app, offsets, allow_pending, readable, out_instance, out_sock, out_connect_stamp);
}

nm_status_t write_socket_bytes_locked(
    nm_build_id_t  build_id,
    uint64_t       image_base,
    const uint8_t* data,
    size_t         len,
    bool           allow_pending) {
    if (!data || len == 0) return NM_ERR_INVALID_ARG;

    const EmbeddedSymbol* write_sym = find_symbol(build_id, "network.socket_write");
    const EmbeddedSymbol* flush_sym = find_symbol(build_id, "network.socket_flush");
    if (!write_sym || !flush_sym || write_sym->rva == 0 || flush_sym->rva == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    const LiveConnectionOffsets conn_offsets = resolve_live_connection_offsets(build_id);
    struct TxCtx {
        nm_build_id_t  build_id;
        uint64_t       image_base;
        bool           allow_pending;
        const uint8_t* data;
        size_t         len;
        uint64_t       write_addr;
        uint64_t       flush_addr;
        size_t         write_in_prog_off;
        size_t         threaded_off;
        size_t         srw_lock_off;
        size_t         cipher_off;
        size_t         write_open_off;
        nm_status_t    write_status;
    } ctx{
        build_id,
        image_base,
        allow_pending,
        data,
        len,
        image_base + write_sym->rva,
        image_base + flush_sym->rva,
        resolve_offset_or(build_id, "network.socket.write_in_progress", 0x240u),
        resolve_offset_or(build_id, "network.socket.threaded_flag", 0x242u),
        resolve_offset_or(build_id, "network.socket.srw_lock", 0x248u),
        conn_offsets.cipher_off,
        conn_offsets.write_open_off,
        NM_OK,
    };

    auto tx_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<TxCtx*>(raw);
        void* sock = nullptr;
        if (!resolve_live_connection_ptrs(c->build_id, c->image_base, nullptr, &sock, nullptr, c->allow_pending,
                                          is_ptr_readable) ||
            !sock) {
            return -1;
        }

        const uint8_t* wip_ptr  = checked_ptr_add(sock, c->write_in_prog_off, sizeof(uint8_t));
        const uint8_t* thr_ptr  = checked_ptr_add(sock, c->threaded_off, sizeof(uint8_t));
        const uint8_t* srw_ptr  = checked_ptr_add(sock, c->srw_lock_off, sizeof(SRWLOCK));
        const uint8_t* ciph_ptr = checked_ptr_add(sock, c->cipher_off, sizeof(void*));
        const uint8_t* open_ptr = checked_ptr_add(sock, c->write_open_off, sizeof(uint8_t));
        if (!wip_ptr || !thr_ptr || !srw_ptr || !ciph_ptr || !open_ptr ||
            !is_ptr_readable(wip_ptr, sizeof(uint8_t)) ||
            !is_ptr_readable(thr_ptr, sizeof(uint8_t)) ||
            !is_ptr_readable(srw_ptr, sizeof(SRWLOCK)) ||
            !is_ptr_readable(ciph_ptr, sizeof(void*)) ||
            !is_ptr_readable(open_ptr, sizeof(uint8_t))) {
            return -1;
        }

        using SocketWriteFn = void*(NM_CALL*)(void*, const void*, uint64_t);
        using SocketFlushFn = void(NM_CALL*)(void*, uint32_t, uint8_t);
        auto sock_flush = reinterpret_cast<SocketFlushFn>(static_cast<uintptr_t>(c->flush_addr));

        auto* sbytes = static_cast<uint8_t*>(sock);
        const bool threaded = (sbytes[c->threaded_off] != 0);
        auto* srw = reinterpret_cast<PSRWLOCK>(sbytes + c->srw_lock_off);

        // Guard write_in_progress strictly inside SRWLOCK exclusive ownership (AUD-N009).
        struct SocketWriteLockGuard {
            PSRWLOCK srw;
            uint8_t* wip;
            bool     threaded;
            SocketWriteLockGuard(PSRWLOCK s, uint8_t* w, bool t) noexcept : srw(s), wip(w), threaded(t) {
                if (threaded) AcquireSRWLockExclusive(srw);
                *wip = 1;
            }
            ~SocketWriteLockGuard() noexcept {
                *wip = 0;
                if (threaded) ReleaseSRWLockExclusive(srw);
            }
        };

        nm_status_t write_st = NM_OK;
        {
            SocketWriteLockGuard write_lock(srw, sbytes + c->write_in_prog_off, threaded);

            // Re-check encryption & send-open state under the SRW lock to close the TOCTOU window.
            void* cipher = nullptr;
            std::memcpy(&cipher, sbytes + c->cipher_off, sizeof(cipher));
            if (!cipher || sbytes[c->write_open_off] == 0u) {
                return -1;
            }

            // Guard SocketStream::Write inside a nested exception wall so a game MSVC C++ throw
            // (0xE06D7363, e.g. FUN_140dfa000 buffer overflow) or SEH fault never leaks the SRW lock
            // or leaves write_in_progress latched on under MinGW VEH recovery.
            struct WriteCallCtx {
                uint64_t       write_addr;
                void*          sock;
                const uint8_t* data;
                uint64_t       len;
            } wctx{c->write_addr, sock, c->data, static_cast<uint64_t>(c->len)};
            auto write_call = [](void* wraw) -> int64_t {
                auto* wc = static_cast<WriteCallCtx*>(wraw);
                auto sock_write = reinterpret_cast<SocketWriteFn>(static_cast<uintptr_t>(wc->write_addr));
                sock_write(wc->sock, wc->data, wc->len);
                return 0;
            };
            nm_exception_info_t write_ex{};
            write_st = invoke_guarded(write_call, &wctx, nullptr, &write_ex);
        }

        if (write_st != NM_OK) {
            c->write_status = write_st;
            return -2;
        }
        if (sbytes[c->write_open_off] == 0u) {
            return -1;
        }

        // SocketStream::Flush is self-locking — NEVER call while holding socket+0x248 SRW lock!
        sock_flush(sock, 0, 0);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(tx_fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return (ctx.write_status != NM_OK) ? ctx.write_status : NM_ERR_GAME_EXCEPTION;
    return (rc == 0) ? NM_OK : NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
}

template <typename OrigSlot>
bool arm_live_hook(
    nm_build_id_t                  build_id,
    uint64_t                       image_base,
    HookEngine&                    hooks,
    std::vector<nm_hook_handle_t>& handles,
    const char*                    sym_name,
    void*                          detour,
    OrigSlot&                      orig_slot,
    HookEngine::ContinuationLifetime lifetime = HookEngine::ContinuationLifetime::Normal) {
    const EmbeddedSymbol* sym = find_symbol(build_id, sym_name);
    if (!sym || sym->rva == 0) return false;
    const uint64_t addr = image_base + sym->rva;
    if (!is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 24)) return false;

    nm_hook_handle_t handle = NM_HOOK_INVALID;
    // The detour reads orig_slot; the engine stores the trampoline there before the hook goes live.
    const nm_status_t st = hooks.install_inline(addr, sym->expected_bytes_hex, detour, orig_slot.slot(), &handle, nullptr, lifetime);
    if (st == NM_OK && orig_slot.load() != nullptr && handle != NM_HOOK_INVALID) {
        handles.push_back(handle);
        return true;
    }
    logger_logf("WARN", "[HOOKS] Failed to arm '%s' at 0x%llX (st=%d)",
                sym_name, static_cast<unsigned long long>(addr), static_cast<int>(st));
    return false;
}

#endif // _WIN32

} // namespace

#if defined(_WIN32) && defined(NATIVEMODS_SHIM_STATIC)
void query_overlay_for_tests(OverlayAndChannels& overlay) {
    auto* previous = g_live_overlay.exchange(&overlay);
    constexpr wchar_t path[] = L"Audio/Mods/fixture.ogg";
    const WStringView view{path, std::size(path) - 1};
    (void)detour_fs_exists(nullptr, &view);
    g_live_overlay.store(previous);
}
#endif

bool select_live_connection_ptrs(
    const void*                  app,
    const LiveConnectionOffsets& offsets,
    bool                         allow_pending,
    bool (*readable)(const void*, size_t),
    void**                       out_instance,
    void**                       out_sock,
    uint64_t*                    out_connect_stamp) noexcept {
    if (out_instance) *out_instance = nullptr;
    if (out_sock) *out_sock = nullptr;
    if (out_connect_stamp) *out_connect_stamp = 0;
    if (!app || !readable) return false;

    auto try_slot = [&](size_t slot_off) -> bool {
        const uint8_t* slot_ptr = checked_ptr_add(app, slot_off, sizeof(void*));
        if (!slot_ptr || !readable(slot_ptr, sizeof(void*))) return false;
        void* instance = nullptr;
        std::memcpy(&instance, slot_ptr, sizeof(instance));
        if (!instance) return false;

        const uint8_t* state_ptr = checked_ptr_add(instance, offsets.state_off, sizeof(uint32_t));
        if (!state_ptr || !readable(state_ptr, sizeof(uint32_t))) return false;
        uint32_t inst_state = 0;
        std::memcpy(&inst_state, state_ptr, sizeof(inst_state));
        if (inst_state != 2u && inst_state != 3u) return false; // 0 = init, 1 = disconnected; 2 = handshaking, 3 = in-area

        const uint8_t* sock_ptr = checked_ptr_add(instance, offsets.sock_off, sizeof(void*));
        if (!sock_ptr || !readable(sock_ptr, sizeof(void*))) return false;
        void* sock = nullptr;
        std::memcpy(&sock, sock_ptr, sizeof(sock));
        if (!sock) return false;

        const uint8_t* cipher_ptr = checked_ptr_add(sock, offsets.cipher_off, sizeof(void*));
        if (!cipher_ptr || !readable(cipher_ptr, sizeof(void*))) return false;
        void* cipher = nullptr;
        std::memcpy(&cipher, cipher_ptr, sizeof(cipher));
        // Wait for S->C 0x0011 StartEncryption (valid readable Salsa20 cipher object with vtable) before writing/advertising.
        if (!cipher || !readable(cipher, sizeof(void*))) return false;

        const uint8_t* write_open_ptr = checked_ptr_add(sock, offsets.write_open_off, sizeof(uint8_t));
        if (!write_open_ptr || !readable(write_open_ptr, sizeof(uint8_t))) return false;
        if (*write_open_ptr == 0u) return false;

        uint64_t stamp = 0;
        const uint8_t* stamp_ptr = checked_ptr_add(instance, offsets.connect_stamp_off, sizeof(uint64_t));
        if (stamp_ptr && readable(stamp_ptr, sizeof(uint64_t))) {
            std::memcpy(&stamp, stamp_ptr, sizeof(stamp));
        }

        if (out_instance) *out_instance = instance;
        if (out_sock) *out_sock = sock;
        if (out_connect_stamp) *out_connect_stamp = stamp;
        return true;
    };

    if (allow_pending && try_slot(offsets.pending_instance_off)) {
        return true;
    }
    return try_slot(offsets.active_instance_off);
}

uint64_t compute_live_connection_token(
    const void* instance,
    const void* sock,
    uint64_t    connect_stamp) noexcept {
    if (!instance || !sock) return 0;
    uint64_t tok = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(sock));
    tok ^= static_cast<uint64_t>(reinterpret_cast<uintptr_t>(instance)) * 0x9E3779B97F4A7C15ULL;
    tok ^= connect_stamp * 0xBF58476D1CE4E5B9ULL;
    tok ^= tok >> 33;
    tok *= 0xFF51AFD7ED558CCDULL;
    tok ^= tok >> 33;
    return (tok == 0) ? 1ULL : tok;
}

LiveEngineHooks::~LiveEngineHooks() {
    if (startup_overlay_registration_active_) {
        finish_startup_overlay_registration();
    }
}

void LiveEngineHooks::begin_startup_overlay_registration() {
    std::lock_guard<std::mutex> lock(g_startup_overlays_mutex);
    startup_overlay_registration_active_ = true;
    g_startup_overlays_ready.store(false, std::memory_order_release);
}

void LiveEngineHooks::finish_startup_overlay_registration() {
    {
        std::lock_guard<std::mutex> lock(g_startup_overlays_mutex);
        startup_overlay_registration_active_ = false;
        g_startup_overlays_ready.store(true, std::memory_order_release);
    }
    g_startup_overlays_cv.notify_all();
}

void LiveEngineHooks::wait_for_startup_overlays() {
    if (g_startup_overlays_ready.load(std::memory_order_acquire)) {
        return;
    }
    std::unique_lock<std::mutex> lock(g_startup_overlays_mutex);
    g_startup_overlays_cv.wait(lock, []() {
        return g_startup_overlays_ready.load(std::memory_order_acquire);
    });
}

bool LiveEngineHooks::are_startup_overlays_ready() noexcept {
    return g_startup_overlays_ready.load(std::memory_order_acquire);
}

std::vector<uint8_t> LiveEngineHooks::encode_c2s_chat_packet(const char* text_utf8) {
    return encode_poe_chat_wire(text_utf8);
}

std::vector<uint8_t> LiveEngineHooks::encode_c2s_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length) {
    return encode_poe_ruleset_wire(ruleset_id, payload, length);
}

std::vector<uint8_t> LiveEngineHooks::encode_c2s_raw_packet(uint16_t opcode, const uint8_t* payload, uint32_t length) {
    return encode_poe_raw_wire(opcode, payload, length);
}

void LiveEngineHooks::register_startup_disk_overlays(
    const std::string&  dll_dir_utf8,
    OverlayAndChannels& overlay) {
#if defined(_WIN32)
    auto get_env_str = [](const wchar_t* name) -> std::string {
        DWORD cap = 2048;
        while (cap <= 32768) {
            std::wstring buf(cap, L'\0');
            const DWORD n = GetEnvironmentVariableW(name, buf.data(), cap);
            if (n == 0) return {};
            if (n < cap) {
                return wview_to_utf8(buf.data(), n);
            }
            if (n > 32768 || cap == 32768) return {};
            cap = std::min<DWORD>(32768, std::max<DWORD>(cap * 2, n));
        }
        return {};
    };

    auto get_env_alias = [&](const wchar_t* primary, const wchar_t* fallback) -> std::string {
        std::string val = get_env_str(primary);
        return val.empty() ? get_env_str(fallback) : val;
    };

    if (get_env_alias(L"LECE_TRACE_FILES", L"NATIVEMODS_TRACE_FILES") == "1") {
        g_trace_files.store(true, std::memory_order_relaxed);
    }
    if (get_env_alias(L"LECE_OVERLAY_STATS", L"NATIVEMODS_OVERLAY_STATS") == "1") {
        g_overlay_stats.store(true, std::memory_order_relaxed);
    }

    auto dir_exists = [](const std::string& path) -> bool {
        const std::wstring w = utf8_to_wide_hooks(path.c_str());
        if (w.empty()) return false;
        const DWORD a = GetFileAttributesW(w.c_str());
        return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY) != 0;
    };

    auto file_exists = [](const std::string& path) -> bool {
        const std::wstring w = utf8_to_wide_hooks(path.c_str());
        if (w.empty()) return false;
        const DWORD a = GetFileAttributesW(w.c_str());
        return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY) == 0;
    };

    auto has_direct_client_mods = [&](const std::string& root) -> bool {
        if (dir_exists(root + "\\.merged-cache")) {
            return true;
        }
        const std::wstring pat = utf8_to_wide_hooks((root + "\\*").c_str());
        WIN32_FIND_DATAW fd{};
        HANDLE h = FindFirstFileW(pat.c_str(), &fd);
        if (h == INVALID_HANDLE_VALUE) {
            return false;
        }
        bool found = false;
        do {
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 && fd.cFileName[0] != L'.') {
                const std::string sub = root + "\\" + wview_to_utf8(fd.cFileName, std::wcslen(fd.cFileName));
                if (file_exists(sub + "\\mod.json")) {
                    found = true;
                    break;
                }
            }
        } while (FindNextFileW(h, &fd));
        FindClose(h);
        return found;
    };

    // 1. Auto-discover Client/Mods/<mod>/{files,client} (beside LocalExile.ClientHost.dll) first,
    //    falling back to legacy Mods/Client layouts if present (lower priority than .merged-cache and LECE_OVERLAY_DIR/NATIVEMODS_OVERLAY_DIR).
    std::string mods_dir = get_env_alias(L"LECE_MODS_DIR", L"NATIVEMODS_MODS_DIR");
    if (mods_dir.empty() && !dll_dir_utf8.empty()) {
        const std::string local_mods = dll_dir_utf8 + "\\Mods";
        const std::string local_legacy_mods = local_mods + "\\Client";
        const std::string parent_legacy_mods = dll_dir_utf8 + "\\..\\Mods\\Client";
        if (dir_exists(local_mods)) {
            if (dir_exists(local_legacy_mods) &&
                !file_exists(local_legacy_mods + "\\mod.json") &&
                !has_direct_client_mods(local_mods)) {
                mods_dir = local_legacy_mods;
            } else {
                mods_dir = local_mods;
            }
        } else if (dir_exists(parent_legacy_mods)) {
            mods_dir = parent_legacy_mods;
        }
    }
    std::vector<std::string> pending_dirs;
    std::vector<const char*> pending_labels;
    std::vector<bool>        pending_log_counts;

    if (!mods_dir.empty() && dir_exists(mods_dir)) {
        const std::wstring pattern = utf8_to_wide_hooks((mods_dir + "\\*").c_str());
        WIN32_FIND_DATAW fd{};
        HANDLE h = FindFirstFileW(pattern.c_str(), &fd);
        if (h != INVALID_HANDLE_VALUE) {
            do {
                if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0 &&
                    fd.cFileName[0] != L'.') {
                    const std::string mod_sub = mods_dir + "\\" + wview_to_utf8(fd.cFileName, std::wcslen(fd.cFileName));
                    const char* subnames[2] = {"files", "client"};
                    for (const char* sub : subnames) {
                        const std::string candidate = mod_sub + "\\" + sub;
                        if (dir_exists(candidate) && !file_exists(candidate + "\\.offline-node-dat")) {
                            pending_dirs.push_back(candidate);
                            pending_labels.push_back("startup mod overlay dir");
                            pending_log_counts.push_back(false);
                        }
                    }
                }
            } while (FindNextFileW(h, &fd));
            FindClose(h);
        }
    }

    // 1b. Auto-mount .merged-cache (merged .datc64 + generated StatDescriptions) with higher LIFO priority
    //     than individual mod loose directories once hooks are armed.
    std::string merged_cache_dir = get_env_alias(L"LECE_MERGED_CACHE_DIR", L"NATIVEMODS_MERGED_CACHE_DIR");
    if (merged_cache_dir.empty() && !mods_dir.empty()) {
        merged_cache_dir = mods_dir + "\\.merged-cache";
    }
    const std::string merged_cache_marker = (!merged_cache_dir.empty() &&
                                             (merged_cache_dir.back() == '\\' || merged_cache_dir.back() == '/'))
        ? (merged_cache_dir + ".offline-node-dat")
        : (merged_cache_dir + "\\.offline-node-dat");
    if (!merged_cache_dir.empty() && dir_exists(merged_cache_dir) && !file_exists(merged_cache_marker)) {
        pending_dirs.push_back(merged_cache_dir);
        pending_labels.push_back("startup .merged-cache dir");
        pending_log_counts.push_back(false);
    }

    // 2. Explicit LECE_OVERLAY_DIR / NATIVEMODS_OVERLAY_DIR (semicolon-separated, registered last = highest disk LIFO priority!).
    const std::string env_ov = get_env_alias(L"LECE_OVERLAY_DIR", L"NATIVEMODS_OVERLAY_DIR");
    if (!env_ov.empty()) {
        size_t pos = 0;
        while (pos < env_ov.size()) {
            size_t sep = env_ov.find(';', pos);
            std::string entry = (sep == std::string::npos) ? env_ov.substr(pos) : env_ov.substr(pos, sep - pos);
            while (!entry.empty() && (entry.front() == ' ' || entry.front() == '\t')) entry.erase(entry.begin());
            while (!entry.empty() && (entry.back() == ' ' || entry.back() == '\t')) entry.pop_back();
            const std::string entry_marker = (!entry.empty() && (entry.back() == '\\' || entry.back() == '/'))
                ? (entry + ".offline-node-dat")
                : (entry + "\\.offline-node-dat");
            if (!entry.empty() && dir_exists(entry) && !file_exists(entry_marker)) {
                // Game file reads wait for this scan: say what a long startup is waiting on.
                logger_logf("INFO", "[OVERLAY] Indexing NATIVEMODS_OVERLAY_DIR '%s'...", entry.c_str());
                pending_dirs.push_back(entry);
                pending_labels.push_back("NATIVEMODS_OVERLAY_DIR");
                pending_log_counts.push_back(true);
            }
            if (sep == std::string::npos) break;
            pos = sep + 1;
        }
    }

    if (!pending_dirs.empty()) {
        std::vector<uint64_t> tokens;
        std::vector<size_t> counts;
        const auto status = overlay.register_startup_file_overlay_dirs(pending_dirs, &tokens, &counts);
        if (status == NM_OK) {
            for (size_t i = 0; i < pending_dirs.size(); ++i) {
                const uint64_t tok = (i < tokens.size()) ? tokens[i] : 0u;
                const size_t files = (i < counts.size()) ? counts[i] : 0u;
                if (tok == 0) {
                    logger_logf("WARN", "[OVERLAY] Failed to register '%s'", pending_dirs[i].c_str());
                } else if (pending_log_counts[i]) {
                    logger_logf("INFO", "[OVERLAY] Registered %s '%s' (token=%llu files=%zu)",
                                pending_labels[i], pending_dirs[i].c_str(),
                                static_cast<unsigned long long>(tok), files);
                } else {
                    logger_logf("INFO", "[OVERLAY] Registered %s '%s' (token=%llu)",
                                pending_labels[i], pending_dirs[i].c_str(),
                                static_cast<unsigned long long>(tok));
                }
            }
        } else {
            logger_logf("WARN", "[OVERLAY] Failed to register startup overlay dirs (status=%d)",
                        static_cast<int>(status));
        }
    }
    logger_logf("INFO", "[OVERLAY] Pre-indexed %zu startup disk overlay entries (including shadowed paths)",
                overlay.indexed_disk_file_count());
#else
    (void)dll_dir_utf8;
    (void)overlay;
#endif
}

void LiveEngineHooks::install_filesystem_hooks(
    nm_build_id_t       build_id,
    uint64_t            image_base,
    HookEngine&         hooks,
    GameAllocator&      allocator,
    OverlayAndChannels& overlay) {
    if (filesystem_hooks_installed_) {
        return;
    }
    build_id_ = build_id;
    image_base_ = image_base;
    hooks_ = &hooks;

    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

#if defined(_WIN32)

    g_live_build_id.store(build_id, std::memory_order_release);
    g_live_overlay.store(&overlay, std::memory_order_release);
    g_live_alloc.store(&allocator, std::memory_order_release);

    // Resolve HashToWstringView (0x0e40af0) for pathHash -> wstring_view lookup in FileSystem hooks.
    const EmbeddedSymbol* hash_wv_sym = find_symbol(build_id, "files.hash_to_wstring_view");
    if (hash_wv_sym && hash_wv_sym->rva != 0) {
        const uint64_t addr = image_base + hash_wv_sym->rva;
        if (is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 16) &&
            (!hash_wv_sym->expected_bytes_hex || verify_memory_bytes(addr, hash_wv_sym->expected_bytes_hex) == NM_OK)) {
            g_hash_to_wv.store(reinterpret_cast<HashToWStringViewFn>(static_cast<uintptr_t>(addr)), std::memory_order_release);
        }
    }

    // A late, unadmitted read still needs its original after removal.
    constexpr auto lifetime = HookEngine::ContinuationLifetime::UntilUnload;
    // 1. Universal FileSystem Overlay hooks (Route A)
    const bool ok_exists = arm_live_hook(build_id, image_base, hooks, installed_handles_, "files.exists_query",    reinterpret_cast<void*>(&detour_fs_exists),     g_orig_fs_exists, lifetime);
    const bool ok_size   = arm_live_hook(build_id, image_base, hooks, installed_handles_, "files.size_query",      reinterpret_cast<void*>(&detour_fs_size),       g_orig_fs_size, lifetime);
    const bool ok_range  = arm_live_hook(build_id, image_base, hooks, installed_handles_, "files.read_variant_2",  reinterpret_cast<void*>(&detour_fs_read_range), g_orig_fs_read_range, lifetime);
    const bool ok_whole  = arm_live_hook(build_id, image_base, hooks, installed_handles_, "files.read_whole_file", reinterpret_cast<void*>(&detour_fs_read_whole), g_orig_fs_read_whole, lifetime);
    const bool ok_v5     = arm_live_hook(build_id, image_base, hooks, installed_handles_, "files.read_variant_5",  reinterpret_cast<void*>(&detour_fs_read_v5),    g_orig_fs_read_v5, lifetime);
    logger_logf("INFO", "[OVERLAY] Armed live FileSystem hooks (exists=%s size=%s read_range=%s read_whole=%s read_v5=%s hash_lookup=%s)",
                ok_exists ? "OK" : "SKIP",
                ok_size   ? "OK" : "SKIP",
                ok_range  ? "OK" : "SKIP",
                ok_whole  ? "OK" : "SKIP",
                ok_v5     ? "OK" : "SKIP",
                g_hash_to_wv.load() ? "OK" : "MISS");
    filesystem_hooks_armed_ = ok_exists && ok_size && ok_range && ok_whole && ok_v5 && g_hash_to_wv.load() != nullptr;
    filesystem_hooks_installed_ = true;
#else
    (void)allocator;
    (void)overlay;
    filesystem_hooks_installed_ = true;
#endif
}

void LiveEngineHooks::install_live_hooks(
    nm_build_id_t       build_id,
    uint64_t            image_base,
    HookEngine&         hooks,
    GameAllocator&      allocator,
    OverlayAndChannels& overlay) {
    if (!filesystem_hooks_installed_) {
        install_filesystem_hooks(build_id, image_base, hooks, allocator, overlay);
    } else {
        build_id_ = build_id;
        image_base_ = image_base;
        hooks_ = &hooks;
    }

#if defined(_WIN32)
    if (build_id == NM_BUILD_SYNTHETIC || build_id == NM_BUILD_UNKNOWN || image_base == 0) {
        return;
    }

    actions::install(build_id, image_base, hooks, installed_handles_);

    // Rejected raw calls still need the original after registrations are removed.
    constexpr auto lifetime = HookEngine::ContinuationLifetime::UntilUnload;
    // 2. UI root observer hook
    const bool ok_ui = arm_live_hook(build_id, image_base, hooks, installed_handles_, "ui.control_load", reinterpret_cast<void*>(&detour_ui_control_load), g_orig_ui_control_load, lifetime);
    logger_logf("INFO", "[UI] Armed Control::Load root observer (%s)", ok_ui ? "OK" : "SKIP");

    const bool ok_chat = arm_live_hook(build_id, image_base, hooks, installed_handles_, "network.chat_panel_listener", reinterpret_cast<void*>(&detour_chat_panel_listener), g_orig_chat_listener, lifetime);
    const bool ok_rs   = arm_live_hook(build_id, image_base, hooks, installed_handles_, "rulesets.s2c_0x2c9_filter",   reinterpret_cast<void*>(&detour_ruleset_s2c_filter),  g_orig_ruleset_s2c, lifetime);
    const EmbeddedSymbol* reg_grp_sym = find_symbol(build_id, "network.register_handler_group");
    if (reg_grp_sym && reg_grp_sym->rva != 0 &&
        is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(image_base + reg_grp_sym->rva)), 16)) {
        g_register_handler_group.store(
            reinterpret_cast<RegisterGroupFn>(static_cast<uintptr_t>(image_base + reg_grp_sym->rva)),
            std::memory_order_release);
    }
    const bool ok_pump = arm_live_hook(build_id, image_base, hooks, installed_handles_, "network.message_pump", reinterpret_cast<void*>(&detour_network_message_pump), g_orig_message_pump, lifetime);
    logger_logf("INFO", "[NET] Armed live channel hooks (chat_rx=%s ruleset_0x2c9=%s msg_pump=%s)",
                ok_chat ? "OK" : "SKIP",
                ok_rs   ? "OK" : "SKIP",
                ok_pump ? "OK" : "SKIP");

    // 4. Shader & effect-graph error capture hook (runtime.log_write_message)
    // 5. Custom loading screen hook (frame.area_loading_pick_image)
    if (build_id == NM_BUILD_3_29_3D_328228) {
        arm_shader_diag_hook(build_id, image_base, hooks);
        arm_loading_screen_hook(build_id, image_base, hooks);
    }

    // 5. Fast O(N) ground-item label layout hooks (LabelLayoutManager)
    (void)fast_label_layout::install(build_id, image_base, hooks);
#else
    (void)hooks;
    (void)allocator;
    (void)overlay;
#endif
}

bool LiveEngineHooks::reset(HookEngine* hooks) {
    finish_startup_overlay_registration();
    actions::quiesce();
    bool ok = true;
    if (hooks) {
        if (!hooks->remove_registered(installed_handles_)) ok = false;
#if defined(_WIN32)
        auto remove_tb_hook = [&](nm_hook_handle_t& slot) {
            if (slot != NM_HOOK_INVALID) {
                const nm_status_t st = hooks->remove(slot);
                if (st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND) {
                    slot = NM_HOOK_INVALID;
                } else {
                    ok = false;
                }
            }
        };
        remove_tb_hook(g_tb_changed_vt_hook);
        remove_tb_hook(g_tb_changed_vt_hook_alt);
        remove_tb_hook(g_tb_submitted_vt_hook);
        remove_tb_hook(g_tb_submitted_vt_hook_alt);
#endif
    } else {
        installed_handles_.clear();
#if defined(_WIN32)
        g_tb_changed_vt_hook = NM_HOOK_INVALID;
        g_tb_changed_vt_hook_alt = NM_HOOK_INVALID;
        g_tb_submitted_vt_hook = NM_HOOK_INVALID;
        g_tb_submitted_vt_hook_alt = NM_HOOK_INVALID;
#endif
    }
    if (!actions::reset()) ok = false;
    if (!fast_label_layout::reset(hooks)) ok = false;
    if (set_shader_diag_callback(nullptr, nullptr) != NM_OK) {
        ok = false;
    }
    if (set_loading_screen_resolver(nullptr, nullptr) != NM_OK) {
        return false;
    }
#if defined(_WIN32)
    if (hooks) {
        if (g_shader_diag_hook_handle != NM_HOOK_INVALID) {
            const nm_status_t st = hooks->remove(g_shader_diag_hook_handle);
            if (st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND) {
                g_shader_diag_hook_handle = NM_HOOK_INVALID;
            } else {
                ok = false;
            }
        }
        if (g_loading_screen_hook_handle != NM_HOOK_INVALID) {
            const nm_status_t st = hooks->remove(g_loading_screen_hook_handle);
            if (st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND) {
                g_loading_screen_hook_handle = NM_HOOK_INVALID;
            } else {
                return false;
            }
        }
    } else {
        g_shader_diag_hook_handle = NM_HOOK_INVALID;
        g_loading_screen_hook_handle = NM_HOOK_INVALID;
    }
#endif
    if (!reset_shader_diag_hook()) {
        ok = false;
    }
    if (!ok) {
        return false;
    }
    if (!reset_loading_screen_hook()) {
        return false;
    }
    filesystem_hooks_installed_ = false;
    filesystem_hooks_armed_ = false;
    hooks_ = nullptr;
    build_id_ = NM_BUILD_UNKNOWN;
    image_base_ = 0;

#if defined(_WIN32)
    g_live_build_id.store(NM_BUILD_UNKNOWN, std::memory_order_release);
    g_live_overlay.store(nullptr, std::memory_order_release);
    g_live_alloc.store(nullptr, std::memory_order_release);
    g_hash_to_wv.store(nullptr, std::memory_order_release);
    g_overlay_stats.store(false, std::memory_order_relaxed);
    g_trace_files.store(false, std::memory_order_relaxed);
    g_stat_hits.store(0, std::memory_order_relaxed);
    g_stat_bytes.store(0, std::memory_order_relaxed);
    g_stat_misses.store(0, std::memory_order_relaxed);
    g_stat_serve_us.store(0, std::memory_order_relaxed);
    g_stat_logged_misses.store(0, std::memory_order_relaxed);
    // Retained filesystem, UI, channel, and shader-diag originals remain available to late callers.
    g_register_handler_group.store(nullptr, std::memory_order_release);
    g_last_registered_pump.store(nullptr, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lock(g_pumps_mutex);
        g_registered_pumps.clear();
    }
    g_captured_ui_root.store(nullptr, std::memory_order_release);
    g_cached_app_global_addr.store(0, std::memory_order_release);
    for (auto& slot : g_fs_miss_cache) {
        slot.store(0, std::memory_order_relaxed);
    }
    {
        std::lock_guard<std::mutex> lock(g_hit_log_mutex);
        g_logged_overlay_hits.clear();
    }
    {
        std::lock_guard<std::mutex> lock(g_ui_windows_mutex);
        g_ui_windows_root = nullptr;
        g_ui_loaded_windows.clear();
    }
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        g_ui_handlers.clear();
        g_ui_token_map.clear();
        g_ui_button_slots.clear();
        g_ui_checkbox_slots.clear();
        g_ui_tb_changed_slots.clear();
        g_ui_tb_submitted_slots.clear();
    }
#endif
    return true;
}

nm_status_t LiveEngineHooks::send_live_chat_line(const char* text_utf8) {
    if (!text_utf8 || text_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    const std::vector<uint8_t> wire = encode_poe_chat_wire(text_utf8);
    // Chat lines require an active in-area InstanceClient (App+0x348); do not inject onto pre-area sockets.
    const nm_status_t st = write_socket_bytes_locked(build_id_, image_base_, wire.data(), wire.size(),
                                                     /*allow_pending=*/false);
    if (st == NM_OK) {
        logger_logf("INFO", "[NET] Sent C->S 0x15 chat line (%zu wire bytes)", wire.size());
    }
    return st;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::send_live_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) return NM_ERR_INVALID_ARG;
    if (length > NM_RULESET_MAX_PAYLOAD) return NM_ERR_PAYLOAD_TOO_LARGE;
    if (length > 0 && payload == nullptr) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    const std::vector<uint8_t> wire = encode_poe_ruleset_wire(ruleset_id, payload, length);
    const nm_status_t st = write_socket_bytes_locked(build_id_, image_base_, wire.data(), wire.size(),
                                                     /*allow_pending=*/true);
    if (st == NM_OK) {
        logger_logf("INFO", "[NET] Sent C->S 0x2ca ruleset=0x%02X (%u payload / %zu wire bytes)",
                    ruleset_id, length, wire.size());
    }
    return st;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::send_live_raw_packet(uint16_t opcode, const uint8_t* payload, uint32_t length) {
    if (length == 0 || payload == nullptr) return NM_ERR_INVALID_ARG;
    if (length > 65536u) return NM_ERR_PAYLOAD_TOO_LARGE;
#if defined(_WIN32)
    const std::vector<uint8_t> wire = encode_poe_raw_wire(opcode, payload, length);
    const nm_status_t st = write_socket_bytes_locked(build_id_, image_base_, wire.data(), wire.size(),
                                                     /*allow_pending=*/true);
    if (st == NM_OK) {
        logger_logf("INFO", "[NET] Sent C->S raw opcode=0x%04X (%u payload / %zu wire bytes)",
                    opcode, length, wire.size());
    }
    return st;
#else
    (void)opcode;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::stream_read(void* stream_handle, void* dst, uint64_t length) {
    if (!stream_handle || (length > 0 && !dst)) return NM_ERR_INVALID_ARG;
    if (length == 0) return NM_OK;

    // Check synthetic in-memory stream first (used by nm_dispatch_opcode_rx & tests).
    uint64_t maybe_magic = 0;
    std::memcpy(&maybe_magic, stream_handle, sizeof(maybe_magic));
    if (maybe_magic == 0x4E4D53545245414Dull) {
        auto* ss = static_cast<SyntheticPacketStream*>(stream_handle);
        if (ss->cursor > ss->size || length > (ss->size - ss->cursor)) {
            return NM_ERR_BUFFER_TOO_SMALL;
        }
        if (ss->data == nullptr) return NM_ERR_INVALID_ARG;
        std::memcpy(dst, ss->data + ss->cursor, static_cast<size_t>(length));
        ss->cursor += length;
        return NM_OK;
    }

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_read = find_symbol(build_id_, "network.stream_reader");
    if (!sym_read || sym_read->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct StreamCtx {
        void*    stream;
        void*    dst;
        uint64_t len;
        uint64_t fn_addr;
    } ctx{stream_handle, dst, length, image_base_ + sym_read->rva};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<StreamCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->stream) + 0x252, 1)) return -1;
        using StreamReadFn = void*(NM_CALL*)(void*, void*, uint64_t);
        reinterpret_cast<StreamReadFn>(static_cast<uintptr_t>(c->fn_addr))(c->stream, c->dst, c->len);
        const uint8_t err = *reinterpret_cast<const uint8_t*>(static_cast<const uint8_t*>(c->stream) + 0x252);
        return (err == 0) ? 0 : -2;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_BUFFER_TOO_SMALL;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::files_read_stock(
    const char*          virtual_path_utf8,
    OverlayAndChannels&  overlay,
    const GameAllocator& allocator,
    uint8_t**            out_data,
    size_t*              out_size) {
    if (!virtual_path_utf8 || virtual_path_utf8[0] == '\0' || !out_data || !out_size) {
        return NM_ERR_INVALID_ARG;
    }
    *out_data = nullptr;
    *out_size = 0;

#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_hash_reg = find_symbol(build_id_, "files.hash_and_register_path");
    const EmbeddedSymbol* sym_holder   = find_symbol(build_id_, "files.filesystem_holder_get");
    const EmbeddedSymbol* sym_read     = find_symbol(build_id_, "files.read_whole_file");
    const EmbeddedSymbol* sym_str_dtor = find_symbol(build_id_, "runtime.string_destroy");
    if (!sym_hash_reg || !sym_holder || !sym_read ||
        sym_hash_reg->rva == 0 || sym_holder->rva == 0 || sym_read->rva == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    const std::string norm = OverlayAndChannels::normalize_virtual_path(virtual_path_utf8);
    if (norm.empty()) return NM_ERR_INVALID_ARG;

    auto orig_read = g_orig_fs_read_whole.load();
    const uint64_t read_addr = orig_read
                                   ? static_cast<uint64_t>(reinterpret_cast<uintptr_t>(orig_read))
                                   : (image_base_ + sym_read->rva);

    struct ReadStockCtx {
        uint64_t             hash_reg_addr;
        uint64_t             holder_addr;
        uint64_t             read_addr;
        uint64_t             str_dtor_addr;
        std::wstring         wide_path;
        OverlayAndChannels*  overlay;
        const GameAllocator* allocator;
        uint8_t*             out_buf = nullptr;
        size_t               out_len = 0;
    } ctx{
        image_base_ + sym_hash_reg->rva,
        image_base_ + sym_holder->rva,
        read_addr,
        (sym_str_dtor && sym_str_dtor->rva) ? (image_base_ + sym_str_dtor->rva) : 0ull,
        utf8_to_wide_hooks(norm.c_str()),
        &overlay,
        &allocator,
        nullptr,
        0,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReadStockCtx*>(raw);
        ScopedFsReentrancyGuard guard;

        using HashRegFn   = uint64_t*(NM_CALL*)(uint64_t*, const WStringView*);
        using HolderGetFn = void*(NM_CALL*)();
        using StrDtorFn   = void(NM_CALL*)(void*);

        auto hash_reg   = reinterpret_cast<HashRegFn>(static_cast<uintptr_t>(c->hash_reg_addr));
        auto holder_get = reinterpret_cast<HolderGetFn>(static_cast<uintptr_t>(c->holder_addr));
        auto read_whole = reinterpret_cast<FsReadWholeFn>(static_cast<uintptr_t>(c->read_addr));
        auto str_dtor   = c->str_dtor_addr
                              ? reinterpret_cast<StrDtorFn>(static_cast<uintptr_t>(c->str_dtor_addr))
                              : nullptr;

        WStringView wv{c->wide_path.c_str(), static_cast<uint64_t>(c->wide_path.size())};
        uint64_t path_hash = 0;
        hash_reg(&path_hash, &wv);
        if (path_hash == 0) return -1;

        void* holder = holder_get();
        if (!holder || !ptr_readable_cached(static_cast<const uint8_t*>(holder) + 0x08, sizeof(void*))) return -2;
        void* fs = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(holder) + 0x08);
        if (!fs) return -3;

        FsReadResult res{};
        std::memset(&res, 0, sizeof(res));
        res.err_cap = 15;
        read_whole(fs, &res, &path_hash);

        if (res.ok != 0 && res.begin != nullptr && res.end >= res.begin) {
            const size_t len = static_cast<size_t>(res.end - res.begin);
            c->out_buf = c->overlay->allocate_owned_buffer_copy(res.begin, len);
            c->out_len = len;

            size_t align = 16;
            if (ptr_readable_cached(res.begin - sizeof(nm_game_alloc_header_t), sizeof(nm_game_alloc_header_t))) {
                const auto* hdr = reinterpret_cast<const nm_game_alloc_header_t*>(
                    res.begin - sizeof(nm_game_alloc_header_t));
                if (hdr->log2_align >= 4 && hdr->log2_align <= 12) {
                    align = size_t{1} << hdr->log2_align;
                }
            }
            (void)c->allocator->free(res.begin, align);
            if (str_dtor && res.err_cap > 15) {
                str_dtor(res.err_buf);
            }
            return 0;
        }

        if (str_dtor && res.err_cap > 15) {
            str_dtor(res.err_buf);
        }
        return -4;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -4) return NM_ERR_SYMBOL_NOT_FOUND;
    if (rc != 0 || !ctx.out_buf) return NM_ERR_GAME_EXCEPTION;
    *out_data = ctx.out_buf;
    *out_size = ctx.out_len;
    return NM_OK;
#else
    (void)overlay;
    (void)allocator;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

namespace {

constexpr size_t kOodleScratchBytes = 4u * 1024u * 1024u;
constexpr size_t kOodleMaxIdleScratch = 4;
// Kraken-family decoders may write up to 64 bytes past rawLen; the decoder writes into a
// padded native buffer and only raw_len bytes reach the caller.
constexpr size_t kOodleOutputSlack = 64;
std::mutex                              g_oodle_scratch_mutex;
std::vector<std::unique_ptr<uint8_t[]>> g_oodle_scratch_pool; // idle buffers, at most kOodleMaxIdleScratch
std::atomic<bool>                       g_oodle_faulted{false}; // a decoder fault disables the API for the process

class OodleScratchLease {
public:
    OodleScratchLease() {
        {
            std::lock_guard<std::mutex> lock(g_oodle_scratch_mutex);
            if (!g_oodle_scratch_pool.empty()) {
                buf_ = std::move(g_oodle_scratch_pool.back());
                g_oodle_scratch_pool.pop_back();
            }
        }
        if (!buf_) buf_.reset(new (std::nothrow) uint8_t[kOodleScratchBytes]);
    }
    ~OodleScratchLease() {
        if (!buf_) return;
        try {
            std::lock_guard<std::mutex> lock(g_oodle_scratch_mutex);
            if (g_oodle_scratch_pool.size() < kOodleMaxIdleScratch) g_oodle_scratch_pool.push_back(std::move(buf_));
        } catch (...) {
            // Never terminate the client over a pool; buf_ is freed instead.
        }
    }
    OodleScratchLease(const OodleScratchLease&) = delete;
    OodleScratchLease& operator=(const OodleScratchLease&) = delete;
    uint8_t* get() const noexcept { return buf_.get(); }

private:
    std::unique_ptr<uint8_t[]> buf_;
};

nm_status_t validate_oodle_args(
    const uint8_t* compressed,
    size_t         compressed_len,
    const uint8_t* out_raw,
    size_t         raw_len) {
    if (!compressed || !out_raw || compressed_len == 0 || raw_len == 0) return NM_ERR_INVALID_ARG;
    if (compressed_len > NM_OODLE_MAX_DECOMPRESSED_BYTES || raw_len > NM_OODLE_MAX_DECOMPRESSED_BYTES) {
        return NM_ERR_PAYLOAD_TOO_LARGE;
    }
    return NM_OK;
}

} // namespace

nm_status_t oodle_decompress_guarded(
    uint64_t       decoder_address,
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len) {
    const nm_status_t arg_st = validate_oodle_args(compressed, compressed_len, out_raw, raw_len);
    if (arg_st != NM_OK) return arg_st;
    if (decoder_address == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    // Decoder scratch handed to the game's decoder (it works per 256 KiB block, so this
    // does not grow with raw_len). Borrowed from a pool so concurrent callers never share one.
    OodleScratchLease scratch;
    if (!scratch.get()) return NM_ERR_ALLOC_FAILED;
    std::unique_ptr<uint8_t[]> padded(new (std::nothrow) uint8_t[raw_len + kOodleOutputSlack]);
    if (!padded) return NM_ERR_ALLOC_FAILED;

    struct OodleCtx {
        uint64_t       fn_addr;
        const uint8_t* src;
        int64_t        src_len;
        uint8_t*       dst;
        int64_t        dst_len;
        uint8_t*       mem;
        int64_t        mem_len;
    } ctx{decoder_address, compressed, static_cast<int64_t>(compressed_len), padded.get(),
          static_cast<int64_t>(raw_len), scratch.get(), static_cast<int64_t>(kOodleScratchBytes)};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<OodleCtx*>(raw);
        // OodleLZ_Decompress(compBuf, compLen, rawBuf, rawLen, fuzzSafe, checkCRC, verbosity,
        //                    decBufBase, decBufSize, fpCallback, callbackUserData,
        //                    decoderMemory, decoderMemorySize, threadPhase)
        using OodleFn = int64_t(NM_CALL*)(const void*, int64_t, void*, int64_t, int32_t, int32_t, int32_t,
                                          void*, int64_t, void*, void*, void*, int64_t, int32_t);
        return reinterpret_cast<OodleFn>(static_cast<uintptr_t>(c->fn_addr))(
            c->src, c->src_len, c->dst, c->dst_len, 1 /*fuzz safe*/, 0, 0,
            nullptr, 0, nullptr, nullptr, c->mem, c->mem_len, 3 /*all thread phases*/);
    };

    int64_t written = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &written, &ex);
    if (st != NM_OK) {
        logger_logf("WARN", "[FILES] oodle_decompress faulted (0x%08X at 0x%llx): %s",
                    ex.exception_code, static_cast<unsigned long long>(ex.exception_address), ex.message);
        return st;
    }
    if (written != static_cast<int64_t>(raw_len)) return NM_ERR_INVALID_DATA;
    std::memcpy(out_raw, padded.get(), raw_len);
    return NM_OK;
}

nm_status_t oodle_decompress_latched(
    uint64_t       decoder_address,
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len) {
    // The decoder runs fuzz-safe, so a fault means it is not what we verified: stop using it.
    if (g_oodle_faulted.load(std::memory_order_acquire)) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const nm_status_t st = oodle_decompress_guarded(decoder_address, compressed, compressed_len, out_raw, raw_len);
    if (st == NM_ERR_GAME_EXCEPTION) g_oodle_faulted.store(true, std::memory_order_release);
    return st;
}

void oodle_reset_fault_latch_for_tests() noexcept {
    g_oodle_faulted.store(false, std::memory_order_release);
}

nm_status_t LiveEngineHooks::files_oodle_decompress(
    const uint8_t* compressed,
    size_t         compressed_len,
    uint8_t*       out_raw,
    size_t         raw_len) {
    const nm_status_t arg_st = validate_oodle_args(compressed, compressed_len, out_raw, raw_len);
    if (arg_st != NM_OK) return arg_st;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym = find_symbol(build_id_, "files.oodle_decompress");
    if (!sym || sym->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    const uint64_t addr = image_base_ + sym->rva;
    if (sym->expected_bytes_hex && verify_memory_bytes(addr, sym->expected_bytes_hex) != NM_OK) {
        return NM_ERR_BYTE_MISMATCH;
    }
    return oodle_decompress_latched(addr, compressed, compressed_len, out_raw, raw_len);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

namespace {
thread_local bool g_in_pass_a_frame_tick = false;

bool ends_with_sv(std::string_view s, std::string_view suffix) noexcept {
    return s.size() >= suffix.size() &&
           s.compare(s.size() - suffix.size(), suffix.size(), suffix) == 0;
}

bool starts_with_sv(std::string_view s, std::string_view prefix) noexcept {
    return s.size() >= prefix.size() && s.compare(0, prefix.size(), prefix) == 0;
}
bool is_ascii_ws(unsigned char c) noexcept {
    return c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\v' || c == '\f';
}
} // namespace

void LiveEngineHooks::set_in_pass_a_frame_tick(bool active) noexcept {
    g_in_pass_a_frame_tick = active;
}

bool LiveEngineHooks::in_pass_a_frame_tick() noexcept {
    return g_in_pass_a_frame_tick;
}

bool LiveEngineHooks::path_triggers_hot_reload_all(std::string_view normalized_path) noexcept {
    // Disassembly of files.hot_reload_invalidate_ext (0x1010560) calls files.hot_reload_all (0x1011270) at:
    //   0x141010e92 (.ffx), 0x141010ef2 (.inc), and 0x141010f6e (Shaders/Include/*.hlsl).
    // Fail closed by checking BOTH the trimmed/lowercased/slash-folded non-collapsed path (matching raw
    // prefix/suffix checks in 0x1010560) AND the '..'-collapsed canonical path so direct nm_files_invalidate
    // callers cannot bypass the pass_a deadlock guard with '..' segments.
    try {
        size_t start = 0;
        size_t end = normalized_path.size();
        while (start < end && is_ascii_ws(static_cast<unsigned char>(normalized_path[start]))) {
            ++start;
        }
        while (end > start && is_ascii_ws(static_cast<unsigned char>(normalized_path[end - 1]))) {
            --end;
        }

        std::string folded;
        folded.reserve(end - start);
        std::vector<std::string> segments;
        size_t pos = start;
        while (pos < end) {
            while (pos < end && (normalized_path[pos] == '/' || normalized_path[pos] == '\\')) {
                ++pos;
            }
            if (pos >= end) break;
            size_t seg_end = pos;
            while (seg_end < end && normalized_path[seg_end] != '/' && normalized_path[seg_end] != '\\') {
                ++seg_end;
            }

            std::string seg;
            seg.reserve(seg_end - pos);
            for (size_t i = pos; i < seg_end; ++i) {
                unsigned char ch = static_cast<unsigned char>(normalized_path[i]);
                if (ch >= 'A' && ch <= 'Z') {
                    ch = static_cast<unsigned char>(ch + ('a' - 'A'));
                }
                seg.push_back(static_cast<char>(ch));
            }

            if (!folded.empty()) folded.push_back('/');
            folded.append(seg);

            if (seg == ".") {
                // Skip no-op current-directory segment.
            } else if (seg == "..") {
                if (!segments.empty()) {
                    segments.pop_back();
                }
            } else if (!seg.empty()) {
                segments.push_back(std::move(seg));
            }
            pos = seg_end;
        }

        auto matches_trigger = [](std::string_view p) noexcept -> bool {
            if (ends_with_sv(p, ".ffx") || ends_with_sv(p, ".inc")) {
                return true;
            }
            if (ends_with_sv(p, ".hlsl") && starts_with_sv(p, "shaders/include/")) {
                return true;
            }
            return false;
        };

        if (matches_trigger(folded)) {
            return true;
        }
        if (segments.empty()) {
            return false;
        }

        std::string canonical;
        canonical.reserve(folded.size());
        for (size_t i = 0; i < segments.size(); ++i) {
            if (i > 0) canonical.push_back('/');
            canonical.append(segments[i]);
        }

        return matches_trigger(canonical);
    } catch (...) {
        // Fail closed under OOM so pass_a cannot enter a JobSystem self-deadlock.
        return true;
    }
}

nm_status_t LiveEngineHooks::files_invalidate(const char* virtual_path_utf8) {
    if (!virtual_path_utf8 || virtual_path_utf8[0] == '\0') return NM_ERR_INVALID_ARG;
    const std::string norm = OverlayAndChannels::normalize_virtual_path(virtual_path_utf8);
    if (in_pass_a_frame_tick() && path_triggers_hot_reload_all(norm)) {
        logger_logf("WARN",
                    "[FILES] Refusing files_invalidate('%s') inside pass_a frame job: "
                    "0x1010560 dispatches to files.hot_reload_all (0x1011270), which spins on JobSystem::in_flight_jobs == 0",
                    norm.c_str());
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_mgr = find_symbol(build_id_, "files.hot_reload_singleton");
    const EmbeddedSymbol* sym_inv = find_symbol(build_id_, "files.hot_reload_invalidate_ext");
    if (!sym_mgr || !sym_inv || sym_mgr->rva == 0 || sym_inv->rva == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    struct InvCtx {
        uint64_t     mgr_addr;
        uint64_t     inv_addr;
        std::wstring wide_path;
    } ctx{
        image_base_ + sym_mgr->rva,
        image_base_ + sym_inv->rva,
        utf8_to_wide_hooks(norm.c_str()),
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<InvCtx*>(raw);
        using GetMgrFn = void*(NM_CALL*)();
        using InvalFn  = void(NM_CALL*)(void*, const WStringView*);
        void* mgr = reinterpret_cast<GetMgrFn>(static_cast<uintptr_t>(c->mgr_addr))();
        if (!mgr) return -1;
        WStringView wv{c->wide_path.c_str(), static_cast<uint64_t>(c->wide_path.size())};
        reinterpret_cast<InvalFn>(static_cast<uintptr_t>(c->inv_addr))(mgr, &wv);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::files_hot_reload_all() {
    if (in_pass_a_frame_tick()) {
        logger_logf("WARN",
                    "[FILES] Refusing files_hot_reload_all (0x1011270) inside pass_a frame job: "
                    "0x1011270 spins on JobSystem::in_flight_jobs (+0x5f8) == 0, which self-deadlocks inside a JobSystem job");
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_all = find_symbol(build_id_, "files.hot_reload_all");
    if (!sym_all || sym_all->rva == 0) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    struct ReloadAllCtx {
        uint64_t    all_addr;
        const char* all_bytes;
    } ctx{image_base_ + sym_all->rva, sym_all->expected_bytes_hex};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReloadAllCtx*>(raw);
        if (c->all_bytes && verify_memory_bytes(c->all_addr, c->all_bytes) != NM_OK) {
            return -2;
        }
        // Disassembly of 0x141011270 confirms 0 arguments (callers at 0x141010e92/ef2/f6e do not pass rcx).
        using ReloadAllFn = void(NM_CALL*)();
        reinterpret_cast<ReloadAllFn>(static_cast<uintptr_t>(c->all_addr))();
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_BYTE_MISMATCH;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::get_active_connection_token(uint64_t* out_token) const {
    if (!out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
#if defined(_WIN32)
    // Polled every frame: read inside invoke_guarded with the cached readable check, since an uncached VirtualQuery
    // costs 0.3-0.6 ms in the game (several per poll).
    struct TokenCtx {
        nm_build_id_t build_id;
        uint64_t      image_base;
        void*         instance;
        void*         sock;
        uint64_t      connect_stamp;
    } ctx{build_id_, image_base_, nullptr, nullptr, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<TokenCtx*>(raw);
        if (!resolve_live_connection_ptrs(c->build_id, c->image_base, &c->instance, &c->sock, &c->connect_stamp,
                                          /*allow_pending=*/true, ptr_readable_cached) ||
            !c->instance || !c->sock) {
            return -1;
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &ctx, &rc, &ex) != NM_OK || rc != 0) {
        return NM_OK;
    }
    *out_token = compute_live_connection_token(ctx.instance, ctx.sock, ctx.connect_stamp);
    return NM_OK;
#else
    return NM_OK;
#endif
}

nm_status_t LiveEngineHooks::ui_get_root(void** out_root) {
    if (!out_root) return NM_ERR_INVALID_ARG;
    *out_root = nullptr;
#if defined(_WIN32)
    *out_root = g_captured_ui_root.load(std::memory_order_acquire);
    return (*out_root != nullptr) ? NM_OK : NM_ERR_NOT_INITIALIZED;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_create_window_in_parent(void* parent_control, const char* virtual_path_utf8, const char* root_ids_utf8,
                                                        void** out_control) {
    if (!parent_control || !virtual_path_utf8 || virtual_path_utf8[0] == '\0' || !out_control) return NM_ERR_INVALID_ARG;
    *out_control = nullptr;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }

    void* root = g_captured_ui_root.load(std::memory_order_acquire);
    const std::string normalized_key = OverlayAndChannels::normalize_virtual_path(virtual_path_utf8);
    const UiWindowCacheKey cache_key{parent_control, normalized_key};

    // Top-level ids of the .ui as the host read them; unknown (null, or an empty id) mounts unchecked, as before.
    std::vector<std::wstring> root_ids;
    const bool ids_known = root_ids_utf8 != nullptr && ui_split_root_ids(utf8_to_wide_hooks(root_ids_utf8), root_ids);

    {
        std::lock_guard<std::mutex> lock(g_ui_windows_mutex);
        if (root != nullptr && g_ui_windows_root != root) {
            // A new UI root (an area change, or a transient unparented Control::Load during area load): prune entries
            // that are no longer attached, but KEEP every entry still attached to its parent, whichever parent that is.
            // Dropping a live entry lets the next mount load an already mounted .ui into the same parent again
            // (duplicate id -> the game deletes all of the parent's children). Button and checkbox handlers stay
            // (subscribing checks whether a kept one is still in its control's event list). Text box handlers are
            // keyed by address alone, so, as before, clear them unless a cached window under `parent_control` is still live.
            g_ui_windows_root = root;
            bool kept = false;
            struct PruneEntryCtx {
                nm_build_id_t       build_id;
                void*               entry_parent;
                void*               control;
                const std::wstring* id;
                bool                alive;
            };
            auto prune_entry_fn = [](void* raw) -> int64_t {
                auto* c = static_cast<PruneEntryCtx*>(raw);
                const bool attached = c->control &&
                                      is_control_in_parent_children(c->build_id, c->entry_parent, c->control) &&
                                      is_ptr_readable(c->control, 0x200);
                const bool id_ok = c->id->empty() ||
                                   (attached && control_id_equals(c->build_id, c->control, c->id->c_str(), c->id->size()));
                c->alive = attached && id_ok;
                return 0;
            };
            for (auto it = g_ui_loaded_windows.begin(); it != g_ui_loaded_windows.end();) {
                PruneEntryCtx entry_ctx{build_id_, it->first.parent, it->second.control, &it->second.id, false};
                int64_t prune_rc = 0;
                nm_exception_info_t prune_ex{};
                const nm_status_t prune_st = invoke_guarded(prune_entry_fn, &entry_ctx, &prune_rc, &prune_ex);
                if (prune_st == NM_OK && entry_ctx.alive) {
                    if (it->first.parent == parent_control) kept = true;
                    ++it;
                } else {
                    if (prune_st != NM_OK) {
                        // Other parents may be freed HUDs; guard per-entry so one faulting dead parent only drops its
                        // own stale entry and does not evict still-live windows on other parents.
                        logger_logf("WARN", "[UI] Could not check cached window '%s' under parent %p on UI root change (ex=0x%08X); dropping entry",
                                    it->first.path.c_str(), it->first.parent, static_cast<unsigned>(prune_ex.exception_code));
                    }
                    it = g_ui_loaded_windows.erase(it);
                }
            }
            if (!kept) {
                std::lock_guard<std::mutex> hlock(g_ui_handlers_mutex);
                for (auto* slots : {&g_ui_tb_changed_slots, &g_ui_tb_submitted_slots}) {
                    for (auto& [control, rec] : *slots) {
                        if (rec) {
                            rec->cb = nullptr;
                            rec->user_data = nullptr;
                            g_ui_token_map.erase(rec->token);
                        }
                    }
                    slots->clear();
                }
            }
        }
        auto it = g_ui_loaded_windows.find(cache_key);
        if (it != g_ui_loaded_windows.end() && it->second.control != nullptr) {
            // A cached control still attached to this parent is the window LECE loaded here only if it still has the id
            // it had right after that load: the parent and the control may both be new objects at freed addresses (an
            // area change). Same id -> reuse it. Another id -> the address was reused: drop the entry and let the
            // duplicate-id check below decide.
            void* control = it->second.control;
            struct AttachedCtx { nm_build_id_t build_id; void* parent; void* control; const std::wstring* id; bool attached; bool id_ok; } att{
                build_id_, parent_control, control, &it->second.id, false, false};
            auto attached_fn = [](void* raw) -> int64_t {
                auto* c = static_cast<AttachedCtx*>(raw);
                c->attached = is_control_in_parent_children(c->build_id, c->parent, c->control) && is_ptr_readable(c->control, 0x200);
                c->id_ok = c->id->empty() || (c->attached && control_id_equals(c->build_id, c->control, c->id->c_str(), c->id->size()));
                return 0;
            };
            int64_t att_rc = 0;
            nm_exception_info_t att_ex{};
            const bool att_read = invoke_guarded(attached_fn, &att, &att_rc, &att_ex) == NM_OK;
            if (att_read && att.attached && att.id_ok) {
                *out_control = control;
                (void)ui_set_visible(control, 1);
                logger_logf("INFO", "[UI] Reused existing native window '%s' (parent=%p, control=%p)",
                            virtual_path_utf8, parent_control, control);
                return NM_OK;
            }
            if (att_read && att.attached) {
                logger_logf("INFO", "[UI] Cached native window '%s' (%p) under parent %p is now another control (its id changed); "
                                    "checking the parent's children before loading",
                            virtual_path_utf8, control, parent_control);
            } else if (att_read) {
                logger_logf("INFO", "[UI] Cached native window '%s' (%p) no longer attached to parent %p; reloading fresh",
                            virtual_path_utf8, control, parent_control);
            } else {
                logger_logf("WARN", "[UI] Could not check cached native window '%s' (%p) under parent %p (ex=0x%08X); "
                                    "checking the parent's children",
                            virtual_path_utf8, control, parent_control, static_cast<unsigned>(att_ex.exception_code));
            }
            g_ui_loaded_windows.erase(it);
        }
    }

    // Control::Load over an id the parent already has makes the game delete *every* child of the parent and throw
    // (with InGameUI as the parent that is the whole HUD, and the game then crashes on its cached HUD pointers).
    if (ids_known) {
        // Log each refusal once per (UI root, parent, path): a caller retrying every tick must not flood the log, and a
        // HUD reallocated at the same address after an area change still gets its line.
        // shortcut: the set only grows (one entry per refused root, parent and path), fine at refusal rates.
        auto first_refusal = [&](char reason) {
            static std::mutex refused_mutex;
            static std::unordered_set<std::string> refused;
            std::lock_guard<std::mutex> rlock(refused_mutex);
            return refused.insert(reason + std::to_string(reinterpret_cast<uintptr_t>(root)) + '|' +
                                  std::to_string(reinterpret_cast<uintptr_t>(parent_control)) + '|' + normalized_key).second;
        };
        struct DupCtx {
            nm_build_id_t                    build_id;
            void*                            parent;
            const std::vector<std::wstring>* ids;
            size_t                           found_index;
            void*                            found;
        } dup{build_id_, parent_control, &root_ids, 0, nullptr};
        auto dup_fn = [](void* raw) -> int64_t {
            auto* c = static_cast<DupCtx*>(raw);
            for (size_t i = 0; i < c->ids->size() && !c->found; ++i) {
                c->found = find_direct_child_by_id(c->build_id, c->parent, (*c->ids)[i]);
                c->found_index = i;
            }
            return 0;
        };
        int64_t dup_rc = 0;
        nm_exception_info_t dup_ex{};
        if (invoke_guarded(dup_fn, &dup, &dup_rc, &dup_ex) != NM_OK) {
            if (first_refusal('x')) {
                logger_logf("ERROR", "[UI] Not loading '%s' into %p: could not read the parent's children (ex=0x%08X)",
                            virtual_path_utf8, parent_control, dup_ex.exception_code);
            }
            return NM_ERR_GAME_EXCEPTION;
        }
        // Any control there with one of the ids is refused: LECE's own windows for this parent were handled by the
        // cache above, so it is a stock control, another window's control, or a window LECE lost track of.
        if (dup.found) {
            if (first_refusal('r')) {
                const std::wstring& id = root_ids[dup.found_index];
                logger_logf("ERROR", "[UI] Not loading '%s' into %p: a control with id '%s' already exists there, and loading over it "
                            "would make the game delete every child of %p",
                            virtual_path_utf8, parent_control, wview_to_utf8(id.c_str(), id.size()).c_str(), parent_control);
            }
            return NM_ERR_ALREADY_EXISTS;
        }
    }

    const EmbeddedSymbol* sym_load    = find_symbol(build_id_, "ui.control_load");
    const EmbeddedSymbol* sym_assign  = find_symbol(build_id_, "runtime.wstring_assign");
    const EmbeddedSymbol* sym_destroy = find_symbol(build_id_, "runtime.wstring_destroy");
    if (!sym_load || !sym_assign) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    struct CreateWinCtx {
        void*        parent;
        uint64_t     load_addr;
        uint64_t     assign_addr;
        uint64_t     destroy_addr;
        size_t       children_begin_off;
        size_t       children_end_off;
        std::wstring wide_path;
        void*        created = nullptr;
    } ctx{
        parent_control,
        image_base_ + sym_load->rva,
        image_base_ + sym_assign->rva,
        (sym_destroy && sym_destroy->rva) ? (image_base_ + sym_destroy->rva) : 0ull,
        resolve_offset_or(build_id_, "ui.control.children_begin", 0xC0u),
        resolve_offset_or(build_id_, "ui.control.children_end", 0xC8u),
        utf8_to_wide_hooks(virtual_path_utf8),
        nullptr,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<CreateWinCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->parent) + c->children_begin_off, sizeof(void*)) ||
            !ptr_readable_cached(static_cast<const uint8_t*>(c->parent) + c->children_end_off, sizeof(void*))) {
            return -1;
        }
        using LoadFn    = void(NM_CALL*)(void*, const void*);
        using AssignFn  = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        using DestroyFn = void(NM_CALL*)(void*);

        auto load_fn    = reinterpret_cast<LoadFn>(static_cast<uintptr_t>(c->load_addr));
        auto assign_fn  = reinterpret_cast<AssignFn>(static_cast<uintptr_t>(c->assign_addr));
        auto destroy_fn = c->destroy_addr
                              ? reinterpret_cast<DestroyFn>(static_cast<uintptr_t>(c->destroy_addr))
                              : nullptr;

        auto* parent_bytes = static_cast<uint8_t*>(c->parent);
        auto* old_begin = *reinterpret_cast<uint8_t**>(parent_bytes + c->children_begin_off);
        auto* old_end   = *reinterpret_cast<uint8_t**>(parent_bytes + c->children_end_off);
        const size_t old_count = (old_end >= old_begin) ? static_cast<size_t>(old_end - old_begin) / sizeof(void*) : 0u;

        MsvcWString ws{};
        std::memset(&ws, 0, sizeof(ws));
        ws.cap = 7;
        assign_fn(&ws, c->wide_path.c_str(), static_cast<uint64_t>(c->wide_path.size()));
        load_fn(c->parent, &ws);
        if (destroy_fn) {
            destroy_fn(&ws);
        }

        auto* new_begin = *reinterpret_cast<uint8_t**>(parent_bytes + c->children_begin_off);
        auto* new_end   = *reinterpret_cast<uint8_t**>(parent_bytes + c->children_end_off);
        const size_t new_count = (new_end >= new_begin) ? static_cast<size_t>(new_end - new_begin) / sizeof(void*) : 0u;
        if (new_count > old_count && new_end != nullptr) {
            c->created = *(reinterpret_cast<void**>(new_end) - 1);
            return 0;
        }
        return -2;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0 || !ctx.created) {
        logger_logf("ERROR", "[UI] ui_create_window('%s') failed (st=%d, rc=%lld, ex=0x%08X addr=0x%llX '%s')",
                    virtual_path_utf8, static_cast<int>(st), static_cast<long long>(rc), ex.exception_code,
                    static_cast<unsigned long long>(ex.exception_address), ex.message);
        return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    }

    // The window's id as loaded, for the address-reuse check on later mounts. A fault here leaves it empty (no check).
    struct IdCtx { nm_build_id_t build_id; void* control; std::wstring id; } id_ctx{build_id_, ctx.created, {}};
    auto id_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<IdCtx*>(raw);
        c->id = read_control_id(c->build_id, c->control);
        return 0;
    };
    int64_t id_rc = 0;
    nm_exception_info_t id_ex{};
    if (invoke_guarded(id_fn, &id_ctx, &id_rc, &id_ex) != NM_OK) id_ctx.id.clear();

    {
        std::lock_guard<std::mutex> lock(g_ui_windows_mutex);
        if (root != nullptr) g_ui_windows_root = root;
        g_ui_loaded_windows[cache_key] = UiLoadedWindow{ctx.created, std::move(id_ctx.id)};
    }

    *out_control = ctx.created;
    logger_logf("INFO", "[UI] Loaded native window '%s' onto parent=%p (control=%p)", virtual_path_utf8, parent_control, ctx.created);
    return NM_OK;
#else
    (void)root_ids_utf8;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_create_window(const char* virtual_path_utf8, void** out_control) {
    return ui_create_window_with_ids(nullptr, virtual_path_utf8, nullptr, out_control);
}

nm_status_t LiveEngineHooks::ui_create_window_into(void* parent_control, const char* virtual_path_utf8, void** out_control) {
    return ui_create_window_in_parent(parent_control, virtual_path_utf8, nullptr, out_control);
}

nm_status_t LiveEngineHooks::ui_create_window_with_ids(void* parent_control, const char* virtual_path_utf8, const char* root_ids_utf8,
                                                       void** out_control) {
    if (parent_control) return ui_create_window_in_parent(parent_control, virtual_path_utf8, root_ids_utf8, out_control);
    if (!virtual_path_utf8 || virtual_path_utf8[0] == '\0' || !out_control) return NM_ERR_INVALID_ARG;
    *out_control = nullptr;
#if defined(_WIN32)
    void* root = g_captured_ui_root.load(std::memory_order_acquire);
    if (!root || build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) {
        return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    }
    return ui_create_window_in_parent(root, virtual_path_utf8, root_ids_utf8, out_control);
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_find_child(void* parent_control, const char* dot_path_utf8, void** out_child) {
    if (!parent_control || !dot_path_utf8 || dot_path_utf8[0] == '\0' || !out_child) return NM_ERR_INVALID_ARG;
    *out_child = nullptr;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_find = find_symbol(build_id_, "ui.find_child");
    if (!sym_find || sym_find->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct FindCtx {
        nm_build_id_t build_id;
        void*         parent;
        uint64_t      find_addr;
        size_t        children_off;
        std::wstring  wide_path;
        void*         found = nullptr;
    } ctx{
        build_id_,
        parent_control,
        image_base_ + sym_find->rva,
        resolve_offset_or(build_id_, "ui.control.children_container", 0xB8u),
        utf8_to_wide_hooks(dot_path_utf8),
        nullptr,
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<FindCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->parent) + c->children_off, 0x18)) return -1;
        using FindFn = void*(NM_CALL*)(void*, const WStringView*);
        auto find_fn = reinterpret_cast<FindFn>(static_cast<uintptr_t>(c->find_addr));
        WStringView wv{c->wide_path.c_str(), static_cast<uint64_t>(c->wide_path.size())};
        c->found = find_fn(static_cast<uint8_t*>(c->parent) + c->children_off, &wv);
        if (!c->found) {
            c->found = find_child_fallback_dot_path(c->build_id, c->parent, c->wide_path);
        }
        return 0;
    };

    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, nullptr, &ex);
    if (st != NM_OK) return st;
    *out_child = ctx.found;
    return ctx.found ? NM_OK : NM_ERR_SYMBOL_NOT_FOUND;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_set_visible(void* control, int32_t visible) {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_vis = find_symbol(build_id_, "ui.set_visible");
    if (!sym_vis || sym_vis->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct VisCtx {
        void*    control;
        uint8_t  vis;
        uint64_t fn_addr;
    } ctx{control, static_cast<uint8_t>(visible ? 1 : 0), image_base_ + sym_vis->rva};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<VisCtx*>(raw);
        if (!ptr_readable_cached(c->control, 0x1F0)) return -1;
        using SetVisFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<SetVisFn>(static_cast<uintptr_t>(c->fn_addr))(c->control, c->vis);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    (void)visible;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_set_text(void* control, const char* text_utf8, int32_t is_button) {
    if (!control || !text_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_assign = find_symbol(build_id_, "runtime.wstring_assign");
    if (!sym_assign || sym_assign->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const EmbeddedSymbol* sym_btn_vt = find_symbol(build_id_, "ui.vtable_button");
    const EmbeddedSymbol* sym_lbl_vt = find_symbol(build_id_, "ui.vtable_label");
    const uint64_t btn_vt_addr = (sym_btn_vt && sym_btn_vt->rva != 0) ? (image_base_ + sym_btn_vt->rva) : 0ull;
    const uint64_t lbl_vt_addr = (sym_lbl_vt && sym_lbl_vt->rva != 0) ? (image_base_ + sym_lbl_vt->rva) : 0ull;

    struct TextCtx {
        void*        control;
        size_t       iface_offset;
        size_t       btn_iface_off;
        size_t       lbl_iface_off;
        uint64_t     btn_vt_addr;
        uint64_t     lbl_vt_addr;
        uint64_t     assign_addr;
        std::wstring wide_text;
    } ctx{
        control,
        is_button
            ? resolve_offset_or(build_id_, "ui.button.caption_interface", 0x3F8u)
            : resolve_offset_or(build_id_, "ui.label.text_interface", 0x298u),
        resolve_offset_or(build_id_, "ui.button.caption_interface", 0x3F8u),
        resolve_offset_or(build_id_, "ui.label.text_interface", 0x298u),
        btn_vt_addr,
        lbl_vt_addr,
        image_base_ + sym_assign->rva,
        utf8_to_wide_hooks(text_utf8),
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<TextCtx*>(raw);
        if (!ptr_readable_cached(c->control, sizeof(void*))) return -1;

        // Auto-verify Button (+0x3F8, internal child Label at +0x408) vs Label (+0x298)
        // against the real 3.29.3d primary vtable so callers can never hit a wrong subobject offset.
        const uint64_t primary_vt = reinterpret_cast<uint64_t>(*reinterpret_cast<void* const*>(c->control));
        size_t offset = c->iface_offset;
        bool target_is_button = (offset == c->btn_iface_off);
        if (c->btn_vt_addr != 0 && primary_vt == c->btn_vt_addr) {
            offset = c->btn_iface_off;
            target_is_button = true;
        } else if (c->lbl_vt_addr != 0 && primary_vt == c->lbl_vt_addr) {
            offset = c->lbl_iface_off;
            target_is_button = false;
        }

        if (target_is_button) {
            if (!ptr_readable_cached(static_cast<const uint8_t*>(c->control) + c->btn_iface_off + 0x10, sizeof(void*))) return -2;
            void* inner_label = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(c->control) + c->btn_iface_off + 0x10);
            if (!inner_label) return -3;
        }

        void* sub = static_cast<uint8_t*>(c->control) + offset;
        if (!ptr_readable_cached(sub, sizeof(void*))) return -4;
        void** vtbl = *reinterpret_cast<void***>(sub);
        if (!vtbl || !ptr_readable_cached(vtbl, 3 * sizeof(void*)) || !vtbl[2]) return -5;

        using AssignFn  = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        using SetTextFn = void(NM_CALL*)(void*, const void*);
        auto assign_fn = reinterpret_cast<AssignFn>(static_cast<uintptr_t>(c->assign_addr));
        auto set_text  = reinterpret_cast<SetTextFn>(vtbl[2]);

        // Both Button::SetText (0x1418f4c70) and Label::SetText (0x1418c2c10) take std::wstring
        // by value and destroy the passed buffer via 0x140134500 on return.
        MsvcWString ws{};
        std::memset(&ws, 0, sizeof(ws));
        ws.cap = 7;
        assign_fn(&ws, c->wide_text.c_str(), static_cast<uint64_t>(c->wide_text.size()));
        set_text(sub, &ws);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        logger_logf("WARN", "[UI] ui_set_text(ctrl=%p, is_button=%d) failed (st=%d, rc=%lld, ex=0x%08X)",
                    control, is_button, static_cast<int>(st), static_cast<long long>(rc), ex.exception_code);
        return NM_ERR_GAME_EXCEPTION;
    }
    return NM_OK;
#else
    (void)is_button;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_subscribe_click(
    void*                  button_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    if (!button_control || !cb || !out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_get  = find_symbol(build_id_, "ui.event_list_get");
    const EmbeddedSymbol* sym_grow = find_symbol(build_id_, "ui.event_list_grow");
    if (!sym_get || !sym_grow || sym_get->rva == 0 || sym_grow->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    // Reuse existing handler slot for this native Button control so closing/reopening
    // a window never appends duplicate entries into PoE's button+0x2a0 event list!
    const UiClickHandlerRecord* held = held_ui_record(
        g_ui_button_slots, button_control, resolve_offset_or(build_id_, "ui.button.clicked_event", 0x2A0u), image_base_ + sym_get->rva);
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = g_ui_button_slots.find(button_control);
        if (it != g_ui_button_slots.end() && it->second != nullptr && held != it->second) {
            it->second->cb = nullptr;
            it->second->user_data = nullptr;
            g_ui_token_map.erase(it->second->token);
            g_ui_button_slots.erase(it);
        } else if (it != g_ui_button_slots.end() && it->second != nullptr) {
            UiClickHandlerRecord* existing = it->second;
            g_ui_token_map.erase(existing->token);
            existing->token = g_ui_next_token++;
            existing->cb = cb;
            existing->user_data = user_data;
            g_ui_token_map[existing->token] = existing;
            *out_token = existing->token;
            return NM_OK;
        }
    }

    UiClickHandlerRecord* rec;
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        rec = add_ui_handler_locked(button_control, cb, user_data);
    }

    struct SubCtx {
        void*                 button;
        UiClickHandlerRecord* rec;
        uint64_t              get_addr;
        uint64_t              grow_addr;
        size_t                clicked_event_off;
        UiEventListRef        shared{};
    } ctx{
        button_control,
        rec,
        image_base_ + sym_get->rva,
        image_base_ + sym_grow->rva,
        resolve_offset_or(build_id_, "ui.button.clicked_event", 0x2A0u),
    };

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<SubCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->button) + c->clicked_event_off, sizeof(void*))) return -2;
        using EventGetFn  = void*(NM_CALL*)(void*, void*, uint8_t);
        using EventGrowFn = void(NM_CALL*)(void*);
        using StepFn      = uint64_t(NM_CALL*)(void*);

        auto event_get  = reinterpret_cast<EventGetFn>(static_cast<uintptr_t>(c->get_addr));
        auto event_grow = reinterpret_cast<EventGrowFn>(static_cast<uintptr_t>(c->grow_addr));

        event_get(static_cast<uint8_t*>(c->button) + c->clicked_event_off, c->shared.pair, 1);
        auto* list = static_cast<uint8_t*>(c->shared.pair[0]);
        if (!list) return -1;

        auto* start = *reinterpret_cast<uint8_t**>(list + 8);
        auto* p = start;
        bool found_null = false;
        for (int n = 0; n < 256; ++n) {
            void* vt = *reinterpret_cast<void**>(p);
            if (!vt) {
                found_null = true;
                break;
            }
            if (vt == static_cast<void*>(g_ui_event_vtable)) {
                // A surviving control already has our entry from an earlier host.
                ui_event_id(p).store(c->rec->event_id, std::memory_order_release);
                return 0;
            }
            auto step_fn = reinterpret_cast<StepFn>(reinterpret_cast<void**>(vt)[1]);
            p += step_fn(p);
        }
        if (!found_null) return -3;

        const uint64_t cap = (start == (list + 0x10))
                                 ? 0x68ull
                                 : *reinterpret_cast<uint64_t*>(list + 0x10);
        if (static_cast<int64_t>(cap) - static_cast<int64_t>(p - start) < 0x18) {
            event_grow(list);
            auto* moved = *reinterpret_cast<uint8_t**>(list + 8);
            p = moved + (p - start);
            start = moved;
        }

        ui_event_id(p).store(c->rec->event_id, std::memory_order_release);
        *reinterpret_cast<void**>(p + 16) = nullptr;
        *reinterpret_cast<void**>(p) = static_cast<void*>(g_ui_event_vtable);
        return 0;
    };

    pin_self_module_for_live_hooks_once();
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        {
            std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
            rec->cb = nullptr;
            rec->user_data = nullptr;
        }
        if (st == NM_OK && rc == -3) {
            logger_logf("ERROR",
                        "[UI] ui_subscribe_click event list exceeded 256 entries for control %p",
                        button_control);
            return NM_ERR_QUEUE_FULL;
        }
        return NM_ERR_GAME_EXCEPTION;
    }

    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        g_ui_button_slots[button_control] = rec;
        g_ui_token_map[rec->token] = rec;
    }

    *out_token = rec->token;
    return NM_OK;
#else
    (void)user_data;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_get_rect(void* control, float* out_x, float* out_y, float* out_w, float* out_h) {
    if (!control || !out_x || !out_y || !out_w || !out_h) return NM_ERR_INVALID_ARG;
    *out_x = *out_y = *out_w = *out_h = 0.0f;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_pos = find_symbol(build_id_, "ui.control_get_abs_pos");
    if (!sym_pos || sym_pos->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const size_t w_off = resolve_offset_or(build_id_, "ui.control.width", 0x268u);
    const size_t h_off = resolve_offset_or(build_id_, "ui.control.height", 0x26Cu);
    struct RectCtx {
        void*    control;
        uint64_t pos_addr;
        size_t   w_off;
        size_t   h_off;
        float    x = 0.0f;
        float    y = 0.0f;
        float    w = 0.0f;
        float    h = 0.0f;
    } ctx{control, image_base_ + sym_pos->rva, w_off, h_off};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<RectCtx*>(raw);
        const size_t min_bytes = (c->h_off > c->w_off ? c->h_off : c->w_off) + sizeof(float);
        if (!ptr_readable_cached(c->control, min_bytes)) return -1;
        using GetAbsPosFn = float*(NM_CALL*)(void*, float*);
        float xy[2] = {0.0f, 0.0f};
        reinterpret_cast<GetAbsPosFn>(static_cast<uintptr_t>(c->pos_addr))(c->control, xy);
        c->x = xy[0];
        c->y = xy[1];
        std::memcpy(&c->w, static_cast<const uint8_t*>(c->control) + c->w_off, sizeof(float));
        std::memcpy(&c->h, static_cast<const uint8_t*>(c->control) + c->h_off, sizeof(float));
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_x = ctx.x;
    *out_y = ctx.y;
    *out_w = ctx.w;
    *out_h = ctx.h;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_set_position(void* control, float x, float y) {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym = find_symbol(build_id_, "ui.control_set_position");
    if (!sym || sym->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct PosCtx { void* control; uint64_t addr; float x; float y; } ctx{control, image_base_ + sym->rva, x, y};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<PosCtx*>(raw);
        if (!ptr_readable_cached(c->control, 0x1E8)) return -1;
        using SetPosFn = void(NM_CALL*)(void*, float, float);
        reinterpret_cast<SetPosFn>(static_cast<uintptr_t>(c->addr))(c->control, c->x, c->y);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    (void)x;
    (void)y;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_set_size(void* control, float w, float h) {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym = find_symbol(build_id_, "ui.control_set_size");
    if (!sym || sym->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    struct SizeCtx { void* control; uint64_t addr; float w; float h; } ctx{control, image_base_ + sym->rva, w, h};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<SizeCtx*>(raw);
        if (!ptr_readable_cached(c->control, 0x280)) return -1;
        using SetSizeFn = void(NM_CALL*)(void*, float, float);
        reinterpret_cast<SetSizeFn>(static_cast<uintptr_t>(c->addr))(c->control, c->w, c->h);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    (void)w;
    (void)h;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_set_enabled(void* control, int32_t enabled) {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    struct EnableCtx { void* control; uint8_t en; } ctx{control, static_cast<uint8_t>(enabled ? 1 : 0)};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<EnableCtx*>(raw);
        if (!ptr_readable_cached(c->control, sizeof(void*))) return -1;
        void** vtbl = *reinterpret_cast<void***>(c->control);
        if (!vtbl || !ptr_readable_cached(vtbl, 11 * sizeof(void*)) || !vtbl[10]) return -2;
        using SetEnabledFn = void(NM_CALL*)(void*, uint8_t);
        reinterpret_cast<SetEnabledFn>(vtbl[10])(c->control, c->en);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    (void)enabled;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_get_enabled(void* control, int32_t* out_enabled) {
    if (!control || !out_enabled) return NM_ERR_INVALID_ARG;
    *out_enabled = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedOffset* flags_off = find_offset(build_id_, "ui.control.flags");
    if (!flags_off) return NM_ERR_SYMBOL_NOT_FOUND;

    struct GetEnabledCtx {
        void*   control;
        size_t  flags_offset;
        int32_t enabled = 0;
    } ctx{control, flags_off->offset, 0};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<GetEnabledCtx*>(raw);
        const uint8_t* ptr = static_cast<const uint8_t*>(c->control) + c->flags_offset;
        if (!ptr_readable_cached(ptr, sizeof(uint32_t))) return -1;
        uint32_t flags = 0;
        std::memcpy(&flags, ptr, sizeof(uint32_t));
        c->enabled = ((flags & 0x2000u) != 0u) ? 1 : 0;
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) return (st != NM_OK) ? st : NM_ERR_GAME_EXCEPTION;
    *out_enabled = ctx.enabled;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_remove_child(void* parent_control, void* child_control) {
    if (!parent_control || !child_control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym = find_symbol(build_id_, "ui.control_detach");
    if (!sym || sym->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    invalidate_control_cache_and_handlers(child_control);

    const size_t parent_off = resolve_offset_or(build_id_, "ui.control.parent", 0x1E0u);
    struct DetachCtx { void* parent; void* child; uint64_t addr; size_t parent_off; } ctx{
        parent_control, child_control, image_base_ + sym->rva, parent_off};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<DetachCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->child) + c->parent_off, sizeof(void*))) return -1;
        void* cur_parent = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(c->child) + c->parent_off);
        if (cur_parent != c->parent) return -2;
        using DetachFn = void(NM_CALL*)(void*);
        reinterpret_cast<DetachFn>(static_cast<uintptr_t>(c->addr))(c->child);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -2) return NM_ERR_INVALID_ARG;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_destroy_control(void* control) {
    if (!control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    if (control == g_captured_ui_root.load(std::memory_order_acquire)) {
        return NM_ERR_INVALID_ARG;
    }

    const EmbeddedSymbol* sym_detach = find_symbol(build_id_, "ui.control_detach");
    const EmbeddedSymbol* sym_erase  = find_symbol(build_id_, "ui.children_remove_at");
    const uint64_t detach_addr = (sym_detach && sym_detach->rva != 0) ? (image_base_ + sym_detach->rva) : 0ull;

    uint64_t release_or_destroy_addr = 0ull;
    if (sym_erase && sym_erase->rva != 0) {
        static constexpr uint8_t kReleaseSig[16] = {
            0x40, 0x56, 0x48, 0x83, 0xEC, 0x20, 0xF6, 0x81,
            0xE8, 0x01, 0x00, 0x00, 0x01, 0x48, 0x8B, 0xF1,
        };
        const uint8_t* scan_base = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(image_base_ + sym_erase->rva));
        if (is_ptr_readable(scan_base, 0x300)) {
            for (size_t off = 0x80; off + sizeof(kReleaseSig) <= 0x300; ++off) {
                if (std::memcmp(scan_base + off, kReleaseSig, sizeof(kReleaseSig)) == 0) {
                    release_or_destroy_addr = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(scan_base + off));
                    break;
                }
            }
        }
    }

    invalidate_control_cache_and_handlers(control);

    const size_t parent_off = resolve_offset_or(build_id_, "ui.control.parent", 0x1E0u);
    struct DestroyCtx { void* control; uint64_t detach_addr; uint64_t release_addr; size_t parent_off; } ctx{
        control, detach_addr, release_or_destroy_addr, parent_off};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<DestroyCtx*>(raw);
        if (!ptr_readable_cached(c->control, c->parent_off + sizeof(void*))) return -1;
        void* parent = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(c->control) + c->parent_off);
        if (parent != nullptr && c->detach_addr != 0) {
            using DetachFn = void(NM_CALL*)(void*);
            reinterpret_cast<DetachFn>(static_cast<uintptr_t>(c->detach_addr))(c->control);
        }
        if (c->release_addr != 0) {
            using ReleaseOrDestroyFn = void(NM_CALL*)(void*);
            reinterpret_cast<ReleaseOrDestroyFn>(static_cast<uintptr_t>(c->release_addr))(c->control);
            return 0;
        }
        // Fallback only when control is heap-owned (pool_size at +0x08 == 0); slab-pooled controls
        // MUST go through Control::ReleaseOrDestroy so their slab bucket receives them instead of free().
        const uint64_t pool_size = *reinterpret_cast<const uint64_t*>(static_cast<const uint8_t*>(c->control) + 0x08);
        if (pool_size != 0) return -3;
        void** vtbl = *reinterpret_cast<void***>(c->control);
        if (!vtbl || !ptr_readable_cached(vtbl, 9 * sizeof(void*)) || !vtbl[8]) return -2;
        using DeletingDtorFn = void*(NM_CALL*)(void*, uint32_t);
        reinterpret_cast<DeletingDtorFn>(vtbl[8])(c->control, 1u);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    return (st == NM_OK && rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_textbox_get_text(void* textbox_control, char* out_utf8, size_t capacity, size_t* out_length) {
    if (!textbox_control) return NM_ERR_INVALID_ARG;
    if (out_length) *out_length = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;

    const size_t content_off = resolve_offset_or(build_id_, "ui.textbox.content", 0x338u);
    struct GetTextCtx {
        void*       ctrl;
        nm_build_id_t bid;
        uint64_t    base;
        size_t      content_off;
        std::string text;
    } ctx{textbox_control, build_id_, image_base_, content_off, {}};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<GetTextCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, sizeof(void*))) return -1;
        if (!is_textbox_control(c->bid, c->base, c->ctrl)) return -10;
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->ctrl) + c->content_off, sizeof(MsvcWString))) return -1;
        c->text = read_msvc_wstring_utf8(static_cast<const uint8_t*>(c->ctrl) + c->content_off);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -10) return NM_ERR_INVALID_ARG;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;

    if (out_length) *out_length = ctx.text.size();
    if (!out_utf8 && capacity == 0) return NM_OK;
    if (!out_utf8 || capacity < ctx.text.size() + 1) return NM_ERR_BUFFER_TOO_SMALL;
    if (!ctx.text.empty()) std::memcpy(out_utf8, ctx.text.data(), ctx.text.size());
    out_utf8[ctx.text.size()] = '\0';
    return NM_OK;
#else
    (void)out_utf8;
    (void)capacity;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_textbox_set_text(void* textbox_control, const char* text_utf8) {
    if (!textbox_control || !text_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_assign = find_symbol(build_id_, "runtime.wstring_assign");
    if (!sym_assign || sym_assign->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const size_t ti_off = resolve_offset_or(build_id_, "ui.textbox.text_interface", 0x298u);
    struct SetTextCtx {
        void*        ctrl;
        nm_build_id_t bid;
        uint64_t     base;
        size_t       ti_off;
        uint64_t     assign_addr;
        std::wstring wide;
    } ctx{textbox_control, build_id_, image_base_, ti_off, image_base_ + sym_assign->rva, utf8_to_wide_hooks(text_utf8)};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<SetTextCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, sizeof(void*))) return -1;
        if (!is_textbox_control(c->bid, c->base, c->ctrl)) return -10;
        void* sub = static_cast<uint8_t*>(c->ctrl) + c->ti_off;
        if (!ptr_readable_cached(sub, sizeof(void*))) return -1;
        void** vtbl = *reinterpret_cast<void***>(sub);
        if (!vtbl || !ptr_readable_cached(vtbl, 3 * sizeof(void*)) || !vtbl[2]) return -2;

        using AssignFn  = void*(NM_CALL*)(void*, const wchar_t*, uint64_t);
        using SetTextFn = void(NM_CALL*)(void*, void*);
        auto assign_fn = reinterpret_cast<AssignFn>(static_cast<uintptr_t>(c->assign_addr));
        auto set_text  = reinterpret_cast<SetTextFn>(vtbl[2]);

        MsvcWString ws{};
        std::memset(&ws, 0, sizeof(ws));
        ws.cap = 7;
        assign_fn(&ws, c->wide.c_str(), static_cast<uint64_t>(c->wide.size()));
        // 0x14188f880 moves & destroys ws internally — do NOT call wstring_destroy!
        set_text(sub, &ws);
        return 0;
    };

    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -10) return NM_ERR_INVALID_ARG;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_textbox_subscribe_changed(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    if (!textbox_control || !cb || !out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0 || !hooks_) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_vt = find_symbol(build_id_, "ui.vtable_textbox");
    if (!sym_vt || sym_vt->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    if (!is_textbox_control(build_id_, image_base_, textbox_control)) return NM_ERR_INVALID_ARG;

    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        if (g_tb_changed_vt_hook == NM_HOOK_INVALID) {
            // The detour reads g_orig_tb_text_changed; the engine stores the original there before the hook goes live.
            const uint64_t main_vt = image_base_ + sym_vt->rva;
            const nm_status_t hst = hooks_->install_vtable(
                reinterpret_cast<void*>(static_cast<uintptr_t>(main_vt)),
                129u,
                reinterpret_cast<void*>(&detour_tb_text_changed),
                g_orig_tb_text_changed.slot(),
                &g_tb_changed_vt_hook, HookEngine::ContinuationLifetime::UntilUnload);
            if (hst != NM_OK) return hst;
            const uint64_t alt_vt = resolve_vtable_addr(build_id_, image_base_, "ui.vtable_textbox_alt");
            if (alt_vt != 0 && alt_vt != main_vt && is_hookable_textbox_vtable(build_id_, image_base_, alt_vt)) {
                uint64_t alt_slot = 0;
                std::memcpy(&alt_slot, reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(alt_vt)) + 129u * sizeof(void*), sizeof(alt_slot));
                if (alt_slot == reinterpret_cast<uint64_t>(g_orig_tb_text_changed.load())) {
                    void* alt_orig = nullptr;
                    nm_hook_handle_t alt_hook = NM_HOOK_INVALID;
                    const nm_status_t ahst = hooks_->install_vtable(
                        reinterpret_cast<void*>(static_cast<uintptr_t>(alt_vt)),
                        129u,
                        reinterpret_cast<void*>(&detour_tb_text_changed),
                        &alt_orig,
                        &alt_hook, HookEngine::ContinuationLifetime::UntilUnload);
                    if (ahst == NM_OK) g_tb_changed_vt_hook_alt = alt_hook;
                }
            }
        }

        auto it = g_ui_tb_changed_slots.find(textbox_control);
        if (it != g_ui_tb_changed_slots.end() && it->second != nullptr) {
            g_ui_token_map.erase(it->second->token);
            it->second->token = g_ui_next_token++;
            it->second->cb = cb;
            it->second->user_data = user_data;
            g_ui_token_map[it->second->token] = it->second;
            *out_token = it->second->token;
            return NM_OK;
        }
        auto* rec = add_ui_handler_locked(textbox_control, cb, user_data);
        g_ui_tb_changed_slots[textbox_control] = rec;
        g_ui_token_map[rec->token] = rec;
        *out_token = rec->token;
    }
    return NM_OK;
#else
    (void)user_data;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_textbox_subscribe_submitted(
    void*                  textbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    if (!textbox_control || !cb || !out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0 || !hooks_) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const EmbeddedSymbol* sym_vt = find_symbol(build_id_, "ui.vtable_textbox");
    if (!sym_vt || sym_vt->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;
    if (!is_textbox_control(build_id_, image_base_, textbox_control)) return NM_ERR_INVALID_ARG;

    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        if (g_tb_submitted_vt_hook == NM_HOOK_INVALID) {
            // The detour reads g_orig_tb_key_down; the engine stores the original there before the hook goes live.
            const uint64_t main_vt = image_base_ + sym_vt->rva;
            const nm_status_t hst = hooks_->install_vtable(
                reinterpret_cast<void*>(static_cast<uintptr_t>(main_vt)),
                72u,
                reinterpret_cast<void*>(&detour_tb_key_down),
                g_orig_tb_key_down.slot(),
                &g_tb_submitted_vt_hook, HookEngine::ContinuationLifetime::UntilUnload);
            if (hst != NM_OK) return hst;
            const uint64_t alt_vt = resolve_vtable_addr(build_id_, image_base_, "ui.vtable_textbox_alt");
            if (alt_vt != 0 && alt_vt != main_vt && is_hookable_textbox_vtable(build_id_, image_base_, alt_vt)) {
                uint64_t alt_slot = 0;
                std::memcpy(&alt_slot, reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(alt_vt)) + 72u * sizeof(void*), sizeof(alt_slot));
                if (alt_slot == reinterpret_cast<uint64_t>(g_orig_tb_key_down.load())) {
                    void* alt_orig = nullptr;
                    nm_hook_handle_t alt_hook = NM_HOOK_INVALID;
                    const nm_status_t ahst = hooks_->install_vtable(
                        reinterpret_cast<void*>(static_cast<uintptr_t>(alt_vt)),
                        72u,
                        reinterpret_cast<void*>(&detour_tb_key_down),
                        &alt_orig,
                        &alt_hook, HookEngine::ContinuationLifetime::UntilUnload);
                    if (ahst == NM_OK) g_tb_submitted_vt_hook_alt = alt_hook;
                }
            }
        }

        auto it = g_ui_tb_submitted_slots.find(textbox_control);
        if (it != g_ui_tb_submitted_slots.end() && it->second != nullptr) {
            g_ui_token_map.erase(it->second->token);
            it->second->token = g_ui_next_token++;
            it->second->cb = cb;
            it->second->user_data = user_data;
            g_ui_token_map[it->second->token] = it->second;
            *out_token = it->second->token;
            return NM_OK;
        }
        auto* rec = add_ui_handler_locked(textbox_control, cb, user_data);
        g_ui_tb_submitted_slots[textbox_control] = rec;
        g_ui_token_map[rec->token] = rec;
        *out_token = rec->token;
    }
    return NM_OK;
#else
    (void)user_data;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_checkbox_get_checked(void* checkbox_control, int32_t* out_checked) {
    if (!checkbox_control || !out_checked) return NM_ERR_INVALID_ARG;
    *out_checked = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t expected_vt = resolve_vtable_addr(build_id_, image_base_, "ui.vtable_checkbox");
    const size_t checked_off = resolve_offset_or(build_id_, "ui.checkbox.checked", 0x4E2u);
    struct GetCtx { void* ctrl; uint64_t expected_vt; size_t checked_off; int32_t checked = 0; } ctx{
        checkbox_control, expected_vt, checked_off, 0};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<GetCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, sizeof(void*))) return -1;
        if (c->expected_vt != 0) {
            const uint64_t actual_vt = reinterpret_cast<uint64_t>(*reinterpret_cast<void* const*>(c->ctrl));
            if (actual_vt != c->expected_vt) return -10;
        }
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->ctrl) + c->checked_off, 1)) return -1;
        c->checked = (*reinterpret_cast<const uint8_t*>(static_cast<const uint8_t*>(c->ctrl) + c->checked_off) != 0) ? 1 : 0;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -10) return NM_ERR_INVALID_ARG;
    if (rc != 0) return NM_ERR_GAME_EXCEPTION;
    *out_checked = ctx.checked;
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_checkbox_set_checked(void* checkbox_control, int32_t checked) {
    if (!checkbox_control) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t expected_vt = resolve_vtable_addr(build_id_, image_base_, "ui.vtable_checkbox");
    struct SetCtx { void* ctrl; uint64_t expected_vt; uint8_t val; } ctx{
        checkbox_control, expected_vt, static_cast<uint8_t>(checked ? 1 : 0)};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<SetCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, sizeof(void*))) return -1;
        void** vtbl = *reinterpret_cast<void***>(c->ctrl);
        if (c->expected_vt != 0 && reinterpret_cast<uint64_t>(vtbl) != c->expected_vt) return -10;
        if (!vtbl || !ptr_readable_cached(vtbl, 116 * sizeof(void*)) || !vtbl[115]) return -2;
        using SetCheckedFn = void(NM_CALL*)(void*, uint8_t, uint8_t);
        reinterpret_cast<SetCheckedFn>(vtbl[115])(c->ctrl, c->val, 1);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK) return st;
    if (rc == -10) return NM_ERR_INVALID_ARG;
    return (rc == 0) ? NM_OK : NM_ERR_GAME_EXCEPTION;
#else
    (void)checked;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_checkbox_subscribe_changed(
    void*                  checkbox_control,
    nm_ui_event_callback_t cb,
    void*                  user_data,
    uint64_t*              out_token) {
    if (!checkbox_control || !cb || !out_token) return NM_ERR_INVALID_ARG;
    *out_token = 0;
#if defined(_WIN32)
    if (build_id_ == NM_BUILD_SYNTHETIC || image_base_ == 0) return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
    const uint64_t expected_vt = resolve_vtable_addr(build_id_, image_base_, "ui.vtable_checkbox");
    const nm_status_t vtst = verify_control_vtable_guarded(checkbox_control, expected_vt);
    if (vtst != NM_OK) return vtst;
    const EmbeddedSymbol* sym_get  = find_symbol(build_id_, "ui.event_list_get");
    const EmbeddedSymbol* sym_grow = find_symbol(build_id_, "ui.event_list_grow");
    if (!sym_get || !sym_grow || sym_get->rva == 0 || sym_grow->rva == 0) return NM_ERR_SYMBOL_NOT_FOUND;

    const UiClickHandlerRecord* held = held_ui_record(
        g_ui_checkbox_slots, checkbox_control, resolve_offset_or(build_id_, "ui.checkbox.event_key", 0x418u), image_base_ + sym_get->rva);
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        auto it = g_ui_checkbox_slots.find(checkbox_control);
        if (it != g_ui_checkbox_slots.end() && it->second != nullptr && held != it->second) {
            it->second->cb = nullptr;
            it->second->user_data = nullptr;
            g_ui_token_map.erase(it->second->token);
            g_ui_checkbox_slots.erase(it);
        } else if (it != g_ui_checkbox_slots.end() && it->second != nullptr) {
            g_ui_token_map.erase(it->second->token);
            it->second->token = g_ui_next_token++;
            it->second->cb = cb;
            it->second->user_data = user_data;
            g_ui_token_map[it->second->token] = it->second;
            *out_token = it->second->token;
            return NM_OK;
        }
    }

    UiClickHandlerRecord* rec;
    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        rec = add_ui_handler_locked(checkbox_control, cb, user_data);
    }

    const size_t event_key_off = resolve_offset_or(build_id_, "ui.checkbox.event_key", 0x418u);
    struct SubCtx {
        void*                 checkbox;
        UiClickHandlerRecord* rec;
        uint64_t              get_addr;
        uint64_t              grow_addr;
        size_t                event_key_off;
        UiEventListRef        shared{};
    } ctx{checkbox_control, rec, image_base_ + sym_get->rva, image_base_ + sym_grow->rva, event_key_off};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<SubCtx*>(raw);
        if (!ptr_readable_cached(static_cast<const uint8_t*>(c->checkbox) + c->event_key_off, sizeof(void*))) return -2;
        using EventGetFn  = void*(NM_CALL*)(void*, void*, uint8_t);
        using EventGrowFn = void(NM_CALL*)(void*);
        using StepFn      = uint64_t(NM_CALL*)(void*);

        auto event_get  = reinterpret_cast<EventGetFn>(static_cast<uintptr_t>(c->get_addr));
        auto event_grow = reinterpret_cast<EventGrowFn>(static_cast<uintptr_t>(c->grow_addr));

        event_get(static_cast<uint8_t*>(c->checkbox) + c->event_key_off, c->shared.pair, 1);
        auto* list = static_cast<uint8_t*>(c->shared.pair[0]);
        if (!list) return -1;

        auto* start = *reinterpret_cast<uint8_t**>(list + 8);
        auto* p = start;
        bool found_null = false;
        for (int n = 0; n < 256; ++n) {
            void* vt = *reinterpret_cast<void**>(p);
            if (!vt) {
                found_null = true;
                break;
            }
            if (vt == static_cast<void*>(g_ui_event_vtable)) {
                // A surviving control already has our entry from an earlier host.
                ui_event_id(p).store(c->rec->event_id, std::memory_order_release);
                return 0;
            }
            auto step_fn = reinterpret_cast<StepFn>(reinterpret_cast<void**>(vt)[1]);
            p += step_fn(p);
        }
        if (!found_null) return -3;

        const uint64_t cap = (start == (list + 0x10))
                                 ? 0x68ull
                                 : *reinterpret_cast<uint64_t*>(list + 0x10);
        if (static_cast<int64_t>(cap) - static_cast<int64_t>(p - start) < 0x18) {
            event_grow(list);
            auto* moved = *reinterpret_cast<uint8_t**>(list + 8);
            p = moved + (p - start);
            start = moved;
        }

        ui_event_id(p).store(c->rec->event_id, std::memory_order_release);
        *reinterpret_cast<void**>(p + 16) = nullptr;
        *reinterpret_cast<void**>(p) = static_cast<void*>(g_ui_event_vtable);
        return 0;
    };

    pin_self_module_for_live_hooks_once();
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(fn, &ctx, &rc, &ex);
    if (st != NM_OK || rc != 0) {
        {
            std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
            rec->cb = nullptr;
            rec->user_data = nullptr;
        }
        if (st == NM_OK && rc == -3) {
            logger_logf("ERROR",
                        "[UI] ui_checkbox_subscribe_changed event list exceeded 256 entries for control %p",
                        checkbox_control);
            return NM_ERR_QUEUE_FULL;
        }
        return NM_ERR_GAME_EXCEPTION;
    }

    {
        std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
        g_ui_checkbox_slots[checkbox_control] = rec;
        g_ui_token_map[rec->token] = rec;
    }

    *out_token = rec->token;
    return NM_OK;
#else
    (void)user_data;
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

nm_status_t LiveEngineHooks::ui_unsubscribe(uint64_t token) {
    if (token == 0) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    std::lock_guard<std::mutex> lock(g_ui_handlers_mutex);
    auto it = g_ui_token_map.find(token);
    if (it == g_ui_token_map.end() || it->second == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    UiClickHandlerRecord* rec = it->second;
    if (rec->token == token) {
        rec->cb = nullptr;
        rec->user_data = nullptr;
    }
    g_ui_token_map.erase(it);
    return NM_OK;
#else
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
#endif
}

#if !defined(_WIN32)
namespace {
std::mutex  g_stub_clipboard_mutex;
std::string g_stub_clipboard_utf8;
} // namespace
#endif

nm_status_t LiveEngineHooks::clipboard_get_text(char* out_utf8, size_t capacity, size_t* out_length) {
    if (out_length) *out_length = 0;
#if defined(_WIN32)
    std::string utf8;
    if (OpenClipboard(nullptr)) {
        HANDLE h = GetClipboardData(CF_UNICODETEXT);
        if (h) {
            const auto* w = static_cast<const wchar_t*>(GlobalLock(h));
            if (w) {
                utf8 = wview_to_utf8(w, std::wcslen(w), 1048576);
                GlobalUnlock(h);
            }
        }
        CloseClipboard();
    }
    if (out_length) *out_length = utf8.size();
    if (!out_utf8 && capacity == 0) return NM_OK;
    if (!out_utf8 || capacity < utf8.size() + 1) return NM_ERR_BUFFER_TOO_SMALL;
    if (!utf8.empty()) std::memcpy(out_utf8, utf8.data(), utf8.size());
    out_utf8[utf8.size()] = '\0';
    return NM_OK;
#else
    std::lock_guard<std::mutex> lock(g_stub_clipboard_mutex);
    if (out_length) *out_length = g_stub_clipboard_utf8.size();
    if (!out_utf8 && capacity == 0) return NM_OK;
    if (!out_utf8 || capacity < g_stub_clipboard_utf8.size() + 1) return NM_ERR_BUFFER_TOO_SMALL;
    if (!g_stub_clipboard_utf8.empty()) {
        std::memcpy(out_utf8, g_stub_clipboard_utf8.data(), g_stub_clipboard_utf8.size());
    }
    out_utf8[g_stub_clipboard_utf8.size()] = '\0';
    return NM_OK;
#endif
}

nm_status_t LiveEngineHooks::clipboard_set_text(const char* text_utf8) {
    if (!text_utf8) return NM_ERR_INVALID_ARG;
#if defined(_WIN32)
    const int needed = MultiByteToWideChar(CP_UTF8, 0, text_utf8, -1, nullptr, 0);
    if (needed <= 0) return NM_ERR_INVALID_ARG;
    const size_t bytes = static_cast<size_t>(needed) * sizeof(wchar_t);
    HGLOBAL hmem = GlobalAlloc(GMEM_MOVEABLE, bytes);
    if (!hmem) return NM_ERR_ALLOC_FAILED;
    auto* dst = static_cast<wchar_t*>(GlobalLock(hmem));
    if (!dst) {
        GlobalFree(hmem);
        return NM_ERR_ALLOC_FAILED;
    }
    MultiByteToWideChar(CP_UTF8, 0, text_utf8, -1, dst, needed);
    GlobalUnlock(hmem);

    if (!OpenClipboard(nullptr)) {
        GlobalFree(hmem);
        return NM_ERR_GAME_EXCEPTION;
    }
    EmptyClipboard();
    if (!SetClipboardData(CF_UNICODETEXT, hmem)) {
        CloseClipboard();
        GlobalFree(hmem);
        return NM_ERR_GAME_EXCEPTION;
    }
    CloseClipboard();
    return NM_OK;
#else
    std::lock_guard<std::mutex> lock(g_stub_clipboard_mutex);
    g_stub_clipboard_utf8 = text_utf8;
    return NM_OK;
#endif
}

// ============================================================================
// ABI 0.11.0: Shader & Effect Graph Compile Error Capture (Log::WriteMessage 0xdefbc0)
// ============================================================================

namespace {

std::mutex                              g_shader_diag_mutex;
nm_shader_diag_callback_t               g_shader_diag_cb = nullptr;
void*                                   g_shader_diag_ud = nullptr;
std::atomic<bool>                       g_has_shader_diag_cb{false};
std::atomic<uint32_t>                   g_shader_diag_active_calls{0u};
std::atomic<uint32_t>                   g_shader_diag_cb_inflight{0u};
thread_local bool                       g_in_shader_diag_cb = false;

bool drain_shader_diag_callbacks(uint32_t timeout_ms) noexcept {
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (g_shader_diag_cb_inflight.load(std::memory_order_acquire) != 0u) {
        if (std::chrono::steady_clock::now() >= deadline) {
            return false;
        }
        std::this_thread::yield();
    }
    return true;
}

struct MsvcWStringDiagView {
    union {
        uint16_t        buf[8];
        const uint16_t* ptr;
    };
    uint64_t size;
    uint64_t cap;
};

constexpr size_t kMaxShaderDiagWChars = 4096u;
constexpr size_t kMaxShaderDiagUtf8Bytes = kMaxShaderDiagWChars * 3u;

bool matches_shader_diag_utf16(const uint16_t* msg, size_t len) noexcept {
    if (!msg || len < 6u) return false;
    auto starts_with = [&](const char16_t* prefix, size_t plen) noexcept -> bool {
        if (len < plen) return false;
        return std::memcmp(msg, prefix, plen * sizeof(uint16_t)) == 0;
    };
    // Fast first-char reject so normal log throughput stays negligible.
    const uint16_t c0 = msg[0];
    if (c0 == static_cast<uint16_t>(u'F')) {
        static constexpr char16_t kP[] = u"Failed to create effect graph node";
        return starts_with(kP, (sizeof(kP) / sizeof(char16_t)) - 1u);
    }
    if (c0 == static_cast<uint16_t>(u'[')) {
        static constexpr char16_t kS[] = u"[SHADER] Compilation error:";
        static constexpr char16_t kD1[] = u"[DXC] Shader compiled with errors:";
        static constexpr char16_t kD2[] = u"[DXC] Failed to compile shader";
        return starts_with(kS, (sizeof(kS) / sizeof(char16_t)) - 1u) ||
               starts_with(kD1, (sizeof(kD1) / sizeof(char16_t)) - 1u) ||
               starts_with(kD2, (sizeof(kD2) / sizeof(char16_t)) - 1u);
    }
    return false;
}

// Strictly POD extraction: safe to execute inside invoke_guarded (no heap allocs,
// no mutexes, no C++ destructors, no callbacks).
bool extract_shader_diag_utf16_pod(
    const void* msvc_wstring,
    uint16_t*   out_buf,
    size_t      out_cap,
    size_t*     out_len) noexcept {
    if (!msvc_wstring || !out_buf || out_cap == 0u || !out_len) return false;
    *out_len = 0u;
    if (!ptr_readable_cached(msvc_wstring, sizeof(MsvcWStringDiagView))) return false;
    const auto* ws = static_cast<const MsvcWStringDiagView*>(msvc_wstring);
    const uint64_t size = ws->size;
    const uint64_t cap = ws->cap;
    if (size == 0u || size > 16384u) return false;
    // MSVC std::wstring SSO stores at most 7 wchar_t + NUL in buf[8].
    if (cap < 8u && size > 7u) return false;
    const uint16_t* data = (cap >= 8u) ? ws->ptr : ws->buf;
    if (!data) return false;
    const size_t copy_len = (size > out_cap) ? out_cap : static_cast<size_t>(size);
    if (!ptr_readable_cached(data, copy_len * sizeof(uint16_t))) return false;
    if (!matches_shader_diag_utf16(data, copy_len)) return false;
    std::memcpy(out_buf, data, copy_len * sizeof(uint16_t));
    *out_len = copy_len;
    return true;
}

#if defined(_WIN32)
thread_local bool                       g_in_shader_diag_detour = false;
using LogWriteMessageFn = void(NM_CALL*)(
    uint32_t    category_hash,
    uint64_t    timestamp,
    uint32_t    thread_id,
    uint32_t    level,
    uint8_t     flag0,
    uint64_t    arg5,
    const void* msvc_wstring);

HookOriginal<LogWriteMessageFn> g_orig_log_write_message;

// Outlined off the Log::WriteMessage hot path so normal calls do not reserve ~20.5 KB on the stack.
#if defined(_MSC_VER)
__declspec(noinline)
#elif defined(__GNUC__) || defined(__clang__)
__attribute__((noinline))
#endif
void dispatch_shader_diag_from_wstring(
    uint32_t    category_hash,
    uint32_t    level,
    const void* msvc_wstring) {
    uint16_t wide_buf[kMaxShaderDiagWChars];
    struct ReadDiagCtx {
        const void* msvc_wstring;
        uint16_t*   out_buf;
        size_t      out_cap;
        size_t      out_len;
    } rctx{msvc_wstring, wide_buf, kMaxShaderDiagWChars, 0u};
    auto read_fn = [](void* rraw) -> int64_t {
        auto* c = static_cast<ReadDiagCtx*>(rraw);
        return extract_shader_diag_utf16_pod(
                   c->msvc_wstring, c->out_buf, c->out_cap, &c->out_len)
                   ? 1
                   : 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    const nm_status_t st = invoke_guarded(read_fn, &rctx, &rc, &ex);
    if (st == NM_OK && rc == 1 && rctx.out_len > 0u) {
        const auto* wdata = reinterpret_cast<const wchar_t*>(wide_buf);
        const int wlen = static_cast<int>(rctx.out_len);
        char utf8_buf[kMaxShaderDiagUtf8Bytes + 1u];
        const int written = WideCharToMultiByte(
            CP_UTF8, 0, wdata, wlen, utf8_buf,
            static_cast<int>(kMaxShaderDiagUtf8Bytes), nullptr, nullptr);
        if (written > 0 && static_cast<size_t>(written) <= kMaxShaderDiagUtf8Bytes) {
            utf8_buf[written] = '\0';
            LiveEngineHooks::dispatch_shader_diag_message(category_hash, level, utf8_buf);
        }
    }
}

void NM_CALL detour_log_write_message(
    uint32_t    category_hash,
    uint64_t    timestamp,
    uint32_t    thread_id,
    uint32_t    level,
    uint8_t     flag0,
    uint64_t    arg5,
    const void* msvc_wstring) {
    struct DetourCtx {
        uint32_t                  category_hash;
        uint64_t                  timestamp;
        uint32_t                  thread_id;
        uint32_t                  level;
        uint8_t                   flag0;
        uint64_t                  arg5;
        const void*               msvc_wstring;
        LogWriteMessageFn         orig;
        bool                      reentry_set;
        std::optional<ActiveWork> work;
    } dctx{
        category_hash, timestamp, thread_id, level, flag0, arg5,
        msvc_wstring, g_orig_log_write_message.load(), false, std::nullopt,
    };

    g_shader_diag_active_calls.fetch_add(1u, std::memory_order_acq_rel);
    dctx.work.emplace();
    auto body = [](void* raw) {
        auto* d = static_cast<DetourCtx*>(raw);
        try {
            if (d->work && d->work->admitted() &&
                !g_in_shader_diag_detour &&
                g_has_shader_diag_cb.load(std::memory_order_acquire) &&
                d->msvc_wstring) {
                g_in_shader_diag_detour = true;
                d->reentry_set = true;
                dispatch_shader_diag_from_wstring(d->category_hash, d->level, d->msvc_wstring);
                g_in_shader_diag_detour = false;
                d->reentry_set = false;
            }
        } catch (...) {
            if (d->reentry_set) {
                g_in_shader_diag_detour = false;
                d->reentry_set = false;
            }
        }
        d->work.reset();
        if (d->orig) {
            d->orig(
                d->category_hash, d->timestamp, d->thread_id, d->level,
                d->flag0, d->arg5, d->msvc_wstring);
        }
    };
    auto cleanup = [](void* raw) {
        auto* d = static_cast<DetourCtx*>(raw);
        if (d->reentry_set) {
            g_in_shader_diag_detour = false;
            d->reentry_set = false;
        }
        d->work.reset();
        g_shader_diag_active_calls.fetch_sub(1u, std::memory_order_release);
    };
    invoke_with_seh_finally(body, cleanup, &dctx);
}

void arm_shader_diag_hook(
    nm_build_id_t build_id,
    uint64_t image_base,
    HookEngine& hooks) {
    std::vector<nm_hook_handle_t> tmp;
    const bool ok = arm_live_hook(
        build_id,
        image_base,
        hooks,
        tmp,
        "runtime.log_write_message",
        reinterpret_cast<void*>(&detour_log_write_message),
        g_orig_log_write_message,
        HookEngine::ContinuationLifetime::UntilUnload);
    if (ok && !tmp.empty()) {
        g_shader_diag_hook_handle = tmp.back();
    }
    logger_logf(
        "INFO",
        "[FX] Armed Log::WriteMessage shader/graph error capture hook (%s)",
        ok ? "OK" : "SKIP");
}
#endif

bool reset_shader_diag_hook() noexcept {
    if (!LiveEngineHooks::drain_shader_diag_calls(500u)) {
        try {
            logger_logf(
                "WARN",
                "[FX] Log::WriteMessage detour still active after 500ms drain; keeping trampoline");
        } catch (...) {
        }
        return false;
    }
    return true;
}

} // namespace

nm_status_t LiveEngineHooks::set_shader_diag_callback(
    nm_shader_diag_callback_t cb,
    void* user_data) {
    {
        std::lock_guard<std::mutex> lock(g_shader_diag_mutex);
        g_shader_diag_cb = cb;
        g_shader_diag_ud = cb ? user_data : nullptr;
        g_has_shader_diag_cb.store(cb != nullptr, std::memory_order_release);
    }
    if (!cb) {
        if (g_in_shader_diag_cb || !drain_shader_diag_callbacks(500u)) {
            return NM_ERR_QUEUE_FULL;
        }
    }
    return NM_OK;
}

bool LiveEngineHooks::has_shader_diag_callback_for_tests() noexcept {
    return g_has_shader_diag_cb.load(std::memory_order_acquire);
}

bool LiveEngineHooks::extract_shader_diag_utf16_for_tests(
    const void* msvc_wstring,
    uint16_t*   out_buf,
    size_t      out_cap,
    size_t*     out_len) noexcept {
    return extract_shader_diag_utf16_pod(msvc_wstring, out_buf, out_cap, out_len);
}

void LiveEngineHooks::enter_shader_diag_call_for_tests() noexcept {
    g_shader_diag_active_calls.fetch_add(1u, std::memory_order_acq_rel);
}

void LiveEngineHooks::leave_shader_diag_call_for_tests() noexcept {
    g_shader_diag_active_calls.fetch_sub(1u, std::memory_order_release);
}

#if defined(_WIN32)
void LiveEngineHooks::invoke_log_write_message_detour_for_tests(
    uint32_t    category_hash,
    uint64_t    timestamp,
    uint32_t    thread_id,
    uint32_t    level,
    uint8_t     flag0,
    uint64_t    arg5,
    const void* msvc_wstring) {
    detour_log_write_message(
        category_hash, timestamp, thread_id, level, flag0, arg5, msvc_wstring);
}
#endif

bool LiveEngineHooks::drain_shader_diag_calls(uint32_t timeout_ms) noexcept {
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (g_shader_diag_active_calls.load(std::memory_order_acquire) != 0u) {
        if (std::chrono::steady_clock::now() >= deadline) {
            return false;
        }
        std::this_thread::yield();
    }
    return true;
}

bool LiveEngineHooks::matches_shader_diag_message(const char* message_utf8) noexcept {
    if (!message_utf8 || message_utf8[0] == '\0') return false;
    const char c0 = message_utf8[0];
    if (c0 == 'F') {
        static constexpr char kP[] = "Failed to create effect graph node";
        return std::strncmp(message_utf8, kP, sizeof(kP) - 1u) == 0;
    }
    if (c0 == '[') {
        static constexpr char kS[]  = "[SHADER] Compilation error:";
        static constexpr char kD1[] = "[DXC] Shader compiled with errors:";
        static constexpr char kD2[] = "[DXC] Failed to compile shader";
        return std::strncmp(message_utf8, kS, sizeof(kS) - 1u) == 0 ||
               std::strncmp(message_utf8, kD1, sizeof(kD1) - 1u) == 0 ||
               std::strncmp(message_utf8, kD2, sizeof(kD2) - 1u) == 0;
    }
    return false;
}

void LiveEngineHooks::dispatch_shader_diag_message(
    uint32_t    category_hash,
    uint32_t    level,
    const char* message_utf8) {
    if (!message_utf8 || !matches_shader_diag_message(message_utf8)) return;
    nm_shader_diag_callback_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_shader_diag_mutex);
        cb = g_shader_diag_cb;
        ud = g_shader_diag_ud;
        if (cb) {
            g_shader_diag_cb_inflight.fetch_add(1u, std::memory_order_acq_rel);
        }
    }
    if (!cb) return;
    struct DispatchCtx {
        nm_shader_diag_callback_t cb;
        uint32_t                  category_hash;
        uint32_t                  level;
        const char*               message_utf8;
        void*                     ud;
        bool                      prev_in_cb;
    } ctx{cb, category_hash, level, message_utf8, ud, g_in_shader_diag_cb};
    g_in_shader_diag_cb = true;
    auto body = [](void* raw) {
        auto* c = static_cast<DispatchCtx*>(raw);
        try {
            c->cb(c->category_hash, c->level, c->message_utf8, c->ud);
        } catch (...) {
        }
    };
    auto cleanup = [](void* raw) {
        auto* c = static_cast<DispatchCtx*>(raw);
        g_in_shader_diag_cb = c->prev_in_cb;
        g_shader_diag_cb_inflight.fetch_sub(1u, std::memory_order_release);
    };
    invoke_with_seh_finally(body, cleanup, &ctx);
}

// ---------------------------------------------------------------------------
// Custom Loading Screen Hook (AreaLoadingState::PickImage 0x152abb0)
// ---------------------------------------------------------------------------
namespace {

static_assert(sizeof(nm_loading_screen_context_t) == 48u, "nm_loading_screen_context_t must be 48 bytes");

constexpr size_t kMaxLoadingScreenPathUtf8  = 512u;
constexpr size_t kMaxLoadingScreenPathUtf16 = 512u;
constexpr size_t kMaxWorldAreaFieldUtf16    = 256u;
constexpr size_t kMaxWorldAreaFieldUtf8     = 512u;

struct UiImageHandlePod {
    void* vtable;
    void* resource;
};

using AreaLoadingPickImageFn   = void* (NM_CALL *)(void* ctx, void* out_handle);
using UiImageHandleFromCStrFn  = void* (NM_CALL *)(void* out_handle, const uint16_t* wide_path);
using UiImageSyncLoadFn        = void  (NM_CALL *)(void* image_resource);
using UiImageHandleReleaseFn   = void  (NM_CALL *)(void* image_resource);
using GpuTexTouchFn            = void  (NM_CALL *)(void* gpu_tex);

std::mutex                             g_loading_screen_mutex;
nm_loading_screen_resolver_t           g_loading_screen_resolver = nullptr;
void*                                  g_loading_screen_ud       = nullptr;
std::atomic<bool>                      g_has_loading_screen_resolver{false};
std::atomic<uint32_t>                  g_loading_screen_cb_inflight{0u};
std::atomic<uint32_t>                  g_loading_screen_active_calls{0u};
thread_local bool                      g_in_loading_screen_cb     = false;

#if defined(_WIN32)
thread_local bool                      g_in_loading_screen_detour = false;
HookOriginal<AreaLoadingPickImageFn>   g_orig_area_loading_pick_image;
std::atomic<UiImageHandleFromCStrFn>   g_ui_image_handle_from_cstr{nullptr};
std::atomic<UiImageSyncLoadFn>         g_ui_image_sync_load{nullptr};
std::atomic<UiImageHandleReleaseFn>    g_ui_image_handle_release{nullptr};
#endif

bool drain_loading_screen_callbacks(uint32_t timeout_ms) noexcept {
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (g_loading_screen_cb_inflight.load(std::memory_order_acquire) != 0u) {
        if (std::chrono::steady_clock::now() >= deadline) {
            return false;
        }
        std::this_thread::yield();
    }
    return true;
}

// Converts UTF-8 virtual path to NUL-terminated UTF-16LE, normalizing '\\' -> '/'.
// Returns false on empty input, invalid UTF-8, embedded NUL, or buffer overflow.
bool utf8_to_utf16le_path(const char* src, uint16_t* dst, size_t dst_cap) noexcept {
    if (!src || !dst || dst_cap < 2u || src[0] == '\0') {
        return false;
    }
    size_t out = 0u;
    const auto* p = reinterpret_cast<const uint8_t*>(src);
    while (*p != 0u) {
        uint32_t cp = 0u;
        const uint8_t b0 = *p++;
        if (b0 < 0x80u) {
            cp = (b0 == '\\') ? '/' : b0;
        } else if ((b0 & 0xE0u) == 0xC0u) {
            const uint8_t b1 = *p;
            if ((b1 & 0xC0u) != 0x80u) return false;
            ++p;
            cp = ((b0 & 0x1Fu) << 6) | (b1 & 0x3Fu);
            if (cp < 0x80u) return false;
        } else if ((b0 & 0xF0u) == 0xE0u) {
            const uint8_t b1 = *p;
            if ((b1 & 0xC0u) != 0x80u) return false;
            ++p;
            const uint8_t b2 = *p;
            if ((b2 & 0xC0u) != 0x80u) return false;
            ++p;
            cp = ((b0 & 0x0Fu) << 12) | ((b1 & 0x3Fu) << 6) | (b2 & 0x3Fu);
            if (cp < 0x800u || (cp >= 0xD800u && cp <= 0xDFFFu)) return false;
        } else if ((b0 & 0xF8u) == 0xF0u) {
            const uint8_t b1 = *p;
            if ((b1 & 0xC0u) != 0x80u) return false;
            ++p;
            const uint8_t b2 = *p;
            if ((b2 & 0xC0u) != 0x80u) return false;
            ++p;
            const uint8_t b3 = *p;
            if ((b3 & 0xC0u) != 0x80u) return false;
            ++p;
            cp = ((b0 & 0x07u) << 18) | ((b1 & 0x3Fu) << 12) | ((b2 & 0x3Fu) << 6) | (b3 & 0x3Fu);
            if (cp < 0x10000u || cp > 0x10FFFFu) return false;
        } else {
            return false;
        }

        if (cp <= 0xFFFFu) {
            if (out + 1u >= dst_cap) return false;
            dst[out++] = static_cast<uint16_t>(cp);
        } else {
            if (out + 2u >= dst_cap) return false;
            const uint32_t v = cp - 0x10000u;
            dst[out++] = static_cast<uint16_t>(0xD800u | (v >> 10));
            dst[out++] = static_cast<uint16_t>(0xDC00u | (v & 0x3FFu));
        }
    }
    if (out == 0u) {
        return false;
    }
    dst[out] = 0u;
    return true;
}

bool try_load_custom_loading_screen(
    void*                                            out_handle,
    const uint16_t*                                  wide_path,
    const LiveEngineHooks::LoadingScreenDispatchOps& ops) noexcept {
    if (!out_handle || !wide_path || wide_path[0] == 0u ||
        !ops.from_cstr || !ops.sync_load || !ops.release_res) {
        return false;
    }

    struct LoadCtx {
        UiImageHandlePod*        handle;
        const uint16_t*          wide_path;
        UiImageHandleFromCStrFn  from_cstr;
        UiImageSyncLoadFn        sync_load;
        bool                     loaded;
    } lctx{
        static_cast<UiImageHandlePod*>(out_handle),
        wide_path,
        ops.from_cstr,
        ops.sync_load,
        false,
    };

    lctx.handle->vtable   = nullptr;
    lctx.handle->resource = nullptr;

    auto guarded_load = [](void* raw) -> int64_t {
        auto* c = static_cast<LoadCtx*>(raw);
        c->from_cstr(c->handle, c->wide_path);
        void* res = c->handle->resource;
        if (!res) {
            return 0;
        }
        const auto* res_bytes = static_cast<const uint8_t*>(res);
        if (res_bytes[0x89] == 0u) {
            c->sync_load(res);
        }
        void* tex = nullptr;
        std::memcpy(&tex, res_bytes + 0x28, sizeof(tex));
        if (!tex) {
            return 0;
        }
        // Match stock AreaLoadingState::PickImage (0x14152AFA3..0x14152AFAF): touch tex->vtable[3] (+0x18).
        void* const* vt = nullptr;
        std::memcpy(&vt, tex, sizeof(vt));
        if (vt && vt[3]) {
            const auto touch = reinterpret_cast<GpuTexTouchFn>(vt[3]);
            touch(tex);
        }
        c->loaded = true;
        return 1;
    };

    int64_t rc = 0;
    nm_exception_info_t exc{};
    const nm_status_t st = invoke_guarded(guarded_load, &lctx, &rc, &exc);
    if (st == NM_OK && rc == 1 && lctx.loaded) {
        return true;
    }

    // Fault or failed load: clear out_handle before guarded release so a faulting release_res never double-releases.
    void* res_to_release  = lctx.handle->resource;
    lctx.handle->vtable   = nullptr;
    lctx.handle->resource = nullptr;
    if (res_to_release) {
        struct ReleaseCtx {
            void*                  res;
            UiImageHandleReleaseFn release_res;
        } rctx{res_to_release, ops.release_res};
        auto guarded_release = [](void* raw) -> int64_t {
            auto* r = static_cast<ReleaseCtx*>(raw);
            r->release_res(r->res);
            return 1;
        };
        int64_t rrc = 0;
        nm_exception_info_t rexc{};
        (void)invoke_guarded(guarded_release, &rctx, &rrc, &rexc);
    }
    return false;
}

void* dispatch_loading_screen_core(
    const nm_loading_screen_context_t*               ctx,
    void*                                            raw_ctx,
    void*                                            out_handle,
    const LiveEngineHooks::LoadingScreenDispatchOps& ops) {
    if (ctx && out_handle && g_has_loading_screen_resolver.load(std::memory_order_acquire)) {
        char custom_path_utf8[kMaxLoadingScreenPathUtf8];
        custom_path_utf8[0] = '\0';
        const int32_t resolved = LiveEngineHooks::invoke_loading_screen_resolver(
            ctx, custom_path_utf8, sizeof(custom_path_utf8));
        if (resolved != 0 && custom_path_utf8[0] != '\0') {
            uint16_t wide_path[kMaxLoadingScreenPathUtf16];
            if (utf8_to_utf16le_path(custom_path_utf8, wide_path, kMaxLoadingScreenPathUtf16)) {
                if (try_load_custom_loading_screen(out_handle, wide_path, ops)) {
                    return out_handle;
                }
                try {
                    logger_logf(
                        "WARN",
                        "[LOADSCREEN] Custom loading screen failed to load ('%s'); falling back to stock",
                        custom_path_utf8);
                } catch (...) {
                }
            }
        }
    }
    return ops.orig_pick_image ? ops.orig_pick_image(raw_ctx, out_handle) : out_handle;
}

#if defined(_WIN32)
size_t copy_wide_cstr_bounded_pod(const uint16_t* src, uint16_t* dst, size_t max_chars) noexcept {
    if (!src || !dst || max_chars == 0u) return 0u;
    size_t n = 0u;
    while (n < max_chars && src[n] != 0u) {
        dst[n] = src[n];
        ++n;
    }
    dst[n] = 0u;
    return n;
}

bool wide_buf_to_utf8(const uint16_t* wbuf, size_t wlen, char* out, size_t out_cap) noexcept {
    if (!out || out_cap == 0u) return false;
    out[0] = '\0';
    if (!wbuf || wlen == 0u) return true;
    const int written = WideCharToMultiByte(
        CP_UTF8, 0,
        reinterpret_cast<const wchar_t*>(wbuf),
        static_cast<int>(wlen),
        out,
        static_cast<int>(out_cap - 1u),
        nullptr, nullptr);
    if (written <= 0 || static_cast<size_t>(written) >= out_cap) {
        out[0] = '\0';
        return false;
    }
    out[written] = '\0';
    return true;
}

struct ExtractedAreaLoadingInfo {
    int32_t  act;
    uint16_t hash16;
    uint16_t override_flags;
    uint16_t area_id_w[kMaxWorldAreaFieldUtf16 + 1u];
    size_t   area_id_wlen;
    uint16_t area_name_w[kMaxWorldAreaFieldUtf16 + 1u];
    size_t   area_name_wlen;
    uint16_t stock_img_w[kMaxWorldAreaFieldUtf16 + 1u];
    size_t   stock_img_wlen;
    bool     has_stock_img;
};

bool extract_area_loading_info_guarded(void* raw_ctx, ExtractedAreaLoadingInfo* out) noexcept {
    if (!raw_ctx || !out) return false;
    std::memset(out, 0, sizeof(*out));
    struct ExtractCtx {
        void*                     raw_ctx;
        ExtractedAreaLoadingInfo* out;
    } ectx{raw_ctx, out};

    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<ExtractCtx*>(raw);
        const auto* ctx_bytes = static_cast<const uint8_t*>(c->raw_ctx);

        void* state = nullptr;
        std::memcpy(&state, ctx_bytes + 0x00, sizeof(state));
        if (state) {
            const auto* st_bytes = static_cast<const uint8_t*>(state);
            c->out->override_flags = static_cast<uint16_t>(st_bytes[0x88A]);
        }

        void** row_slot = nullptr;
        std::memcpy(&row_slot, ctx_bytes + 0x08, sizeof(row_slot));
        if (!row_slot) {
            return 1;
        }
        const uint8_t* row = nullptr;
        std::memcpy(&row, row_slot, sizeof(row));
        if (!row) {
            return 1;
        }

        const uint16_t* id_ptr = nullptr;
        const uint16_t* name_ptr = nullptr;
        std::memcpy(&id_ptr, row + 0x00, sizeof(id_ptr));
        std::memcpy(&name_ptr, row + 0x08, sizeof(name_ptr));
        std::memcpy(&c->out->act, row + 0x10, sizeof(c->out->act));
        std::memcpy(&c->out->hash16, row + 0x2A, sizeof(c->out->hash16));

        c->out->area_id_wlen = copy_wide_cstr_bounded_pod(id_ptr, c->out->area_id_w, kMaxWorldAreaFieldUtf16);
        c->out->area_name_wlen = copy_wide_cstr_bounded_pod(name_ptr, c->out->area_name_w, kMaxWorldAreaFieldUtf16);

        uint64_t ls_count = 0u;
        const uint16_t* const* ls_ptr = nullptr;
        std::memcpy(&ls_count, row + 0x34, sizeof(ls_count));
        std::memcpy(&ls_ptr, row + 0x3C, sizeof(ls_ptr));
        if (ls_count > 0u && ls_count < 1024u && ls_ptr) {
            const uint16_t* first_img = nullptr;
            std::memcpy(&first_img, ls_ptr, sizeof(first_img));
            if (first_img && first_img[0] != 0u) {
                c->out->stock_img_wlen = copy_wide_cstr_bounded_pod(
                    first_img, c->out->stock_img_w, kMaxWorldAreaFieldUtf16);
                c->out->has_stock_img = c->out->stock_img_wlen > 0u;
            }
        }
        return 1;
    };

    int64_t rc = 0;
    nm_exception_info_t exc{};
    const nm_status_t st = invoke_guarded(fn, &ectx, &rc, &exc);
    return st == NM_OK && rc == 1;
}

void* NM_CALL detour_area_loading_pick_image(void* ctx, void* out_handle) {
    const AreaLoadingPickImageFn orig = g_orig_area_loading_pick_image.load();
    if (!g_has_loading_screen_resolver.load(std::memory_order_acquire) ||
        g_in_loading_screen_detour || !ctx || !out_handle) {
        return orig ? orig(ctx, out_handle) : out_handle;
    }

    struct DetourCtx {
        void*                    raw_ctx;
        void*                    out_handle;
        AreaLoadingPickImageFn   orig;
        void*                    result;
        bool                     reentry_set;
        std::optional<ActiveWork> work;
    } dctx{ctx, out_handle, orig, out_handle, false, std::nullopt};

    g_loading_screen_active_calls.fetch_add(1u, std::memory_order_acq_rel);
    dctx.work.emplace();

    auto body = [](void* raw) {
        auto* d = static_cast<DetourCtx*>(raw);
        if (!d->work || !d->work->admitted()) {
            d->work.reset();
            d->result = d->orig ? d->orig(d->raw_ctx, d->out_handle) : d->out_handle;
            return;
        }

        g_in_loading_screen_detour = true;
        d->reentry_set = true;

        ExtractedAreaLoadingInfo info{};
        const bool extracted = extract_area_loading_info_guarded(d->raw_ctx, &info);
        char area_id_utf8[kMaxWorldAreaFieldUtf8];
        char area_name_utf8[kMaxWorldAreaFieldUtf8];
        char stock_img_utf8[kMaxWorldAreaFieldUtf8];
        area_id_utf8[0]   = '\0';
        area_name_utf8[0] = '\0';
        stock_img_utf8[0] = '\0';

        nm_loading_screen_context_t ls_ctx{};
        ls_ctx.struct_size    = static_cast<uint32_t>(sizeof(nm_loading_screen_context_t));
        ls_ctx.area_id_utf8   = area_id_utf8;
        ls_ctx.area_name_utf8 = area_name_utf8;
        ls_ctx.stock_image_utf8 = nullptr;

        if (extracted) {
            ls_ctx.act            = info.act;
            ls_ctx.hash16         = info.hash16;
            ls_ctx.override_flags = info.override_flags;
            (void)wide_buf_to_utf8(info.area_id_w, info.area_id_wlen, area_id_utf8, sizeof(area_id_utf8));
            (void)wide_buf_to_utf8(info.area_name_w, info.area_name_wlen, area_name_utf8, sizeof(area_name_utf8));
            if (info.has_stock_img &&
                wide_buf_to_utf8(info.stock_img_w, info.stock_img_wlen, stock_img_utf8, sizeof(stock_img_utf8)) &&
                stock_img_utf8[0] != '\0') {
                ls_ctx.stock_image_utf8 = stock_img_utf8;
            }
        }

        LiveEngineHooks::LoadingScreenDispatchOps ops{};
        ops.orig_pick_image = d->orig;
        ops.from_cstr       = g_ui_image_handle_from_cstr.load(std::memory_order_acquire);
        ops.sync_load       = g_ui_image_sync_load.load(std::memory_order_acquire);
        ops.release_res     = g_ui_image_handle_release.load(std::memory_order_acquire);

        d->result = dispatch_loading_screen_core(
            extracted ? &ls_ctx : nullptr,
            d->raw_ctx,
            d->out_handle,
            ops);

        g_in_loading_screen_detour = false;
        d->reentry_set = false;
        d->work.reset();
    };

    auto cleanup = [](void* raw) {
        auto* d = static_cast<DetourCtx*>(raw);
        if (d->reentry_set) {
            g_in_loading_screen_detour = false;
            d->reentry_set = false;
        }
        d->work.reset();
        g_loading_screen_active_calls.fetch_sub(1u, std::memory_order_release);
    };

    invoke_with_seh_finally(body, cleanup, &dctx);
    return dctx.result;
}

template <typename Fn>
bool resolve_verified_code_symbol(
    nm_build_id_t build_id,
    uint64_t      image_base,
    const char*   symbol_name,
    Fn*           out_fn) noexcept {
    if (!out_fn) return false;
    *out_fn = nullptr;
    const EmbeddedSymbol* sym = find_symbol(build_id, symbol_name);
    if (!sym || sym->rva == 0u || sym->status == NM_SYM_STATUS_UNVERIFIED) {
        return false;
    }
    const uint64_t addr = image_base + sym->rva;
    if (!is_ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 16u)) {
        return false;
    }
    if (sym->expected_bytes_hex && sym->expected_bytes_hex[0] != '\0') {
        if (nm_verify_bytes(addr, sym->expected_bytes_hex) != NM_OK) {
            return false;
        }
    }
    *out_fn = reinterpret_cast<Fn>(static_cast<uintptr_t>(addr));
    return true;
}

void arm_loading_screen_hook(
    nm_build_id_t build_id,
    uint64_t      image_base,
    HookEngine&   hooks) {
    UiImageHandleFromCStrFn from_cstr = nullptr;
    UiImageSyncLoadFn       sync_load = nullptr;
    UiImageHandleReleaseFn  release_res = nullptr;

    const bool ok_helpers =
        resolve_verified_code_symbol(build_id, image_base, "ui.image_handle_from_cstr", &from_cstr) &&
        resolve_verified_code_symbol(build_id, image_base, "ui.image_sync_load", &sync_load) &&
        resolve_verified_code_symbol(build_id, image_base, "ui.image_handle_release", &release_res);
    if (!ok_helpers) {
        logger_logf(
            "WARN",
            "[LOADSCREEN] Skipping AreaLoadingState::PickImage hook (helper verification failed)");
        return;
    }

    g_ui_image_handle_from_cstr.store(from_cstr, std::memory_order_release);
    g_ui_image_sync_load.store(sync_load, std::memory_order_release);
    g_ui_image_handle_release.store(release_res, std::memory_order_release);

    std::vector<nm_hook_handle_t> tmp;
    const bool ok = arm_live_hook(
        build_id,
        image_base,
        hooks,
        tmp,
        "frame.area_loading_pick_image",
        reinterpret_cast<void*>(&detour_area_loading_pick_image),
        g_orig_area_loading_pick_image,
        HookEngine::ContinuationLifetime::UntilUnload);
    if (ok && !tmp.empty()) {
        g_loading_screen_hook_handle = tmp.back();
    } else {
        g_ui_image_handle_from_cstr.store(nullptr, std::memory_order_release);
        g_ui_image_sync_load.store(nullptr, std::memory_order_release);
        g_ui_image_handle_release.store(nullptr, std::memory_order_release);
    }
    logger_logf(
        "INFO",
        "[LOADSCREEN] Armed AreaLoadingState::PickImage hook (%s)",
        ok ? "OK" : "SKIP");
}
#endif

bool reset_loading_screen_hook() noexcept {
    if (!LiveEngineHooks::drain_loading_screen_calls(500u)) {
        try {
            logger_logf(
                "WARN",
                "[LOADSCREEN] AreaLoadingState::PickImage detour still active after 500ms drain; keeping trampoline");
        } catch (...) {
        }
        return false;
    }
#if defined(_WIN32)
    g_ui_image_handle_from_cstr.store(nullptr, std::memory_order_release);
    g_ui_image_sync_load.store(nullptr, std::memory_order_release);
    g_ui_image_handle_release.store(nullptr, std::memory_order_release);
#endif
    return true;
}

} // namespace

nm_status_t LiveEngineHooks::set_loading_screen_resolver(
    nm_loading_screen_resolver_t resolver,
    void*                        user_data) {
    {
        std::lock_guard<std::mutex> lock(g_loading_screen_mutex);
        g_loading_screen_resolver = resolver;
        g_loading_screen_ud       = resolver ? user_data : nullptr;
        g_has_loading_screen_resolver.store(resolver != nullptr, std::memory_order_release);
    }
    if (!resolver) {
        if (g_in_loading_screen_cb || !drain_loading_screen_callbacks(500u)) {
            return NM_ERR_QUEUE_FULL;
        }
    }
    return NM_OK;
}

bool LiveEngineHooks::has_loading_screen_resolver_for_tests() noexcept {
    return g_has_loading_screen_resolver.load(std::memory_order_acquire);
}

bool LiveEngineHooks::drain_loading_screen_calls(uint32_t timeout_ms) noexcept {
    const auto deadline =
        std::chrono::steady_clock::now() + std::chrono::milliseconds(timeout_ms);
    while (g_loading_screen_active_calls.load(std::memory_order_acquire) != 0u) {
        if (std::chrono::steady_clock::now() >= deadline) {
            return false;
        }
        std::this_thread::yield();
    }
    return true;
}

int32_t LiveEngineHooks::invoke_loading_screen_resolver(
    const nm_loading_screen_context_t* ctx,
    char*                              out_path_utf8,
    size_t                             out_cap) noexcept {
    if (!ctx || !out_path_utf8 || out_cap < 2u) {
        return 0;
    }
    out_path_utf8[0] = '\0';

    nm_loading_screen_resolver_t cb = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_loading_screen_mutex);
        cb = g_loading_screen_resolver;
        ud = g_loading_screen_ud;
        if (cb) {
            g_loading_screen_cb_inflight.fetch_add(1u, std::memory_order_acq_rel);
        }
    }
    if (!cb) {
        return 0;
    }

    struct ResolverCtx {
        nm_loading_screen_resolver_t       cb;
        const nm_loading_screen_context_t* ctx;
        char*                              out_path;
        size_t                             out_cap;
        void*                              ud;
        int32_t                            result;
        bool                               prev_in_cb;
    } rctx{cb, ctx, out_path_utf8, out_cap, ud, 0, g_in_loading_screen_cb};

    g_in_loading_screen_cb = true;
    auto body = [](void* raw) {
        auto* c = static_cast<ResolverCtx*>(raw);
        try {
            c->result = c->cb(c->ctx, c->out_path, c->out_cap, c->ud);
            c->out_path[c->out_cap - 1u] = '\0';
        } catch (...) {
            c->out_path[0] = '\0';
            c->result = 0;
        }
    };
    auto cleanup = [](void* raw) {
        auto* c = static_cast<ResolverCtx*>(raw);
        g_in_loading_screen_cb = c->prev_in_cb;
        g_loading_screen_cb_inflight.fetch_sub(1u, std::memory_order_release);
    };
    invoke_with_seh_finally(body, cleanup, &rctx);
    return rctx.result;
}

void* LiveEngineHooks::dispatch_loading_screen_pick_image_for_tests(
    const nm_loading_screen_context_t* ctx,
    void*                              raw_ctx,
    void*                              out_handle,
    const LoadingScreenDispatchOps&    ops) {
    return dispatch_loading_screen_core(ctx, raw_ctx, out_handle, ops);
}

} // namespace nativemods
