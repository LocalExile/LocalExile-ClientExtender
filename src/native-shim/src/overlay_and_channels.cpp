#include "overlay_and_channels.hpp"
#include "exception_wall.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <cctype>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string_view>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#endif

namespace nativemods {

namespace {

// A C++ provider must not unwind through a buffer deleter or interrupt teardown.
void release_overlay_bytes(nm_file_overlay_free_t release, uint8_t* bytes, void* context) noexcept {
    try {
        if (release) release(bytes, context);
    } catch (...) {
        std::fputs("Overlay buffer release threw an exception.\n", stderr);
    }
}

bool is_safe_relative_virtual_path(const std::string& normalized) {
    if (normalized.empty()) return false;
    if (normalized[0] == '/' || normalized.find(':') != std::string::npos) return false;
    if (normalized.find("..") != std::string::npos) {
        size_t pos = 0;
        while ((pos = normalized.find("..", pos)) != std::string::npos) {
            const bool left_ok = (pos == 0 || normalized[pos - 1] == '/');
            const bool right_ok = (pos + 2 == normalized.size() || normalized[pos + 2] == '/');
            if (left_ok && right_ok) return false;
            pos += 2;
        }
    }
    return true;
}

enum class PoeTextFormat {
    None,
    Utf16LeBomCrlf,
    Utf16LeNoBomCrlf,
};

// Matches ClientTextEncoding in FileOverlayTypes.cs:
//   - 12 BOM + CRLF extensions: .ui .ot .otc .it .itc .ao .aoc .act .epk .ddt .pet .trl
//   -  3 no-BOM + CRLF extensions: .sm .mat .amd
PoeTextFormat classify_poe_utf16_text_extension(const std::string& normalized_path) {
    const size_t dot = normalized_path.rfind('.');
    if (dot == std::string::npos) return PoeTextFormat::None;
    const std::string_view ext(normalized_path.data() + dot, normalized_path.size() - dot);
    if (ext == ".ui" || ext == ".ot" || ext == ".otc" || ext == ".it" || ext == ".itc" ||
        ext == ".ao" || ext == ".aoc" || ext == ".act" || ext == ".epk" || ext == ".ddt" ||
        ext == ".pet" || ext == ".trl") {
        return PoeTextFormat::Utf16LeBomCrlf;
    }
    if (ext == ".sm" || ext == ".mat" || ext == ".amd") {
        return PoeTextFormat::Utf16LeNoBomCrlf;
    }
    return PoeTextFormat::None;
}

constexpr uint64_t kMaxDiskTextBytes = 32ull * 1024 * 1024;

bool is_poe_utf16_text_extension(const std::string& normalized_path) {
    return classify_poe_utf16_text_extension(normalized_path) != PoeTextFormat::None;
}

void transcode_utf8_to_utf16le_crlf(
    const uint8_t*        data,
    size_t                size,
    bool                  include_bom,
    std::vector<uint8_t>& out) {
    out.clear();
    size_t i = 0;
    while (i + 3 <= size && data[i] == 0xEFu && data[i + 1] == 0xBBu && data[i + 2] == 0xBFu) {
        i += 3;
    }

    out.reserve((include_bom ? 2u : 0u) + (size - i) * 2 + 16);
    if (include_bom) {
        out.push_back(0xFFu);
        out.push_back(0xFEu);
    }

    auto push_u16 = [&out](uint16_t cu) {
        out.push_back(static_cast<uint8_t>(cu & 0xFFu));
        out.push_back(static_cast<uint8_t>((cu >> 8) & 0xFFu));
    };

    while (i < size) {
        uint32_t cp = 0;
        const uint8_t b0 = data[i];
        if (b0 < 0x80u) {
            cp = b0;
            ++i;
        } else if ((b0 & 0xE0u) == 0xC0u && i + 1 < size && (data[i + 1] & 0xC0u) == 0x80u) {
            cp = ((static_cast<uint32_t>(b0 & 0x1Fu)) << 6) | (data[i + 1] & 0x3Fu);
            i += 2;
        } else if ((b0 & 0xF0u) == 0xE0u && i + 2 < size &&
                   (data[i + 1] & 0xC0u) == 0x80u && (data[i + 2] & 0xC0u) == 0x80u) {
            cp = ((static_cast<uint32_t>(b0 & 0x0Fu)) << 12) |
                 ((static_cast<uint32_t>(data[i + 1] & 0x3Fu)) << 6) |
                 (data[i + 2] & 0x3Fu);
            i += 3;
        } else if ((b0 & 0xF8u) == 0xF0u && i + 3 < size &&
                   (data[i + 1] & 0xC0u) == 0x80u && (data[i + 2] & 0xC0u) == 0x80u &&
                   (data[i + 3] & 0xC0u) == 0x80u) {
            cp = ((static_cast<uint32_t>(b0 & 0x07u)) << 18) |
                 ((static_cast<uint32_t>(data[i + 1] & 0x3Fu)) << 12) |
                 ((static_cast<uint32_t>(data[i + 2] & 0x3Fu)) << 6) |
                 (data[i + 3] & 0x3Fu);
            i += 4;
        } else {
            cp = 0xFFFDu;
            ++i;
        }

        if (cp == '\r') {
            if (i < size && data[i] == '\n') {
                ++i;
            }
            push_u16('\r');
            push_u16('\n');
        } else if (cp == '\n') {
            push_u16('\r');
            push_u16('\n');
        } else if (cp <= 0xFFFFu) {
            push_u16(static_cast<uint16_t>(cp));
        } else if (cp <= 0x10FFFFu) {
            cp -= 0x10000u;
            push_u16(static_cast<uint16_t>(0xD800u + (cp >> 10)));
            push_u16(static_cast<uint16_t>(0xDC00u + (cp & 0x3FFu)));
        } else {
            push_u16(0xFFFDu);
        }
    }
}

void transcode_utf16be_to_utf16le_crlf(
    const uint8_t*        data,
    size_t                size,
    size_t                start_offset,
    bool                  include_bom,
    std::vector<uint8_t>& out) {
    out.clear();
    out.reserve((include_bom ? 2u : 0u) + (size - start_offset) + 16);
    if (include_bom) {
        out.push_back(0xFFu);
        out.push_back(0xFEu);
    }

    auto push_u16 = [&out](uint16_t cu) {
        out.push_back(static_cast<uint8_t>(cu & 0xFFu));
        out.push_back(static_cast<uint8_t>((cu >> 8) & 0xFFu));
    };

    size_t i = start_offset;
    while (i + 1 < size) {
        const uint16_t cu = static_cast<uint16_t>((static_cast<uint16_t>(data[i]) << 8) | data[i + 1]);
        i += 2;
        if (cu == static_cast<uint16_t>('\r')) {
            if (i + 1 < size) {
                const uint16_t next_cu = static_cast<uint16_t>((static_cast<uint16_t>(data[i]) << 8) | data[i + 1]);
                if (next_cu == static_cast<uint16_t>('\n')) {
                    i += 2;
                }
            }
            push_u16('\r');
            push_u16('\n');
        } else if (cu == static_cast<uint16_t>('\n')) {
            push_u16('\r');
            push_u16('\n');
        } else {
            push_u16(cu);
        }
    }
}

void normalize_utf16le_crlf(
    const uint8_t*        data,
    size_t                size,
    size_t                start_offset,
    bool                  include_bom,
    std::vector<uint8_t>& out) {
    out.clear();
    out.reserve((include_bom ? 2u : 0u) + (size - start_offset) + 16);
    if (include_bom) {
        out.push_back(0xFFu);
        out.push_back(0xFEu);
    }

    auto push_u16 = [&out](uint16_t cu) {
        out.push_back(static_cast<uint8_t>(cu & 0xFFu));
        out.push_back(static_cast<uint8_t>((cu >> 8) & 0xFFu));
    };

    size_t i = start_offset;
    while (i + 1 < size) {
        const uint16_t cu = static_cast<uint16_t>(static_cast<uint16_t>(data[i]) | (static_cast<uint16_t>(data[i + 1]) << 8));
        i += 2;
        if (cu == static_cast<uint16_t>('\r')) {
            if (i + 1 < size) {
                const uint16_t next_cu = static_cast<uint16_t>(
                    static_cast<uint16_t>(data[i]) | (static_cast<uint16_t>(data[i + 1]) << 8));
                if (next_cu == static_cast<uint16_t>('\n')) {
                    i += 2;
                }
            }
            push_u16('\r');
            push_u16('\n');
        } else if (cu == static_cast<uint16_t>('\n')) {
            push_u16('\r');
            push_u16('\n');
        } else {
            push_u16(cu);
        }
    }
    if (i < size) {
        out.push_back(data[i]);
    }
}

bool has_bare_lf_utf16le(const uint8_t* data, size_t size, size_t start_offset) {
    uint16_t prev = 0;
    for (size_t i = start_offset; i + 1 < size; i += 2) {
        const uint16_t cu = static_cast<uint16_t>(static_cast<uint16_t>(data[i]) | (static_cast<uint16_t>(data[i + 1]) << 8));
        if (cu == static_cast<uint16_t>('\n') && prev != static_cast<uint16_t>('\r')) {
            return true;
        }
        if (prev == static_cast<uint16_t>('\r') && cu != static_cast<uint16_t>('\n')) {
            return true;
        }
        prev = cu;
    }
    return prev == static_cast<uint16_t>('\r');
}

// Normalizes PoE 3.29 text overlays to the exact encoding expected for their extension:
//   - Utf16LeNoBomCrlf (.sm, .mat, .amd): strips any FF FE / FE FF / EF BB BF BOM, transcodes BE/UTF-8 to BOM-less UTF-16LE + CRLF.
//   - Utf16LeBomCrlf (.ui, .ot, ...): ensures FF FE BOM is present, transcodes UTF-16BE / UTF-8 to UTF-16LE+BOM+CRLF.
// Returns true if `out` was populated (modified), or false if `data` is already in exact target format.
bool try_normalize_poe_text(
    const std::string&    normalized_path,
    const uint8_t*        data,
    size_t                size,
    std::vector<uint8_t>& out) {
    out.clear();
    if (!data || size == 0) return false;
    const PoeTextFormat fmt = classify_poe_utf16_text_extension(normalized_path);
    if (fmt == PoeTextFormat::None) return false;

    const bool want_bom = (fmt == PoeTextFormat::Utf16LeBomCrlf);

    // 1. UTF-16LE BOM (FF FE)
    if (size >= 2 && data[0] == 0xFFu && data[1] == 0xFEu) {
        size_t start = 2;
        while (start + 1 < size && data[start] == 0xFFu && data[start + 1] == 0xFEu) {
            start += 2;
        }
        if (want_bom && start == 2 && !has_bare_lf_utf16le(data, size, start)) {
            return false; // Already single FF FE BOM UTF-16LE + CRLF
        }
        normalize_utf16le_crlf(data, size, start, want_bom, out);
        return true;
    }

    // 2. UTF-16BE BOM (FE FF)
    if (size >= 2 && data[0] == 0xFEu && data[1] == 0xFFu) {
        size_t start = 2;
        while (start + 1 < size && data[start] == 0xFEu && data[start + 1] == 0xFFu) {
            start += 2;
        }
        transcode_utf16be_to_utf16le_crlf(data, size, start, want_bom, out);
        return true;
    }

    // 3. UTF-8 BOM (EF BB BF)
    if (size >= 3 && data[0] == 0xEFu && data[1] == 0xBBu && data[2] == 0xBFu) {
        transcode_utf8_to_utf16le_crlf(data, size, want_bom, out);
        return true;
    }

    // 4. BOM-less UTF-16LE (contains NUL bytes)
    if (std::memchr(data, 0, size) != nullptr) {
        if (!want_bom && !has_bare_lf_utf16le(data, size, 0)) {
            return false; // Already BOM-less UTF-16LE + CRLF
        }
        normalize_utf16le_crlf(data, size, 0, want_bom, out);
        return true;
    }

    // 5. Plain UTF-8 / ASCII without BOM
    transcode_utf8_to_utf16le_crlf(data, size, want_bom, out);
    return true;
}

void maybe_transcode_poe_text_inplace(const std::string& normalized_path, std::vector<uint8_t>& bytes) {
    std::vector<uint8_t> normalized;
    if (try_normalize_poe_text(normalized_path, bytes.data(), bytes.size(), normalized)) {
        bytes = std::move(normalized);
    }
}

#if defined(_WIN32)
std::wstring utf8_to_wide_local(const std::string& s) {
    if (s.empty()) return {};
    const int needed = MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), nullptr, 0);
    if (needed <= 0) return {};
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.c_str(), static_cast<int>(s.size()), out.data(), needed);
    return out;
}

