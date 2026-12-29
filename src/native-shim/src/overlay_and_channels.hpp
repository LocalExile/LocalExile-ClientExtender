#pragma once

#include "nativemods_abi.h"

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace nativemods {

// Immutable snapshot of all indexed disk overlays and callback path filters.
struct OverlayIndex {
    static constexpr size_t kServedSizeUnknown = static_cast<size_t>(-1);
    static constexpr size_t kServedSizeUnavailable = static_cast<size_t>(-2);

    struct DiskFileEntry {
        std::string resolved_path;
        bool        is_utf16_text = false;
        // Size after text normalization. For text files it is computed on first use (kServedSizeUnknown until then):
        // reading every text file at index time made an overlay of the whole client (1.2M files, 360k text) take
        // over ten minutes to index on a hard disk. Marked kServedSizeUnavailable if a later open fails.
        mutable std::atomic<size_t> served_size{0};
        std::unique_ptr<const std::vector<uint8_t>> startup_bytes;
    };
    using DiskFileMap = std::unordered_map<std::string, DiskFileEntry>;

    uint64_t                                       generation = 0;
    bool                                           empty = true;
    bool                                           has_unfiltered_callbacks = false;
    using DiskFilter = std::vector<uint64_t>;
    std::vector<std::shared_ptr<const DiskFilter>> disk_filters;
    std::unordered_set<uint64_t> callback_hashes;
    // Highest precedence first. Each root is scanned once on registration.
    std::vector<std::shared_ptr<const DiskFileMap>> disk_dirs;
    std::vector<std::string>                        disk_roots;

    size_t disk_file_count() const noexcept {
        size_t n = 0;
        for (const auto& dir : disk_dirs) {
            n += dir->size();
        }
        return n;
    }

    bool might_contain_ci_hash(uint64_t h) const noexcept {
        if (h == 0) return false;
        if (callback_hashes.contains(h)) return true;
        for (const auto& filter : disk_filters) {
            const size_t mask = filter->size() - 1;
            for (size_t slot = h & mask; (*filter)[slot]; slot = (slot + 1) & mask) {
                if ((*filter)[slot] == h) return true;
            }
        }
        return false;
    }
};

class OverlayAndChannels {
public:
    using ScopedOverlayIndex = std::shared_ptr<const OverlayIndex>;

    OverlayAndChannels() = default;

    OverlayAndChannels(const OverlayAndChannels&) = delete;
    OverlayAndChannels& operator=(const OverlayAndChannels&) = delete;

    nm_status_t register_file_overlay(
        nm_file_overlay_callback_t cb,
        nm_file_overlay_free_t     free_cb,
        void*                      user_data,
        uint64_t*                  out_token);
    nm_status_t unregister_file_overlay(uint64_t token);
    nm_status_t set_file_overlay_known_paths(
        uint64_t           token,
        const char* const* paths_utf8,
        size_t             path_count);
    nm_status_t resolve_file_overlay(const char* virtual_path_utf8, uint8_t** out_data, size_t* out_size);

    nm_status_t register_file_overlay_dir(const char* root_dir_utf8, uint64_t* out_token,
                                          size_t* file_count = nullptr,
                                          const std::atomic<bool>* host_ready = nullptr);
    // Registers several disk roots with one index publication. An empty path or unreadable root gets token 0.
    nm_status_t register_file_overlay_dirs(
        const std::vector<std::string>& root_dirs_utf8,
        std::vector<uint64_t>*          out_tokens = nullptr,
        std::vector<size_t>*            out_file_counts = nullptr,
        bool startup = false);
    nm_status_t register_startup_file_overlay_dirs(const std::vector<std::string>& roots,
        std::vector<uint64_t>* tokens, std::vector<size_t>* counts = nullptr) {
        return register_file_overlay_dirs(roots, tokens, counts, true);
    }
    nm_status_t unregister_file_overlay_dir(uint64_t token);
    void        invalidate_disk_path(const char* virtual_path_utf8);
    nm_status_t has_file_overlay(const char* virtual_path_utf8, size_t* out_size);
    nm_status_t free_file_overlay_buffer(uint8_t* data);

    // Allocates and tracks a caller-freed copy (released via free_file_overlay_buffer).
    uint8_t* allocate_owned_buffer_copy(const uint8_t* data, size_t size);

    // Internal C++ helper: resolves overlay bytes into a caller-owned vector and immediately
    // releases any callback-owned buffer via free_cb so live hooks never leak memory.
    bool resolve_file_overlay_owned(const char* virtual_path_utf8, std::vector<uint8_t>& out_bytes);

    // Copies [offset, offset + count) of a disk overlay file straight from disk, so a chunked reader does not read
    // the whole file per chunk. On false, fall back only if out_copied is zero: a short I/O read may have
    // already written a prefix into dst.
    bool read_disk_overlay_range(
        const char* virtual_path_utf8, uint64_t offset, uint64_t count, void* dst, uint64_t* out_copied);

    // RAII reader pin of the current immutable overlay index snapshot.
    ScopedOverlayIndex acquire_index() const noexcept;

    size_t indexed_disk_file_count() const noexcept {
        ScopedOverlayIndex guard = acquire_index();
        return guard ? guard->disk_file_count() : 0u;
    }

    uint64_t index_generation() const noexcept {
        ScopedOverlayIndex guard = acquire_index();
        return guard ? guard->generation : 0u;
    }

    nm_status_t register_ruleset_handler(
        uint32_t                 ruleset_id,
        nm_ruleset_rx_callback_t cb,
        void*                    user_data,
        uint64_t*                out_token);
    nm_status_t unregister_ruleset_handler(uint64_t token);
    bool        has_ruleset_handler(uint32_t ruleset_id);
    nm_status_t dispatch_ruleset_rx(uint32_t ruleset_id, const uint8_t* payload, uint32_t length);
    nm_status_t send_ruleset_packet(uint32_t ruleset_id, const uint8_t* payload, uint32_t length);

    nm_status_t register_chat_handler(nm_chat_rx_callback_t cb, void* user_data, uint64_t* out_token);
    nm_status_t unregister_chat_handler(uint64_t token);
    bool        has_chat_handlers();
    int32_t     dispatch_chat_rx(const char* sender_utf8, const char* text_utf8);
    nm_status_t send_chat_line(const char* text_utf8);

    nm_status_t register_opcode_handler_group(
        uint16_t            min_opcode,
        uint16_t            max_opcode,
        nm_opcode_handler_t cb,
        void*               user_data,
        uint64_t*           out_token);
    nm_status_t unregister_opcode_handler_group(uint64_t token);
    bool        has_opcode_handlers();
    nm_status_t dispatch_opcode_rx(
        uint16_t       opcode,
        void*          stream_handle,
        const uint8_t* payload,
        uint32_t       length,
        int32_t*       out_handled);
    nm_status_t try_send_raw_packet_override(
        uint16_t       opcode,
        const uint8_t* payload,
        uint32_t       length);

    nm_status_t set_tx_override(nm_packet_tx_override_t tx_fn, void* user_data);
    void        clear();

    static std::string normalize_virtual_path(const char* path);
    static uint64_t    hash_virtual_path_ci_utf8(const char* ptr, size_t len) noexcept;
    static uint64_t    hash_virtual_path_ci_wide(const wchar_t* ptr, size_t len) noexcept;

private:
    struct OverlayEntry {
        uint64_t                        token;
        nm_file_overlay_callback_t      cb;
        nm_file_overlay_free_t          free_cb;
        void*                           user_data;
        bool                            has_path_filter = false;
        std::unordered_set<std::string> known_paths;
    };
    struct OverlayDirEntry {
        uint64_t                                         token;
        std::string                                      root_dir;
        std::shared_ptr<const OverlayIndex::DiskFileMap> files;
        std::shared_ptr<const OverlayIndex::DiskFilter>  hashes;
    };
    struct OwnedBufferRecord {
        nm_file_overlay_free_t free_cb;
        void*                  user_data;
        bool                   cpp_delete_array;
    };
    struct RulesetEntry {
        uint64_t                 token;
        uint32_t                 ruleset_id;
        nm_ruleset_rx_callback_t cb;
        void*                    user_data;
    };
    struct ChatEntry {
        uint64_t              token;
        nm_chat_rx_callback_t cb;
        void*                 user_data;
    };
    struct OpcodeGroupEntry {
        uint64_t            token;
        uint16_t            min_opcode;
        uint16_t            max_opcode;
        nm_opcode_handler_t cb;
        void*               user_data;
    };

    static OverlayDirEntry scan_dir(const std::string& root, size_t* area_budget = nullptr);
    static void index_disk_directory(
        const std::string&                                            root_dir,
        std::unordered_map<std::string, OverlayIndex::DiskFileEntry>& out_files,
        size_t&                                                       skipped_links,
        size_t&                                                       skipped_oversized_text,
        size_t&                                                       skipped_too_deep);
    static bool read_disk_file(const std::string& root_dir, const std::string& normalized, const OverlayIndex::DiskFileEntry& entry, std::vector<uint8_t>& out_bytes, size_t max_bytes = SIZE_MAX);
    static size_t served_size_of(const std::string& root_dir, const std::string& normalized, const OverlayIndex::DiskFileEntry& entry);
    bool any_callback_matches_locked(const std::string& normalized) const;

    // Publishes a new immutable OverlayIndex and returns the previous snapshot so callers release it outside mutex_.
    [[nodiscard]] ScopedOverlayIndex rebuild_index_locked();
    std::atomic<uint64_t> lifecycle_{0};

    mutable std::mutex                              mutex_;
    std::mutex                                      publish_mutex_;
    uint64_t                                        next_token_ = 1;
    uint64_t                                        index_generation_ = 0;
    std::vector<OverlayEntry>                       overlays_;
    std::vector<OverlayDirEntry>                    overlay_dirs_;
    std::atomic<ScopedOverlayIndex>                 active_index_;
    std::unordered_map<uint8_t*, OwnedBufferRecord> owned_buffers_;
    std::vector<RulesetEntry>                       rulesets_;
    std::vector<ChatEntry>                          chat_handlers_;
    std::vector<OpcodeGroupEntry>                   opcode_groups_;
    nm_packet_tx_override_t                         tx_override_ = nullptr;
    void*                                           tx_override_ud_ = nullptr;
};

// Synthetic stream structure shared between nm_dispatch_opcode_rx and nm_stream_read.
struct SyntheticPacketStream {
    uint64_t       magic = 0x4E4D53545245414Dull; // "NMSTREAM"
    const uint8_t* data = nullptr;
    uint64_t       size = 0;
    uint64_t       cursor = 0;
};

} // namespace nativemods
