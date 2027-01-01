#pragma once

#include <cstddef>
#include <cstdint>
#include <string>

namespace nativemods {

// Records the attach timestamp (safe to call from DllMain under loader lock).
void logger_mark_attach_time() noexcept;

// Elapsed milliseconds since logger_mark_attach_time() (or first log call).
double logger_elapsed_ms() noexcept;

// Initializes the file logger (uses NATIVEMODS_LOG_PATH if set, otherwise <dir_utf8>/nativemods-shim.log).
// Safe to call outside DllMain; idempotent once opened unless force_reopen is true.
void logger_init(const std::string& default_dir_utf8, bool force_reopen = false);

// Appends one timestamped line "[+<ms>ms] [<level>] <msg>\n" and flushes immediately.
void logger_logf(const char* level, const char* fmt, ...);

// Best-effort crash/VEH-safe raw write: never allocates, never blocks on the logger mutex.
// Uses a trivially-destructible atomic_flag and writes directly to the log handle/fd if unlocked; drops silently if busy.
void logger_try_write_raw_noalloc(const char* data, size_t len) noexcept;

// Copies native shim log lines with seq > since_seq as UTF-8 '\n'-delimited bytes.
// Always sets *out_next_seq (if non-null) to the highest sequence copied (or current head when empty).
// If written == 0 and the next entry exceeds capacity, sets *out_too_small = true (if non-null) and returns entry size.
size_t logger_read_since(
    uint64_t  since_seq,
    char*     out_buf,
    size_t    capacity,
    uint64_t* out_next_seq,
    bool*     out_too_small = nullptr);

// Flushes and closes the active log handle.
void logger_close();

// Self-contained FIPS 180-4 SHA-256 helpers (zero external crypto DLL dependencies).
std::string sha256_hex_bytes(const uint8_t* data, size_t len);
bool sha256_hex_file_utf8(const char* path_utf8, std::string& out_hex);
#if defined(_WIN32)
bool sha256_hex_file_wide(const wchar_t* path_wide, std::string& out_hex);
#endif

} // namespace nativemods