std::string wide_to_utf8_local(const wchar_t* ptr, size_t len) {
    if (!ptr || len == 0) return {};
    const int needed = WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ptr, static_cast<int>(len), out.data(), needed, nullptr, nullptr);
    return out;
}

void walk_dir_win32(
    const std::string&                                            disk_dir,
    const std::string&                                            rel_prefix,
    std::unordered_map<std::string, OverlayIndex::DiskFileEntry>& out_files,
    size_t&                                                       skipped_links) {
    std::string search = disk_dir;
    if (!search.empty() && search.back() != '\\' && search.back() != '/') {
        search.push_back('\\');
    }
    const std::string base_dir = search;
    search.push_back('*');

    WIN32_FIND_DATAW fd{};
    // Basic info (no 8.3 names) + large fetch: fewer directory round trips on overlays of a million files.
    HANDLE h = FindFirstFileExW(utf8_to_wide_local(search).c_str(), FindExInfoBasic, &fd, FindExSearchNameMatch,
                                nullptr, FIND_FIRST_EX_LARGE_FETCH);
    if (h == INVALID_HANDLE_VALUE) {
        const auto err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND) return;
        // Below the root, one unlistable, just-removed or over-long directory must not cost the mount its other files.
        if (!rel_prefix.empty()) {
            logger_logf("WARN", "[OVERLAY] Skipping unreadable directory '%s' (error %lu)", disk_dir.c_str(),
                        static_cast<unsigned long>(err));
            return;
        }
        throw std::system_error(err, std::system_category());
    }

    std::unique_ptr<void, decltype(&FindClose)> search_handle(h, FindClose);
    do {
        if (std::wcscmp(fd.cFileName, L".") == 0 || std::wcscmp(fd.cFileName, L"..") == 0) {
            continue;
        }
        const std::string name_u8 = wide_to_utf8_local(fd.cFileName, std::wcslen(fd.cFileName));
        if (name_u8.empty()) {
            continue;
        }
        const std::string child_disk = base_dir + name_u8;
        const std::string child_rel = rel_prefix.empty() ? name_u8 : (rel_prefix + "/" + name_u8);

        if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) {
            ++skipped_links;
            continue;
        }
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
            walk_dir_win32(child_disk, child_rel, out_files, skipped_links);
        } else {
            const std::string norm = OverlayAndChannels::normalize_virtual_path(child_rel.c_str());
            if (!is_safe_relative_virtual_path(norm)) {
                continue;
            }
            const uint64_t raw_sz = (static_cast<uint64_t>(fd.nFileSizeHigh) << 32) |
                                    static_cast<uint64_t>(fd.nFileSizeLow);
            if (raw_sz > kMaxDiskTextBytes && is_poe_utf16_text_extension(norm)) continue;
            OverlayIndex::DiskFileEntry& entry = out_files[norm];
            if (!entry.resolved_path.empty() && entry.resolved_path <= child_disk) continue;
            entry.resolved_path = child_disk;
            entry.is_utf16_text = is_poe_utf16_text_extension(norm);
            entry.served_size = entry.is_utf16_text ? OverlayIndex::kServedSizeUnknown : static_cast<size_t>(raw_sz);
        }
    } while (FindNextFileW(h, &fd));
    const auto err = GetLastError();
    if (err != ERROR_NO_MORE_FILES) throw std::system_error(err, std::system_category());

}

// Opens an indexed file for reading. The scan skips links, so a link put in the file's place afterwards is refused
// too (opened as the link itself it would read as an empty file).
HANDLE open_indexed_file_win32(const std::string& path_utf8, uint64_t& size) {
    HANDLE h = CreateFileW(utf8_to_wide_local(path_utf8).c_str(), GENERIC_READ,
                           FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (h == INVALID_HANDLE_VALUE) return h;
    BY_HANDLE_FILE_INFORMATION info{};
    if (!GetFileInformationByHandle(h, &info) ||
        (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) != 0) {
        CloseHandle(h);
        return INVALID_HANDLE_VALUE;
    }
    size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    return h;
}
#endif

} // namespace

OverlayAndChannels::ScopedOverlayIndex OverlayAndChannels::acquire_index() const noexcept {
    return active_index_.load();
}

std::string OverlayAndChannels::normalize_virtual_path(const char* path) {
    if (!path) return {};
    std::string out;
    out.reserve(std::strlen(path));
    for (const unsigned char* p = reinterpret_cast<const unsigned char*>(path); *p != 0; ++p) {
        char c = (*p == '\\') ? '/' : static_cast<char>(*p >= 'A' && *p <= 'Z' ? *p + ('a' - 'A') : *p);
        if (c == '/' && out.empty()) {
            continue;
        }
        out.push_back(c);
    }
    return out;
}

uint64_t OverlayAndChannels::hash_virtual_path_ci_utf8(const char* ptr, size_t len) noexcept {
    if (!ptr || len == 0) return 0;
    uint64_t h = 14695981039346656037ULL;
    bool started = false;
    for (size_t i = 0; i < len; ++i) {
        uint8_t c = static_cast<uint8_t>(ptr[i]);
        if (c == '\\') {
            c = '/';
        } else if (c >= 'A' && c <= 'Z') {
            c = static_cast<uint8_t>(c + ('a' - 'A'));
        }
        if (!started) {
            if (c == '/') continue;
            started = true;
        }
        h ^= c;
        h *= 1099511628211ULL;
    }
    if (!started) return 0;
    return (h == 0) ? 1ULL : h;
}

uint64_t OverlayAndChannels::hash_virtual_path_ci_wide(const wchar_t* ptr, size_t len) noexcept {
    if (!ptr || len == 0) return 0;
    uint64_t h = 14695981039346656037ULL;
    bool started = false;
    for (size_t i = 0; i < len; ++i) {
        uint32_t ch = static_cast<uint32_t>(ptr[i]);
        if (ch == L'\\') {
            ch = L'/';
        } else if (ch >= L'A' && ch <= L'Z') {
            ch += static_cast<uint32_t>(L'a' - L'A');
        }
        if (!started) {
            if (ch == L'/') continue;
            started = true;
        }
        if (ch >= 0xD800 && ch <= 0xDBFF && i + 1 < len && ptr[i + 1] >= 0xDC00 && ptr[i + 1] <= 0xDFFF) {
            ch = 0x10000 + ((ch - 0xD800) << 10) + (ptr[++i] - 0xDC00);
        } else if (ch >= 0xD800 && ch <= 0xDFFF) {
            ch = 0xFFFD;  // a lone surrogate, as the UTF-8 conversion of the indexed name writes it
        }
        if (ch >= 0x10000) {
            h ^= 0xF0u | (ch >> 18);
            h *= 1099511628211ULL;
            h ^= 0x80u | ((ch >> 12) & 0x3Fu);
            h *= 1099511628211ULL;
            h ^= 0x80u | ((ch >> 6) & 0x3Fu);
            h *= 1099511628211ULL;
            h ^= 0x80u | (ch & 0x3Fu);
            h *= 1099511628211ULL;
        } else if (ch < 0x80u) {
            h ^= static_cast<uint8_t>(ch);
            h *= 1099511628211ULL;
        } else if (ch < 0x800u) {
            h ^= static_cast<uint8_t>(0xC0u | (ch >> 6));
            h *= 1099511628211ULL;
            h ^= static_cast<uint8_t>(0x80u | (ch & 0x3Fu));
            h *= 1099511628211ULL;
        } else {
            h ^= static_cast<uint8_t>(0xE0u | (ch >> 12));
            h *= 1099511628211ULL;
            h ^= static_cast<uint8_t>(0x80u | ((ch >> 6) & 0x3Fu));
            h *= 1099511628211ULL;
            h ^= static_cast<uint8_t>(0x80u | (ch & 0x3Fu));
            h *= 1099511628211ULL;
        }
    }
    if (!started) return 0;
    return (h == 0) ? 1ULL : h;
}

void OverlayAndChannels::index_disk_directory(
    const std::string&                                            root_dir,
    std::unordered_map<std::string, OverlayIndex::DiskFileEntry>& out_files,
    size_t&                                                       skipped_links) {
    if (root_dir.empty()) {
        return;
    }

#if defined(_WIN32)
    const auto attrs = GetFileAttributesW(utf8_to_wide_local(root_dir).c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES) {
        const auto err = GetLastError();
        if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND) return;
        throw std::system_error(err, std::system_category());
    }
    if (!(attrs & FILE_ATTRIBUTE_DIRECTORY)) throw std::system_error(ERROR_DIRECTORY, std::system_category());
    walk_dir_win32(root_dir, std::string{}, out_files, skipped_links);
#else
    namespace fs = std::filesystem;
    fs::path root(root_dir);
    if (!fs::exists(root)) return;
    // One unlistable subdirectory must not cost the mount its other files.
    for (fs::recursive_directory_iterator it(root, fs::directory_options::skip_permission_denied), end; it != end; ++it) {
        if (it->is_symlink()) {
            ++skipped_links;
            continue;
        }
        if (!it->is_regular_file()) continue;
        const fs::path rel = it->path().lexically_relative(root);
        const std::string norm = normalize_virtual_path(rel.generic_string().c_str());
        if (!is_safe_relative_virtual_path(norm)) {
            continue;
        }
        const auto raw_sz = it->file_size();
        if (raw_sz > kMaxDiskTextBytes && is_poe_utf16_text_extension(norm)) continue;
        OverlayIndex::DiskFileEntry& entry = out_files[norm];
        if (!entry.resolved_path.empty() && entry.resolved_path <= it->path().string()) continue;
        entry.resolved_path = it->path().string();
        entry.is_utf16_text = is_poe_utf16_text_extension(norm);
        entry.served_size = entry.is_utf16_text ? OverlayIndex::kServedSizeUnknown : static_cast<size_t>(raw_sz);
    }
#endif
}

size_t OverlayAndChannels::served_size_of(const std::string& normalized, const OverlayIndex::DiskFileEntry& entry) {
    size_t size = entry.served_size.load(std::memory_order_relaxed);
    if (size != OverlayIndex::kServedSizeUnknown) {
        return size;
    }
    // First size query of a text file: its served size is the size after normalization (racing threads compute the same).
    std::vector<uint8_t> bytes;
    if (!read_disk_file(normalized, entry, bytes)) {
        return OverlayIndex::kServedSizeUnknown;  // Retry a transient read failure on the next query.
    }
    return bytes.size();  // read_disk_file stored it
}

void OverlayAndChannels::rebuild_index_locked() {
    auto next = std::make_shared<OverlayIndex>();
    next->generation = ++index_generation_;

    // Later directories take precedence (LIFO), so they are searched first.
    for (auto it = overlay_dirs_.rbegin(); it != overlay_dirs_.rend(); ++it) {
        if (!it->files || it->files->empty()) continue;
        next->disk_dirs.push_back(it->files);
        next->disk_filters.push_back(it->hashes);
    }

    bool unfiltered = false;
    for (const auto& cb : overlays_) {
        if (!cb.has_path_filter) {
            unfiltered = true;
        } else {
            for (const auto& path : cb.known_paths) {
                const uint64_t h = hash_virtual_path_ci_utf8(path.data(), path.size());
                if (h != 0) {
                    next->callback_hashes.insert(h);
                }
            }
        }
    }

    next->has_unfiltered_callbacks = unfiltered;
    next->empty = !unfiltered && next->callback_hashes.empty() && next->disk_dirs.empty();

    active_index_.store(std::move(next));
}

bool OverlayAndChannels::read_disk_file(const std::string& normalized, const OverlayIndex::DiskFileEntry& entry,
                                        std::vector<uint8_t>& out_bytes) try {
    const auto& resolved_path = entry.resolved_path;
    // Worst case: each raw LF expands to four bytes, plus a two-byte BOM.
    const uint64_t limit = entry.is_utf16_text ? kMaxDiskTextBytes : out_bytes.max_size();
    out_bytes.clear();
#if defined(_WIN32)
    uint64_t file_size = 0;
    HANDLE h = open_indexed_file_win32(resolved_path, file_size);
    if (h == INVALID_HANDLE_VALUE) {
        return false;
    }
    std::unique_ptr<void, decltype(&CloseHandle)> handle(h, CloseHandle);
    if (file_size > limit) {
        return false;
    }
    const size_t total = static_cast<size_t>(file_size);
    out_bytes.resize(total);
    size_t offset = 0;
    while (offset < total) {
        const DWORD chunk = static_cast<DWORD>(std::min<size_t>(total - offset, 0x40000000u));
        DWORD read_now = 0;
        if (!ReadFile(h, out_bytes.data() + offset, chunk, &read_now, nullptr) || read_now == 0) {
            out_bytes.clear();
            return false;
        }
        offset += read_now;
    }

#else
    std::error_code ec;
    if (std::filesystem::is_symlink(resolved_path, ec) || ec) return false;
    std::ifstream ifs(resolved_path, std::ios::binary | std::ios::ate);
    if (!ifs) return false;
    const std::streamoff sz = ifs.tellg();
    if (static_cast<uint64_t>(sz) > limit) return false;
    ifs.seekg(0, std::ios::beg);
    out_bytes.resize(static_cast<size_t>(sz));
    if (sz > 0 && !ifs.read(reinterpret_cast<char*>(out_bytes.data()), sz)) {
        out_bytes.clear();
        return false;
    }
#endif
    if (entry.is_utf16_text) maybe_transcode_poe_text_inplace(normalized, out_bytes);
    // The file may have been replaced since the scan: later size queries report what was just served.
    entry.served_size.store(out_bytes.size(), std::memory_order_relaxed);
    return true;
} catch (const std::bad_alloc&) {
    out_bytes.clear();
    return false;
}

nm_status_t OverlayAndChannels::register_file_overlay(
    nm_file_overlay_callback_t cb,
    nm_file_overlay_free_t     free_cb,
    void*                      user_data,
    uint64_t*                  out_token) try {
    if (cb == nullptr || out_token == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    const uint64_t token = next_token_++;
    OverlayEntry entry{};
    entry.token = token;
    entry.cb = cb;
    entry.free_cb = free_cb;
    entry.user_data = user_data;
    entry.has_path_filter = false;
    overlays_.push_back(std::move(entry));
    try {
        rebuild_index_locked();
    } catch (...) {
        overlays_.pop_back();
        throw;
    }
    *out_token = token;
    return NM_OK;
} catch (const std::bad_alloc&) {
    return NM_ERR_ALLOC_FAILED;
}

nm_status_t OverlayAndChannels::unregister_file_overlay(uint64_t token) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = std::find_if(overlays_.begin(), overlays_.end(), [token](const auto& e) { return e.token == token; });
    if (it == overlays_.end()) return NM_ERR_INVALID_ARG;
    overlays_.erase(it);
    try {
        rebuild_index_locked();
    } catch (const std::bad_alloc&) {
        // The old filter is a safe superset. Never restore a disposed callback.
    }
    return NM_OK;
}

nm_status_t OverlayAndChannels::set_file_overlay_known_paths(
    uint64_t           token,
    const char* const* paths_utf8,
    size_t             path_count) try {
    if (path_count > 0 && paths_utf8 == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    // Serialize the entire publication, including normalization of large lists.
    std::lock_guard<std::mutex> refresh(refresh_mutex_);
    // Managed reindexing publishes paths even on same-name edits. Serialize walks
    // without blocking lookups, and never walk environment or API mounts here.
    std::vector<OverlayDirEntry> updates;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        if (std::none_of(overlays_.begin(), overlays_.end(), [token](const auto& e) { return e.token == token; })) {
            return NM_ERR_INVALID_ARG;
        }
        for (const auto& dir : overlay_dirs_) {
            if (!dir.watched_root.empty()) updates.push_back({dir.token, {}, {}, dir.watched_root});
        }
    }
    std::unordered_set<std::string> paths;
    paths.reserve(path_count);
    for (size_t i = 0; i < path_count; ++i) {
        auto norm = normalize_virtual_path(paths_utf8[i]);
        if (!norm.empty()) paths.insert(std::move(norm));
    }
    for (auto& dir : updates) {
        try {
            auto scanned = scan_dir(dir.watched_root);
            dir.files = std::move(scanned.files);
            dir.hashes = std::move(scanned.hashes);
        } catch (const std::system_error& error) {
            logger_logf("WARN", "[OVERLAY] Refresh failed for '%s': %s; retaining its previous index",
                        dir.watched_root.c_str(), error.what());
        }
    }
    std::erase_if(updates, [](const auto& dir) { return !dir.files; });
    std::lock_guard<std::mutex> lock(mutex_);
    auto entry = std::find_if(overlays_.begin(), overlays_.end(), [token](const auto& e) { return e.token == token; });
    if (entry == overlays_.end()) return NM_ERR_INVALID_ARG;
    auto swap_updates = [&] {
        for (auto& update : updates) {
            auto it = std::find_if(overlay_dirs_.begin(), overlay_dirs_.end(),
                                   [&](const auto& dir) { return dir.token == update.token; });
            if (it != overlay_dirs_.end()) std::swap(*it, update);
        }
        entry->known_paths.swap(paths);
    };
    const bool filtered = entry->has_path_filter;
    entry->has_path_filter = true;
    swap_updates();
    try {
        rebuild_index_locked();
    } catch (...) {
        swap_updates();
        entry->has_path_filter = filtered;
        throw;
    }
    return NM_OK;
} catch (const std::bad_alloc&) {
    // The shim logger itself allocates; keep this failure path allocation-free.
    std::fputs("[OVERLAY] Allocation failed; managed path filter not updated\n", stderr);
    return NM_ERR_ALLOC_FAILED;
} catch (const std::system_error&) {
    return NM_ERR_INVALID_DATA;
}

OverlayAndChannels::OverlayDirEntry OverlayAndChannels::scan_dir(const std::string& root) {
    auto files = std::make_shared<OverlayIndex::DiskFileMap>();
    size_t skipped_links = 0;
    index_disk_directory(root, *files, skipped_links);
    if (skipped_links != 0) {
        logger_logf("WARN", "[OVERLAY] '%s': %zu linked entries are not served (symlinks, junctions and other "
                    "reparse points are skipped)", root.c_str(), skipped_links);
    }
    // Build once per root, outside the registry lock. Callback changes reuse the filter.
    size_t capacity = 64;
    while (capacity < files->size() * 4u) capacity <<= 1u;
    auto hashes = std::make_shared<OverlayIndex::DiskFilter>(capacity, 0);
    const size_t mask = capacity - 1;
    for (const auto& kv : *files) {
        const uint64_t h = hash_virtual_path_ci_utf8(kv.first.data(), kv.first.size());
        size_t slot = h & mask;
        while ((*hashes)[slot] && (*hashes)[slot] != h) slot = (slot + 1) & mask;
        (*hashes)[slot] = h;
    }
    return {0, std::move(files), std::move(hashes), {}};
}

nm_status_t OverlayAndChannels::register_file_overlay_dir(
    const char* root_dir_utf8, uint64_t* out_token, bool watched, size_t* file_count,
    const std::atomic<bool>* host_ready) try {
    const auto epoch = lifecycle_.load();
    if (host_ready && !host_ready->load()) return NM_ERR_NOT_INITIALIZED;
    if (root_dir_utf8 == nullptr || root_dir_utf8[0] == '\0' || out_token == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    OverlayDirEntry dir{};
    try {
        dir = scan_dir(root_dir_utf8);
    } catch (const std::system_error& error) {
        if (!watched) throw;
        logger_logf("WARN", "[OVERLAY] Initial scan failed for '%s': %s; will retry on refresh",
                    root_dir_utf8, error.what());
    }
    if (watched) dir.watched_root = root_dir_utf8;
    std::lock_guard<std::mutex> lock(mutex_);
    if (epoch != lifecycle_.load() || (host_ready && !host_ready->load())) return NM_ERR_NOT_INITIALIZED;
    const uint64_t token = next_token_++;
    dir.token = token;
    overlay_dirs_.push_back(std::move(dir));
    try {
        rebuild_index_locked();
    } catch (...) {
        overlay_dirs_.pop_back();
        throw;
    }
    if (file_count) {
        const auto& files = overlay_dirs_.back().files;
        *file_count = files ? files->size() : 0;
    }
    *out_token = token;
    return NM_OK;
} catch (const std::system_error&) {
    return NM_ERR_INVALID_DATA;
} catch (const std::bad_alloc&) {
    return NM_ERR_ALLOC_FAILED;
}

nm_status_t OverlayAndChannels::register_file_overlay_dirs(
    const std::vector<std::string>& root_dirs_utf8,
    std::vector<uint64_t>*          out_tokens) try {
    if (out_tokens != nullptr) {
        out_tokens->clear();
    }
    const auto epoch = lifecycle_.load();
    // Scan outside the registry lock, like register_file_overlay_dir.
    std::vector<OverlayDirEntry> scanned(root_dirs_utf8.size());
    std::vector<bool> usable(root_dirs_utf8.size(), false);
    for (size_t i = 0; i < root_dirs_utf8.size(); ++i) {
        if (root_dirs_utf8[i].empty()) continue;
        try {
            scanned[i] = scan_dir(root_dirs_utf8[i]);
            usable[i] = true;
        } catch (const std::system_error& error) {
            logger_logf("WARN", "[OVERLAY] Scan failed for '%s': %s; not registered",
                        root_dirs_utf8[i].c_str(), error.what());
        }
    }
    std::vector<uint64_t> tokens(root_dirs_utf8.size(), 0u);
    std::lock_guard<std::mutex> lock(mutex_);
    if (epoch != lifecycle_.load()) return NM_ERR_NOT_INITIALIZED;
    const size_t old_count = overlay_dirs_.size();
    const uint64_t old_next_token = next_token_;
    try {
        for (size_t i = 0; i < scanned.size(); ++i) {
            if (!usable[i]) continue;
            scanned[i].token = tokens[i] = next_token_++;
            overlay_dirs_.push_back(std::move(scanned[i]));
        }
        if (overlay_dirs_.size() != old_count) rebuild_index_locked();
    } catch (...) {
        overlay_dirs_.resize(old_count);
        next_token_ = old_next_token;
        throw;
    }
    if (out_tokens != nullptr) out_tokens->swap(tokens);
    return NM_OK;
} catch (const std::bad_alloc&) {
    return NM_ERR_ALLOC_FAILED;
}

nm_status_t OverlayAndChannels::unregister_file_overlay_dir(uint64_t token) try {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = std::find_if(overlay_dirs_.begin(), overlay_dirs_.end(), [token](const auto& e) { return e.token == token; });
    if (it == overlay_dirs_.end()) return NM_ERR_INVALID_ARG;
    const auto pos = it - overlay_dirs_.begin();
    auto removed = std::move(*it);
    overlay_dirs_.erase(it);
    try {
        rebuild_index_locked();
    } catch (...) {
        overlay_dirs_.insert(overlay_dirs_.begin() + pos, std::move(removed));
        throw;
    }
    return NM_OK;
} catch (const std::bad_alloc&) {
    return NM_ERR_ALLOC_FAILED;
}

nm_status_t OverlayAndChannels::has_file_overlay(const char* virtual_path_utf8, size_t* out_size) {
    if (virtual_path_utf8 == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    if (out_size) {
        *out_size = 0;
    }

    ScopedOverlayIndex idx_guard = acquire_index();
    const OverlayIndex* idx = idx_guard.get();
    if (!idx || idx->empty) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    if (!idx->has_unfiltered_callbacks) {
        const uint64_t h = hash_virtual_path_ci_utf8(virtual_path_utf8, std::strlen(virtual_path_utf8));
        if (!idx->might_contain_ci_hash(h)) {
            return NM_ERR_SYMBOL_NOT_FOUND;
        }
    }

    const std::string normalized = normalize_virtual_path(virtual_path_utf8);
    if (normalized.empty() || !is_safe_relative_virtual_path(normalized)) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    // Snapshot matching managed / dynamic callbacks only (never copy disk dirs or run stat()).
    struct MatchingCallback {
        nm_file_overlay_callback_t cb;
        nm_file_overlay_free_t     free_cb;
        void*                      user_data;
    };
    std::vector<MatchingCallback> matched_cbs;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        // Match callbacks and disk maps from the same publication.
        idx_guard = acquire_index();
        idx = idx_guard.get();
        if (!idx) return NM_ERR_SYMBOL_NOT_FOUND;
        for (auto it = overlays_.rbegin(); it != overlays_.rend(); ++it) {
            if (!it->has_path_filter || it->known_paths.find(normalized) != it->known_paths.end()) {
                matched_cbs.push_back(MatchingCallback{it->cb, it->free_cb, it->user_data});
            }
        }
    }

    // 1. Managed / dynamic callbacks (LIFO).
    for (const auto& cb : matched_cbs) {
        uint8_t* data = nullptr;
        size_t size = 0;
        if (cb.cb(normalized.c_str(), &data, &size, cb.user_data) == NM_OK && data != nullptr) {
            auto release = [&](uint8_t* ptr) { release_overlay_bytes(cb.free_cb, ptr, cb.user_data); };
            std::unique_ptr<uint8_t, decltype(release)> pending(data, release);
            size_t final_size = size;
            if (out_size) {
                std::vector<uint8_t> transcoded;
                if (try_normalize_poe_text(normalized, data, size, transcoded)) {
                    final_size = transcoded.size();
                }
            }
            if (out_size) {
                *out_size = final_size;
            }
            return NM_OK;
        }
    }

    // 2. Only the first text size query needs disk I/O.
    if (const auto* disk = idx->find_disk_file(normalized)) {
        if (out_size) {
            const size_t size = served_size_of(normalized, *disk);
            if (size == OverlayIndex::kServedSizeUnknown) return NM_ERR_SYMBOL_NOT_FOUND;
            *out_size = size;
        }
        return NM_OK;
    }

    return NM_ERR_SYMBOL_NOT_FOUND;
}

bool OverlayAndChannels::resolve_file_overlay_owned(const char* virtual_path_utf8, std::vector<uint8_t>& out_bytes) {
    out_bytes.clear();
    if (virtual_path_utf8 == nullptr) {
        return false;
    }

    ScopedOverlayIndex idx_guard = acquire_index();
    const OverlayIndex* idx = idx_guard.get();
    if (!idx || idx->empty) {
        return false;
    }

    if (!idx->has_unfiltered_callbacks) {
        const uint64_t h = hash_virtual_path_ci_utf8(virtual_path_utf8, std::strlen(virtual_path_utf8));
        if (!idx->might_contain_ci_hash(h)) {
            return false;
        }
    }

    const std::string normalized = normalize_virtual_path(virtual_path_utf8);
    if (normalized.empty() || !is_safe_relative_virtual_path(normalized)) {
        return false;
    }

    struct MatchingCallback {
        nm_file_overlay_callback_t cb;
        nm_file_overlay_free_t     free_cb;
        void*                      user_data;
    };
    std::vector<MatchingCallback> matched_cbs;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        // Match callbacks and disk maps from the same publication.
        idx_guard = acquire_index();
        idx = idx_guard.get();
        if (!idx) return false;
        for (auto it = overlays_.rbegin(); it != overlays_.rend(); ++it) {
            if (!it->has_path_filter || it->known_paths.find(normalized) != it->known_paths.end()) {
                matched_cbs.push_back(MatchingCallback{it->cb, it->free_cb, it->user_data});
            }
        }
    }

    // 1. Managed / dynamic callbacks take highest precedence (LIFO).
    for (const auto& cb : matched_cbs) {
        uint8_t* data = nullptr;
        size_t size = 0;
        if (cb.cb(normalized.c_str(), &data, &size, cb.user_data) == NM_OK && data != nullptr) {
            auto release = [&](uint8_t* ptr) { release_overlay_bytes(cb.free_cb, ptr, cb.user_data); };
            std::unique_ptr<uint8_t, decltype(release)> pending(data, release);
            out_bytes.assign(data, data + size);
            maybe_transcode_poe_text_inplace(normalized, out_bytes);
            return true;
        }
    }

    // 2. Pre-indexed native disk overlay directories (LIFO precedence already resolved in index).
    if (const auto* disk = idx->find_disk_file(normalized)) {
        if (read_disk_file(normalized, *disk, out_bytes)) {
            return true;
        }
    }

    return false;
}

bool OverlayAndChannels::any_callback_matches_locked(const std::string& normalized) const {
    for (const auto& entry : overlays_) {
        if (!entry.has_path_filter || entry.known_paths.find(normalized) != entry.known_paths.end()) {
            return true;
        }
    }
    return false;
}

bool OverlayAndChannels::read_disk_overlay_range(
    const char* virtual_path_utf8, uint64_t offset, uint64_t count, void* dst, uint64_t* out_copied) {
    if (virtual_path_utf8 == nullptr || out_copied == nullptr) {
        return false;
    }
    *out_copied = 0;
    ScopedOverlayIndex idx_guard = acquire_index();
    const OverlayIndex* idx = idx_guard.get();
    if (!idx || idx->empty) {
        return false;
    }
    const std::string normalized = normalize_virtual_path(virtual_path_utf8);
    if (normalized.empty() || !is_safe_relative_virtual_path(normalized)) {
        return false;
    }
    // Texture streaming reads ranges from several threads: take the registry lock only when this publication has a
    // callback that could claim the path.
    if (idx->has_unfiltered_callbacks ||
        idx->callback_hashes.contains(hash_virtual_path_ci_utf8(normalized.data(), normalized.size()))) {
        std::lock_guard<std::mutex> lock(mutex_);
        // Match callbacks and disk maps from the same publication.
        idx_guard = acquire_index();
        idx = idx_guard.get();
        if (!idx) return false;
        if (any_callback_matches_locked(normalized)) {
            return false;  // callbacks win over disk and may return anything: whole-file path
        }
    }
    const auto* disk = idx->find_disk_file(normalized);
    if (!disk || disk->is_utf16_text) {
        return false;
    }
    if (dst == nullptr || count == 0) {
        return true;
    }
#if defined(_WIN32)
    uint64_t size = 0;
    HANDLE h = open_indexed_file_win32(disk->resolved_path, size);
    if (h == INVALID_HANDLE_VALUE) {
        return false;
    }
    // The file may have been replaced since the scan: later size queries report the size this read saw.
    disk->served_size.store(static_cast<size_t>(size), std::memory_order_relaxed);
    LARGE_INTEGER pos{};
    pos.QuadPart = static_cast<LONGLONG>(offset);
    bool ok = true;
    if (offset < size) {
        ok = SetFilePointerEx(h, pos, nullptr, FILE_BEGIN) != 0;
        uint64_t want = std::min<uint64_t>(count, size - offset);
        auto* out = static_cast<uint8_t*>(dst);
        while (ok && want > 0) {
            DWORD got = 0;
            const DWORD chunk = static_cast<DWORD>(std::min<uint64_t>(want, 0x40000000u));
            if (!ReadFile(h, out + *out_copied, chunk, &got, nullptr) || got == 0) {
                ok = false;
                break;
            }
            *out_copied += got;
            want -= got;
        }
    }
    CloseHandle(h);
    return ok;
#else
    std::error_code ec;
    if (std::filesystem::is_symlink(disk->resolved_path, ec) || ec) return false;
    std::ifstream ifs(disk->resolved_path, std::ios::binary | std::ios::ate);
    if (!ifs) return false;
    const std::streamoff end = ifs.tellg();
    if (end < 0) return false;
    const auto size = static_cast<uint64_t>(end);
    // The file may have been replaced since the scan: later size queries report the size this read saw.
    disk->served_size.store(static_cast<size_t>(size), std::memory_order_relaxed);
    if (offset < size) {
        ifs.seekg(static_cast<std::streamoff>(offset));
        const auto want = static_cast<std::streamsize>(std::min<uint64_t>(count, size - offset));
        ifs.read(static_cast<char*>(dst), want);
        *out_copied = static_cast<uint64_t>(ifs.gcount());
        if (!ifs) return false;
    }
    return true;
#endif
}

nm_status_t OverlayAndChannels::resolve_file_overlay(const char* virtual_path_utf8, uint8_t** out_data, size_t* out_size) try {
    if (virtual_path_utf8 == nullptr || out_data == nullptr || out_size == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    *out_data = nullptr;
    *out_size = 0;

    ScopedOverlayIndex idx_guard = acquire_index();
    const OverlayIndex* idx = idx_guard.get();
    if (!idx || idx->empty) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    if (!idx->has_unfiltered_callbacks) {
        const uint64_t h = hash_virtual_path_ci_utf8(virtual_path_utf8, std::strlen(virtual_path_utf8));
        if (!idx->might_contain_ci_hash(h)) {
            return NM_ERR_SYMBOL_NOT_FOUND;
        }
    }

    const std::string normalized = normalize_virtual_path(virtual_path_utf8);
    if (normalized.empty() || !is_safe_relative_virtual_path(normalized)) {
        return NM_ERR_SYMBOL_NOT_FOUND;
    }

    struct MatchingCallback {
        nm_file_overlay_callback_t cb;
        nm_file_overlay_free_t     free_cb;
        void*                      user_data;
    };
    std::vector<MatchingCallback> matched_cbs;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        // Match callbacks and disk maps from the same publication.
        idx_guard = acquire_index();
        idx = idx_guard.get();
        if (!idx) return NM_ERR_SYMBOL_NOT_FOUND;
        for (auto it = overlays_.rbegin(); it != overlays_.rend(); ++it) {
            if (!it->has_path_filter || it->known_paths.find(normalized) != it->known_paths.end()) {
                matched_cbs.push_back(MatchingCallback{it->cb, it->free_cb, it->user_data});
            }
        }
    }

    // Latest registered callback overlay wins (LIFO precedence).
    for (const auto& cb : matched_cbs) {
        uint8_t* data = nullptr;
        size_t size = 0;
        if (cb.cb(normalized.c_str(), &data, &size, cb.user_data) == NM_OK && data != nullptr) {
            auto release = [&](uint8_t* ptr) { release_overlay_bytes(cb.free_cb, ptr, cb.user_data); };
            std::unique_ptr<uint8_t, decltype(release)> pending(data, release);
            std::vector<uint8_t> transcoded;
            if (try_normalize_poe_text(normalized, data, size, transcoded)) {
                *out_data = allocate_owned_buffer_copy(transcoded.data(), transcoded.size());
                *out_size = transcoded.size();
                return NM_OK;
            }

            if (cb.free_cb) {
                std::lock_guard<std::mutex> lock(mutex_);
                owned_buffers_[data] = OwnedBufferRecord{cb.free_cb, cb.user_data, false};
            }
            *out_data = pending.release();
            *out_size = size;
            return NM_OK;
        }
    }

    // Fallback to pre-indexed native disk overlay directories (LIFO).
    if (const auto* disk = idx->find_disk_file(normalized)) {
        std::vector<uint8_t> bytes;
        if (read_disk_file(normalized, *disk, bytes)) {
            *out_data = allocate_owned_buffer_copy(bytes.data(), bytes.size());
            *out_size = bytes.size();
            return NM_OK;
        }
    }

    return NM_ERR_SYMBOL_NOT_FOUND;
} catch (const std::bad_alloc&) {
    return NM_ERR_ALLOC_FAILED;
}

nm_status_t OverlayAndChannels::free_file_overlay_buffer(uint8_t* data) {
    if (data == nullptr) {
        return NM_OK;
    }
    OwnedBufferRecord rec{nullptr, nullptr, false};
    bool found = false;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        auto it = owned_buffers_.find(data);
        if (it != owned_buffers_.end()) {
            rec = it->second;
            owned_buffers_.erase(it);
            found = true;
        }
    }
    if (!found) {
        return NM_OK;
    }
    if (rec.cpp_delete_array) {
        delete[] data;
    } else if (rec.free_cb) {
        release_overlay_bytes(rec.free_cb, data, rec.user_data);
    }
    return NM_OK;
}

uint8_t* OverlayAndChannels::allocate_owned_buffer_copy(const uint8_t* data, size_t size) {
    std::unique_ptr<uint8_t[]> buf(new uint8_t[std::max<size_t>(1, size)]);
    if (size > 0 && data != nullptr) {
        std::memcpy(buf.get(), data, size);
    }
    std::lock_guard<std::mutex> lock(mutex_);
    owned_buffers_[buf.get()] = OwnedBufferRecord{nullptr, nullptr, true};
    return buf.release();
}

nm_status_t OverlayAndChannels::register_ruleset_handler(
    uint32_t                 ruleset_id,
    nm_ruleset_rx_callback_t cb,
    void*                    user_data,
    uint64_t*                out_token) {
    if (cb == nullptr || out_token == nullptr || ruleset_id >= NM_RULESET_SLOT_COUNT) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    const uint64_t token = next_token_++;
    rulesets_.push_back(RulesetEntry{token, ruleset_id, cb, user_data});
    *out_token = token;
    return NM_OK;
}

nm_status_t OverlayAndChannels::unregister_ruleset_handler(uint64_t token) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = std::remove_if(rulesets_.begin(), rulesets_.end(),
                             [token](const RulesetEntry& e) { return e.token == token; });
    if (it == rulesets_.end()) {
        return NM_ERR_INVALID_ARG;
    }
    rulesets_.erase(it, rulesets_.end());
    return NM_OK;
}

bool OverlayAndChannels::has_ruleset_handler(uint32_t ruleset_id) {
    std::lock_guard<std::mutex> lock(mutex_);
    for (const auto& entry : rulesets_) {
        if (entry.ruleset_id == ruleset_id) {
            return true;
        }
    }
    return false;
}

nm_status_t OverlayAndChannels::dispatch_ruleset_rx(uint32_t ruleset_id, const uint8_t* payload, uint32_t length) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) {
        return NM_ERR_INVALID_ARG;
    }
    if (length > NM_RULESET_MAX_PAYLOAD) {
        return NM_ERR_PAYLOAD_TOO_LARGE;
    }
    if (length > 0 && payload == nullptr) {
        return NM_ERR_INVALID_ARG;
    }

    std::vector<RulesetEntry> matched;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        for (const auto& entry : rulesets_) {
            if (entry.ruleset_id == ruleset_id) {
                matched.push_back(entry);
            }
        }
    }

    // Per 10-verification.md §3: an update for an unregistered ruleset id is silently dropped.
    struct RulesetCtx {
        nm_ruleset_rx_callback_t cb;
        uint32_t                 id;
        const uint8_t*           payload;
        uint32_t                 length;
        void*                    ud;
    };
    auto trampoline = [](void* raw) -> int64_t {
        auto* c = static_cast<RulesetCtx*>(raw);
        c->cb(c->id, c->payload, c->length, c->ud);
        return 0;
    };

    for (const auto& entry : matched) {
        RulesetCtx ctx{entry.cb, ruleset_id, payload, length, entry.user_data};
        nm_exception_info_t ex{};
        (void)invoke_guarded(trampoline, &ctx, nullptr, &ex);
    }
    return NM_OK;
}

nm_status_t OverlayAndChannels::send_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length) {
    if (ruleset_id >= NM_RULESET_SLOT_COUNT) {
        return NM_ERR_INVALID_ARG;
    }
    if (length > NM_RULESET_MAX_PAYLOAD) {
        return NM_ERR_PAYLOAD_TOO_LARGE;
    }
    if (length > 0 && payload == nullptr) {
        return NM_ERR_INVALID_ARG;
    }

    nm_packet_tx_override_t tx = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        tx = tx_override_;
        ud = tx_override_ud_;
    }

    if (tx) {
        return tx(NM_OPCODE_RULESET_C2S, ruleset_id, payload, length, ud);
    }
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
}

nm_status_t OverlayAndChannels::register_chat_handler(nm_chat_rx_callback_t cb, void* user_data, uint64_t* out_token) {
    if (cb == nullptr || out_token == nullptr) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    const uint64_t token = next_token_++;
    chat_handlers_.push_back(ChatEntry{token, cb, user_data});
    *out_token = token;
    return NM_OK;
}

nm_status_t OverlayAndChannels::unregister_chat_handler(uint64_t token) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = std::remove_if(chat_handlers_.begin(), chat_handlers_.end(),
                             [token](const ChatEntry& e) { return e.token == token; });
    if (it == chat_handlers_.end()) {
        return NM_ERR_INVALID_ARG;
    }
    chat_handlers_.erase(it, chat_handlers_.end());
    return NM_OK;
}

bool OverlayAndChannels::has_chat_handlers() {
    std::lock_guard<std::mutex> lock(mutex_);
    return !chat_handlers_.empty();
}

int32_t OverlayAndChannels::dispatch_chat_rx(const char* sender_utf8, const char* text_utf8) {
    if (text_utf8 == nullptr) {
        return 0;
    }
    constexpr size_t kPrefixLen = 5; // "##NM "
    const bool is_nm_prefixed = (std::strncmp(text_utf8, NM_CHAT_FALLBACK_PREFIX, kPrefixLen) == 0);

    std::vector<ChatEntry> snapshot;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        snapshot = chat_handlers_;
    }

    if (snapshot.empty()) {
        return is_nm_prefixed ? 1 : 0;
    }

    struct ChatCtx {
        nm_chat_rx_callback_t cb;
        const char*           sender;
        const char*           text;
        void*                 ud;
    };
    auto trampoline = [](void* raw) -> int64_t {
        auto* c = static_cast<ChatCtx*>(raw);
        return static_cast<int64_t>(c->cb(c->sender ? c->sender : "", c->text, c->ud));
    };

    bool suppress = false;
    for (const auto& entry : snapshot) {
        ChatCtx ctx{entry.cb, sender_utf8, text_utf8, entry.user_data};
        int64_t rc = 0;
        nm_exception_info_t ex{};
        if (invoke_guarded(trampoline, &ctx, &rc, &ex) == NM_OK && rc != 0) {
            suppress = true;
        }
    }
    return suppress ? 1 : 0;
}

nm_status_t OverlayAndChannels::register_opcode_handler_group(
    uint16_t            min_opcode,
    uint16_t            max_opcode,
    nm_opcode_handler_t cb,
    void*               user_data,
    uint64_t*           out_token) {
    if (cb == nullptr || out_token == nullptr || min_opcode < NM_OPCODE_RESERVED_MIN || min_opcode > max_opcode) {
        return NM_ERR_INVALID_ARG;
    }
    std::lock_guard<std::mutex> lock(mutex_);
    const uint64_t token = next_token_++;
    opcode_groups_.push_back(OpcodeGroupEntry{token, min_opcode, max_opcode, cb, user_data});
    *out_token = token;
    return NM_OK;
}

nm_status_t OverlayAndChannels::unregister_opcode_handler_group(uint64_t token) {
    std::lock_guard<std::mutex> lock(mutex_);
    auto it = std::remove_if(opcode_groups_.begin(), opcode_groups_.end(),
                             [token](const OpcodeGroupEntry& e) { return e.token == token; });
    if (it == opcode_groups_.end()) {
        return NM_ERR_INVALID_ARG;
    }
    opcode_groups_.erase(it, opcode_groups_.end());
    return NM_OK;
}

bool OverlayAndChannels::has_opcode_handlers() {
    std::lock_guard<std::mutex> lock(mutex_);
    return !opcode_groups_.empty();
}

nm_status_t OverlayAndChannels::dispatch_opcode_rx(
    uint16_t       opcode,
    void*          stream_handle,
    const uint8_t* payload,
    uint32_t       length,
    int32_t*       out_handled) {
    if (out_handled) {
        *out_handled = 0;
    }
    if (length > 0 && payload == nullptr && stream_handle == nullptr) {
        return NM_ERR_INVALID_ARG;
    }

    std::vector<OpcodeGroupEntry> matched;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        for (const auto& g : opcode_groups_) {
            if (opcode >= g.min_opcode && opcode <= g.max_opcode) {
                matched.push_back(g);
            }
        }
    }

    if (matched.empty()) {
        return NM_OK;
    }

    SyntheticPacketStream synth_stream{};
    void* effective_stream = stream_handle;
    if (effective_stream == nullptr) {
        synth_stream.data = payload;
        synth_stream.size = length;
        synth_stream.cursor = 0;
        effective_stream = &synth_stream;
    }

    struct OpcodeCtx {
        nm_opcode_handler_t cb;
        uint16_t            opcode;
        void*               stream;
        const uint8_t*      payload;
        uint32_t            length;
        void*               ud;
    };
    auto trampoline = [](void* raw) -> int64_t {
        auto* c = static_cast<OpcodeCtx*>(raw);
        return static_cast<int64_t>(c->cb(c->opcode, c->stream, c->payload, c->length, c->ud));
    };

    bool handled = false;
    for (const auto& entry : matched) {
        OpcodeCtx ctx{entry.cb, opcode, effective_stream, payload, length, entry.user_data};
        int64_t rc = 0;
        nm_exception_info_t ex{};
        if (invoke_guarded(trampoline, &ctx, &rc, &ex) == NM_OK && rc != 0) {
            handled = true;
        }
    }
    if (out_handled) {
        *out_handled = handled ? 1 : 0;
    }
    return NM_OK;
}

nm_status_t OverlayAndChannels::try_send_raw_packet_override(
    uint16_t       opcode,
    const uint8_t* payload,
    uint32_t       length) {
    nm_packet_tx_override_t tx = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        tx = tx_override_;
        ud = tx_override_ud_;
    }
    if (tx) {
        return tx(opcode, 0, payload, length, ud);
    }
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
}

nm_status_t OverlayAndChannels::send_chat_line(const char* text_utf8) {
    if (text_utf8 == nullptr || text_utf8[0] == '\0') {
        return NM_ERR_INVALID_ARG;
    }
    nm_packet_tx_override_t tx = nullptr;
    void* ud = nullptr;
    {
        std::lock_guard<std::mutex> lock(mutex_);
        tx = tx_override_;
        ud = tx_override_ud_;
    }

    if (tx) {
        const auto* bytes = reinterpret_cast<const uint8_t*>(text_utf8);
        const uint32_t len = static_cast<uint32_t>(std::strlen(text_utf8));
        return tx(NM_OPCODE_CHAT_C2S, 0, bytes, len, ud);
    }
    return NM_ERR_NOT_SUPPORTED_ON_PLATFORM;
}

nm_status_t OverlayAndChannels::set_tx_override(nm_packet_tx_override_t tx_fn, void* user_data) {
    std::lock_guard<std::mutex> lock(mutex_);
    tx_override_ = tx_fn;
    tx_override_ud_ = user_data;
    return NM_OK;
}

void OverlayAndChannels::clear() {
    decltype(owned_buffers_) buffers;
    std::unique_lock<std::mutex> lock(mutex_);
    overlays_.clear();
    overlay_dirs_.clear();
    lifecycle_.fetch_add(1);
    active_index_.store(nullptr);
    buffers.swap(owned_buffers_);
    rulesets_.clear();
    chat_handlers_.clear();
    opcode_groups_.clear();
    tx_override_ = nullptr;
    tx_override_ud_ = nullptr;
    lock.unlock();
    for (auto& kv : buffers) {
        if (kv.second.cpp_delete_array) {
            delete[] kv.first;
        } else if (kv.second.free_cb) {
            release_overlay_bytes(kv.second.free_cb, kv.first, kv.second.user_data);
        }
    }
}

} // namespace nativemods
