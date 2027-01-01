#pragma once

#include "nativemods_abi.h"
#include "readable_cache.hpp"

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace nativemods {

class HookEngine;

// Pure, platform-independent helpers for Atlas cluster jewel graph logic (unit-tested on Linux & Windows).
inline constexpr uint32_t kInventoryTypePassiveJewels = 0x17;

using NotifyUnspentPointsFn = void (*)(void*, void*, void*);

inline void atlas_notify_unspent_points(void* atlas, NotifyUnspentPointsFn notify) {
    // Atlas_SyncFromServer at 0x141ef3380 passes the observer list and its owning Atlas.
    if (notify) notify(static_cast<uint8_t*>(atlas) + 0x18, nullptr, atlas);
}

enum class AtlasStaticEdge { Root, Neighbor, Icon };

inline AtlasStaticEdge atlas_static_edge(const uint8_t* row, const uint8_t* start_row) noexcept {
    if (!row || row == start_row) return AtlasStaticEdge::Root;
    return row[0x54] ? AtlasStaticEdge::Icon : AtlasStaticEdge::Neighbor; // PassiveSkills.IsJustIcon
}

inline bool atlas_valid_span(const void* begin, const void* end, size_t stride, size_t limit) noexcept {
    const auto b = reinterpret_cast<uintptr_t>(begin);
    const auto e = reinterpret_cast<uintptr_t>(end);
    return stride && (b == 0) == (e == 0) && e >= b && b % std::min(stride, sizeof(void*)) == 0 &&
           (e - b) % stride == 0 && (e - b) / stride <= limit;
}

template <typename Visit>
bool atlas_visit_edges(void* const* begin, void* const* end, size_t endpoint, Visit visit) {
    if (!atlas_valid_span(begin, end, sizeof(void*), 256)) return false;
    if (begin == end) return true;
    const size_t count = static_cast<size_t>(end - begin);
    if (!ptr_readable_cached(begin, count * sizeof(void*))) return false;
    for (size_t i = 0; i < count; ++i) {
        auto edge = static_cast<void**>(begin[i]);
        if (!ptr_readable_cached(edge, (endpoint + 1) * sizeof(void*)) || !visit(edge[endpoint])) return false;
    }
    return true;
}

template <typename Build>
uint8_t atlas_retry_build(void*& owner, uint8_t& failed, void* atlas, Build build) noexcept {
    void* previous = owner;
    const auto flag = failed;
    uint8_t result = 0;
    owner = atlas;
    failed = 0;
    if (!guarded_access([&] { result = build(); }) || !result) {
        owner = previous;
        failed = flag;
        return 0;
    }
    return result;
}

template <typename Visit, typename Destroy>
void atlas_visit_owned(Visit visit, Destroy destroy) noexcept {
    guarded_access(visit);
    guarded_access(destroy);
}

constexpr int32_t atlas_unspent_points(int32_t total, int32_t allocated, int32_t bonus) noexcept {
    const int64_t balance = static_cast<int64_t>(total) - allocated + bonus;
    return total >= 0 && allocated >= 0 && bonus >= 0 && balance > 0 && balance <= INT32_MAX
        ? static_cast<int32_t>(balance) : 0;
}

struct AtlasAttachment {
    std::atomic<void*> renderer{nullptr};
    std::atomic<void*> graph{nullptr};

    void clear() noexcept {
        renderer.store(nullptr);
        graph.store(nullptr);
    }

    template <typename Attach>
    void bind(void* view, void* atlas, Attach attach) noexcept {
        if (renderer.load() == view && graph.load() == atlas) return;
        clear();
        bool complete = false;
        guarded_access([&] { complete = attach(); });
        if (complete) {
            renderer.store(view);
            graph.store(atlas);
        }
    }
};

// Only compare owner keys. Replay always uses the live owner from the building graph.
class AtlasPendingSync {
    struct Entry {
        uint64_t revision;
        std::vector<uint16_t> ids;
    };
    uint64_t next = 0;
    std::unordered_map<void*, Entry> entries;

public:
    uint64_t replace(void* owner) {
        entries[owner] = {++next, {}};
        return next;
    }

    void retire(void* owner) {
        if (owner) entries.erase(owner);
        else entries.clear();
    }

    uint64_t revision(void* owner) const {
        auto it = entries.find(owner);
        return it == entries.end() ? 0 : it->second.revision;
    }

    bool publish(void* owner, uint64_t sync, std::vector<uint16_t>& ids) {
        auto it = entries.find(owner);
        if (it == entries.end() || it->second.revision != sync) return false;
        it->second.ids.swap(ids);
        return true;
    }

    bool take(void* owner, uint64_t sync, uint16_t id) {
        auto it = entries.find(owner);
        return it != entries.end() && it->second.revision == sync && std::erase(it->second.ids, id);
    }
};

template <typename Static>
void atlas_partition_ids(const uint16_t* ids, size_t count, Static is_static,
                         std::vector<uint16_t>& stock, std::vector<uint16_t>& clusters) {
    for (size_t i = 0; i < count; ++i) {
        (is_static(ids[i]) ? stock : clusters).push_back(ids[i]);
    }
    for (auto* list : {&stock, &clusters}) {
        std::sort(list->begin(), list->end());
        list->erase(std::unique(list->begin(), list->end()), list->end());
    }
}

struct AtlasClusterNeighbor {
    uint16_t id = 0;
    bool     is_cluster = false;
};

using AtlasClusterNeighborFn = std::function<bool(uint16_t node_id, std::vector<AtlasClusterNeighbor>& out_neighbors)>;

// Binary search over a sorted uint16_t allocated-node vector (matches AtlasPassiveSkillGraph::IsAllocated).
bool atlas_allocated_contains(const uint16_t* begin, const uint16_t* end, uint16_t id) noexcept;

// Returns true iff an Atlas cluster node can be allocated given sorted allocated IDs, unspent Atlas points,
// the target cluster node ID, and its adjacent node IDs (both normal socket and cluster neighbors).
bool atlas_can_allocate_cluster_node(
    const uint16_t*        allocated_begin,
    const uint16_t*        allocated_end,
    int32_t                unspent_points,
    uint16_t               target_id,
    const uint16_t*        neighbor_ids,
    size_t                 neighbor_count,
    bool                   ignore_already_allocated = false) noexcept;

// Returns true iff an allocated Atlas cluster node can be refunded without disconnecting any other
// allocated cluster node in its connected cluster component from an allocated non-cluster anchor (socket).
bool atlas_can_refund_cluster_node(
    const uint16_t*               allocated_begin,
    const uint16_t*               allocated_end,
    uint16_t                      target_id,
    const AtlasClusterNeighborFn& get_neighbors);

// Returns true iff an allocated static Atlas node can be refunded without disconnecting any other
// allocated static Atlas node from the Atlas root (anchor nodes are those adjacent to the root node).
using AtlasStaticNeighborFn = std::function<bool(uint16_t node_id, std::vector<uint16_t>& out_neighbors, bool& out_adjacent_to_root)>;
bool atlas_can_refund_static_node(
    const std::vector<uint16_t>& static_allocated,
    uint16_t                     target_id,
    const AtlasStaticNeighborFn& get_neighbors);

// Returns true iff refunding a normal Atlas node must be blocked because it is a jewel socket
// that currently has an expanded cluster jewel attached.
bool atlas_should_block_socket_refund(bool is_jewel_socket, bool has_cluster_neighbor) noexcept;

struct AtlasClusterNodeNeighbor {
    bool        is_cluster = false;
    const void* owner_cg   = nullptr;
};

// Returns true iff refunding an Atlas cluster node must be blocked because it is a nested
// jewel socket adjacent to a cluster node belonging to a different ClusterGraph.
inline bool atlas_should_block_nested_socket_refund(
    bool                                         is_jewel_socket,
    const void*                                  socket_cg,
    const std::vector<AtlasClusterNodeNeighbor>& neighbors) noexcept {
    if (!is_jewel_socket || !socket_cg) return false;
    for (const auto& nb : neighbors) {
        if (nb.is_cluster && nb.owner_cg != socket_cg) return true;
    }
    return false;
}

// Returns true iff a ClusterGraph's owner .psg matches the target PassiveSkillTreeGraphView's .psg.
bool atlas_cluster_filter_matches_view(const void* cg_owner_psg, const void* view_psg) noexcept;

// Matches a ClusterGraph owner against an Atlas graph either directly or by shared .psg*.
// PoE clones the active AtlasPassiveSkillGraph during click-to-allocate / pending-change
// validation, so cg->owner != clone even though both share the same Atlas .psg*.
inline bool atlas_cluster_owner_matches_atlas(
    const void* cg_owner,
    const void* atlas,
    const void* cg_owner_psg,
    const void* atlas_psg) noexcept {
    if (!cg_owner || !atlas) return false;
    return cg_owner == atlas || atlas_cluster_filter_matches_view(cg_owner_psg, atlas_psg);
}

// Returns true iff GetGroupBgArt should set flip_bottom=1 to draw a full cluster medallion.
inline constexpr bool atlas_should_flip_cluster_group_bg(uint8_t is_cluster, int size) noexcept {
    return is_cluster != 0 && (size == 3 || size == 7);
}

// Returns true iff pending cluster allocations may be replayed onto `active` from a ClusterGraph.
// When `view` is null (cold build), only direct ownership matches; an attached view may borrow matching .psg geometry.
inline bool atlas_replay_matches(
    void* owner,
    void* view,
    void* active,
    void* owner_psg,
    void* active_psg) noexcept {
    if (!owner || !active) return false;
    return view ? view == active && atlas_cluster_filter_matches_view(owner_psg, active_psg)
                : owner == active;
}

// Returns true iff node allocation animation/sound should redirect from Atlas defaults
// to regular jewel-socket feedback (SkillType == 1 && IsJewelSocket != 0).
inline constexpr bool atlas_should_redirect_jewel_socket_feedback(
    int32_t skill_type,
    uint8_t is_jewel_socket) noexcept {
    return skill_type == 1 && is_jewel_socket != 0;
}

// ABI layout of MSVC x64 std::wstring (32 bytes; uint16_t buf keeps sizeof == 32 on Linux where wchar_t is 4 bytes).
struct AtlasMsvcWstring {
    union {
        uint16_t buf[8];
        wchar_t* ptr;
    };
    size_t size;
    size_t cap;
};
static_assert(sizeof(AtlasMsvcWstring) == 32, "MSVC std::wstring must be 32 bytes");

// Rewrites a heap-backed MSVC std::wstring in-place from `expected` to `replacement` when
// replacement.size() <= expected.size(), leaving `cap` untouched so the game's allocator frees it.
// Returns true iff the rewrite occurred.
template <typename WritableFn>
inline bool atlas_rewrite_msvc_wstring_if_shorter(
    AtlasMsvcWstring* ws,
    std::wstring_view expected,
    std::wstring_view replacement,
    WritableFn&&      is_writable) noexcept {
    if (!ws || !is_writable(ws, sizeof(AtlasMsvcWstring))) return false;
    if (replacement.size() > expected.size()) return false;
    // Require heap storage (cap > 7) and sufficient capacity for expected + NUL.
    if (ws->cap <= 7 || ws->cap < expected.size() || ws->size != expected.size()) return false;
    if (!ws->ptr || !is_writable(ws->ptr, (expected.size() + 1) * sizeof(wchar_t))) return false;
    if (std::wmemcmp(ws->ptr, expected.data(), expected.size()) != 0) return false;
    if (!replacement.empty()) {
        std::wmemcpy(ws->ptr, replacement.data(), replacement.size());
    }
    ws->ptr[replacement.size()] = L'\0';
    ws->size                    = replacement.size();
    return true;
}

// First verified Atlas cluster jewel socket slot; slots >= 60 are Atlas cluster sockets whose
// cloned renderer graph can outlive the source binding during detach (stock main-tree slots are 0..59).
constexpr uint32_t kAtlasClusterDetachCloneSlot = 60u;

inline constexpr bool atlas_is_cluster_detach_clone_slot(uint32_t slot) noexcept {
    return slot >= kAtlasClusterDetachCloneSlot;
}

// Selects the renderer used for live Atlas cluster attach/detach. Prefers `direct_renderer`, and
// for Atlas cluster slots (>= 60) falls back to `tracked_renderer` only when its bound graph
// matches the recorded post-bind clone graph and passes Atlas validation.
inline void* atlas_select_live_renderer(
    void*    direct_renderer,
    uint32_t slot,
    void*    atlas,
    void*    tracked_renderer,
    void*    bound_graph,
    void*    control_bound_graph,
    bool     bound_clone_valid) noexcept {
    if (direct_renderer) return direct_renderer;
    if (atlas_is_cluster_detach_clone_slot(slot) && atlas && tracked_renderer && bound_graph &&
        bound_graph == control_bound_graph && bound_clone_valid) {
        return tracked_renderer;
    }
    return nullptr;
}

inline void* atlas_select_detach_renderer(
    void*    direct_renderer,
    uint32_t slot,
    void*    atlas,
    void*    tracked_renderer,
    void*    bound_graph,
    void*    control_bound_graph,
    bool     bound_clone_valid) noexcept {
    return atlas_select_live_renderer(
        direct_renderer, slot, atlas, tracked_renderer, bound_graph, control_bound_graph, bound_clone_valid);
}

// Bug C recovery: for Atlas cluster slots (>= 60) detach, allow tracked_renderer when its bound
// graph passes Atlas validation even if control_bound was cleared/replaced by an Atlas_Dtor / Clone() cycle.
inline void* atlas_select_detach_renderer_with_stale_control(
    void*    direct_renderer,
    uint32_t slot,
    void*    tracked_renderer,
    void*    bound_graph,
    bool     bound_graph_is_atlas) noexcept {
    if (direct_renderer) return direct_renderer;
    if (atlas_is_cluster_detach_clone_slot(slot) && tracked_renderer && bound_graph && bound_graph_is_atlas) {
        return tracked_renderer;
    }
    return nullptr;
}

// Snapshot of the Atlas binding tuple (always read/updated atomically via AtlasBindingState).
struct AtlasBindingSnapshot {
    void* active_atlas   = nullptr;
    void* main_psg       = nullptr;
    void* atlas_renderer = nullptr;
    void* control_bound  = nullptr;
    void* attached_rend  = nullptr;
    void* attached_graph = nullptr;
};

inline constexpr size_t kMaxAttachedClusterGraphs = 1024;

// Mutex-guarded Atlas binding state. Never hold mutex_ across guarded_access, game calls, or logging.
class AtlasBindingState {
    mutable std::mutex   mutex_;
    AtlasBindingSnapshot state_{};
    void*                attached_cgs_[kMaxAttachedClusterGraphs]{};
    size_t               attached_cg_count_ = 0;

    void clear_attached_cgs_locked() noexcept {
        attached_cg_count_ = 0;
        std::fill(std::begin(attached_cgs_), std::end(attached_cgs_), nullptr);
    }

    void clear_renderer_locked() noexcept {
        state_.atlas_renderer = nullptr;
        state_.control_bound  = nullptr;
        state_.attached_rend  = nullptr;
        state_.attached_graph = nullptr;
        clear_attached_cgs_locked();
    }

public:
    AtlasBindingSnapshot snapshot() const noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        return state_;
    }

    bool is_cg_attached(void* renderer, void* cg) const noexcept {
        if (!renderer || !cg) return false;
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.atlas_renderer != renderer) return false;
        for (size_t i = 0; i < attached_cg_count_; ++i) {
            if (attached_cgs_[i] == cg) return true;
        }
        return false;
    }

    bool mark_cg_attached(void* renderer, void* cg) noexcept {
        if (!renderer || !cg) return false;
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.atlas_renderer != renderer) return false;
        for (size_t i = 0; i < attached_cg_count_; ++i) {
            if (attached_cgs_[i] == cg) return false;
        }
        if (attached_cg_count_ >= kMaxAttachedClusterGraphs) return false;
        attached_cgs_[attached_cg_count_++] = cg;
        return true;
    }

    bool mark_cg_detached(void* renderer, void* cg) noexcept {
        if (!renderer || !cg) return false;
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.atlas_renderer != renderer) return false;
        for (size_t i = 0; i < attached_cg_count_; ++i) {
            if (attached_cgs_[i] == cg) {
                attached_cgs_[i]                  = attached_cgs_[--attached_cg_count_];
                attached_cgs_[attached_cg_count_] = nullptr;
                return true;
            }
        }
        return false;
    }

    size_t attached_cg_count() const noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        return attached_cg_count_;
    }

    void set_main_psg(void* psg) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        state_.main_psg = psg;
    }

    bool clear_main_psg_if(void* expected_psg) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.main_psg != expected_psg) return false;
        state_.main_psg = nullptr;
        return true;
    }

    bool replace_active_atlas_if(void* expected_atlas, void* next_atlas) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.active_atlas != expected_atlas) return false;
        state_.active_atlas = next_atlas;
        return true;
    }

    AtlasBindingSnapshot bind_renderer_atlas(void* renderer, void* atlas) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        const AtlasBindingSnapshot prev = state_;
        if (state_.atlas_renderer != renderer || state_.active_atlas != atlas) {
            clear_attached_cgs_locked();
        }
        state_.active_atlas   = atlas;
        state_.atlas_renderer = renderer;
        return prev;
    }

    bool begin_attach(void* renderer, void* atlas, bool& out_needs_attach) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.active_atlas != atlas || state_.atlas_renderer != renderer) {
            out_needs_attach = false;
            return false;
        }
        // Keep control_bound intact until finish_attach_if_owner commits the new value,
        // so a failed attach does not leave control_bound clobbered to nullptr.
        out_needs_attach = (state_.attached_rend != renderer || state_.attached_graph != atlas);
        if (out_needs_attach) {
            state_.attached_rend  = nullptr;
            state_.attached_graph = nullptr;
        }
        return true;
    }

    bool finish_attach_if_owner(
        void* renderer,
        void* atlas,
        bool  commit_attachment,
        void* control_bound_graph) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (state_.active_atlas != atlas || state_.atlas_renderer != renderer) return false;
        if (commit_attachment) {
            state_.attached_rend  = renderer;
            state_.attached_graph = atlas;
        }
        state_.control_bound = control_bound_graph;
        return true;
    }

    bool retire_atlas(void* atlas) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (!atlas) {
            state_.active_atlas = nullptr;
            clear_renderer_locked();
            return true;
        }
        if (state_.control_bound == atlas) {
            state_.control_bound = nullptr;
        }
        if (state_.active_atlas == atlas) {
            state_.active_atlas = nullptr;
            clear_renderer_locked();
            return true;
        }
        return false;
    }

    bool clear_if_owner(void* expected_atlas, void* expected_psg, void* expected_renderer) noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        if (expected_atlas && state_.active_atlas != expected_atlas) return false;
        if (expected_psg && state_.main_psg != expected_psg) return false;
        if (expected_renderer &&
            state_.atlas_renderer != expected_renderer &&
            state_.attached_rend != expected_renderer) return false;
        if (expected_renderer && state_.atlas_renderer != expected_renderer) {
            state_.attached_rend  = nullptr;
            state_.attached_graph = nullptr;
            return true;
        }
        clear_renderer_locked();
        return true;
    }

    void reset() noexcept {
        std::lock_guard<std::mutex> lock(mutex_);
        state_ = {};
        clear_attached_cgs_locked();
    }
};

// Returns true iff destroying `self` should unbind the Atlas renderer before retire_atlas clears state.
inline bool atlas_should_unbind_on_dtor(void* self, const AtlasBindingSnapshot& snap) noexcept {
    return self != nullptr && (self == snap.active_atlas || self == snap.control_bound);
}

// Returns true iff Graph_SetGraph on `renderer` should detach any previously attached Atlas cluster
// graphs before swapping graphs. Graph_SetGraph (0x1409955c0) clones AtlasPassiveSkillGraph
// (vtable+0xF0 -> 0x141ef51b0) into renderer+0x728, so bound_graph != graph for same-graph Atlas
// calls (including re-entrant calls from Graph_AddClusterGraph/sub_1409956d0).
inline bool atlas_should_unbind_on_set_graph(
    void*                       renderer,
    void*                       graph,
    void*                       bound_graph,
    const AtlasBindingSnapshot& snap) noexcept {
    if (!renderer || (renderer != snap.atlas_renderer && renderer != snap.attached_rend)) {
        return false;
    }
    if (graph != nullptr &&
        (bound_graph == graph ||
         (renderer == snap.atlas_renderer && graph == snap.active_atlas) ||
         (renderer == snap.attached_rend && graph == snap.attached_graph))) {
        return false;
    }
    return true;
}

// Verified 3.29.3d struct offsets for pruning stale cluster PassiveSkillNodeUI* pointers from
// renderer+0x6E8 (hover map) before Graph_RemoveClusterGraph (0x140996CC0) frees them.
inline constexpr size_t kClusterGraphNodesBeginOffset   = 0x18;
inline constexpr size_t kClusterGraphNodesEndOffset     = 0x20;
inline constexpr size_t kClusterGraphNodeEntryStride    = 0x18;
inline constexpr size_t kClusterGraphNodePtrOffset      = 0x08;
inline constexpr size_t kRendererNodeMapHeadOffset      = 0x1438;
inline constexpr size_t kRendererNodeMapKeyOffset       = 0x10;
inline constexpr size_t kRendererNodeMapUiNodeOffset    = 0x18;
inline constexpr size_t kRendererHoverMapHeadOffset     = 0x6F0;
inline constexpr size_t kRendererHoverMapVecBeginOffset = 0x18;
inline constexpr size_t kRendererHoverMapVecEndOffset   = 0x20;
inline constexpr size_t kRendererJewelSocketsBeginOffset = 0x6D0;
inline constexpr size_t kRendererJewelSocketsEndOffset   = 0x6D8;
inline constexpr size_t kRendererJewelSocketEntryStride  = 0x10;
inline constexpr size_t kMaxClusterGraphNodes           = 256;
inline constexpr size_t kMaxRendererNodeMapEntries      = 16384;
inline constexpr size_t kMaxRendererHoverMapBuckets     = 16384;
inline constexpr size_t kMaxRendererHoverMapVectorNodes = 4096;
inline constexpr size_t kMaxRendererJewelSockets        = 4096;

// Returns true iff `renderer`+0x1438 already contains a non-null PassiveSkillNodeUI* for any
// node ID belonging to `cg`. Ground-truth guard against duplicate Graph_AddClusterGraph calls
// across multi-renderer Graph_SetGraph rotations.
template <typename GetNodeId>
bool atlas_renderer_has_cluster_graph(
    void*       renderer,
    void*       cg,
    GetNodeId&& get_node_id) noexcept {
    if (!renderer || !cg) return false;
    const auto* cg_bytes = static_cast<const uint8_t*>(cg);
    if (!ptr_readable_cached(cg_bytes, kClusterGraphNodesEndOffset + sizeof(void*))) return false;
    const auto* cg_begin = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesBeginOffset);
    const auto* cg_end   = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesEndOffset);
    if (!atlas_valid_span(cg_begin, cg_end, kClusterGraphNodeEntryStride, kMaxClusterGraphNodes) ||
        cg_begin == cg_end) {
        return false;
    }
    const size_t cg_count = static_cast<size_t>(cg_end - cg_begin) / kClusterGraphNodeEntryStride;
    if (!ptr_readable_cached(cg_begin, cg_count * kClusterGraphNodeEntryStride)) return false;

    uint32_t target_ids[kMaxClusterGraphNodes]{};
    size_t   target_count = 0;
    for (size_t i = 0; i < cg_count; ++i) {
        void* graph_node = *reinterpret_cast<void* const*>(
            cg_begin + i * kClusterGraphNodeEntryStride + kClusterGraphNodePtrOffset);
        uint32_t node_id = 0;
        if (graph_node && get_node_id(graph_node, node_id)) {
            target_ids[target_count++] = node_id;
        }
    }
    if (target_count == 0) return false;

    const auto* rend_bytes = static_cast<const uint8_t*>(renderer);
    if (!ptr_readable_cached(rend_bytes + kRendererNodeMapHeadOffset, sizeof(void*))) return false;
    const void* node_head = *reinterpret_cast<const void* const*>(rend_bytes + kRendererNodeMapHeadOffset);
    if (!node_head || !ptr_readable_cached(node_head, sizeof(void*))) return false;

    const void* node_entry = *reinterpret_cast<const void* const*>(node_head);
    for (size_t steps = 0; node_entry && node_entry != node_head && steps < kMaxRendererNodeMapEntries; ++steps) {
        const auto* entry_bytes = static_cast<const uint8_t*>(node_entry);
        if (!ptr_readable_cached(entry_bytes, kRendererNodeMapUiNodeOffset + sizeof(void*))) break;
        const uint32_t key = *reinterpret_cast<const uint32_t*>(entry_bytes + kRendererNodeMapKeyOffset);
        void* ui_node = *reinterpret_cast<void* const*>(entry_bytes + kRendererNodeMapUiNodeOffset);
        if (ui_node != nullptr) {
            for (size_t t = 0; t < target_count; ++t) {
                if (target_ids[t] == key) return true;
            }
        }
        node_entry = *reinterpret_cast<const void* const*>(entry_bytes);
    }
    return false;
}

// Checks that renderer+0x1438 (the node-map sentinel list walked by Graph_RemoveClusterGraph
// at 0x140996D30..0x140996D58) is intact and readable up to each entry's ui_node field before
// calling into native removal during teardown.
template <typename IsReadable>
bool atlas_renderer_node_map_readable(const void* renderer, IsReadable&& is_readable) noexcept {
    if (!renderer) return false;
    const auto* rend_bytes = static_cast<const uint8_t*>(renderer);
    if (!is_readable(rend_bytes + kRendererNodeMapHeadOffset, sizeof(void*))) return false;
    const void* node_head = *reinterpret_cast<const void* const*>(rend_bytes + kRendererNodeMapHeadOffset);
    if (!node_head || !is_readable(node_head, sizeof(void*))) return false;
    const void* node_entry = *reinterpret_cast<const void* const*>(node_head);
    for (size_t steps = 0; node_entry && node_entry != node_head && steps < kMaxRendererNodeMapEntries; ++steps) {
        const auto* entry_bytes = static_cast<const uint8_t*>(node_entry);
        if (!is_readable(entry_bytes, kRendererNodeMapUiNodeOffset + sizeof(void*))) return false;
        node_entry = *reinterpret_cast<const void* const*>(entry_bytes);
    }
    return node_entry == node_head;
}

// Zero-allocation helper: erase-removes ALL entries in renderer+0x6D0..0x6D8 (jewel socket list)
// belonging to `cg` before Graph_RemoveClusterGraph frees their UI nodes. Stock 0x140996D80 only
// removes the FIRST matching entry, leaving duplicates dangling for 0x14098DCEB -> GetAbsPos(NULL).
template <typename GetNodeId, typename IsWritable>
size_t atlas_prune_cluster_nodes_from_jewel_sockets(
    void*        renderer,
    void*        cg,
    GetNodeId&&  get_node_id,
    IsWritable&& is_writable) noexcept {
    if (!renderer || !cg) return 0;
    const auto* cg_bytes = static_cast<const uint8_t*>(cg);
    if (!ptr_readable_cached(cg_bytes, kClusterGraphNodesEndOffset + sizeof(void*))) return 0;
    const auto* cg_begin = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesBeginOffset);
    const auto* cg_end   = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesEndOffset);
    if (!atlas_valid_span(cg_begin, cg_end, kClusterGraphNodeEntryStride, kMaxClusterGraphNodes) ||
        cg_begin == cg_end) {
        return 0;
    }
    const size_t cg_count = static_cast<size_t>(cg_end - cg_begin) / kClusterGraphNodeEntryStride;
    if (!ptr_readable_cached(cg_begin, cg_count * kClusterGraphNodeEntryStride)) return 0;

    void*    target_nodes[kMaxClusterGraphNodes]{};
    uint32_t target_ids[kMaxClusterGraphNodes]{};
    size_t   target_count = 0;
    for (size_t i = 0; i < cg_count; ++i) {
        void* graph_node = *reinterpret_cast<void* const*>(
            cg_begin + i * kClusterGraphNodeEntryStride + kClusterGraphNodePtrOffset);
        if (!graph_node) continue;
        target_nodes[target_count] = graph_node;
        uint32_t node_id = 0;
        target_ids[target_count] = get_node_id(graph_node, node_id) ? node_id : UINT32_MAX;
        ++target_count;
    }
    if (target_count == 0) return 0;

    auto* rend_bytes = static_cast<uint8_t*>(renderer);
    if (!ptr_readable_cached(rend_bytes + kRendererJewelSocketsBeginOffset, 2 * sizeof(void*))) return 0;
    uint8_t* vec_begin = *reinterpret_cast<uint8_t**>(rend_bytes + kRendererJewelSocketsBeginOffset);
    uint8_t* vec_end   = *reinterpret_cast<uint8_t**>(rend_bytes + kRendererJewelSocketsEndOffset);
    if (!atlas_valid_span(vec_begin, vec_end, kRendererJewelSocketEntryStride, kMaxRendererJewelSockets) ||
        vec_begin == vec_end) {
        return 0;
    }
    const size_t vec_count = static_cast<size_t>(vec_end - vec_begin) / kRendererJewelSocketEntryStride;
    const size_t vec_bytes = vec_count * kRendererJewelSocketEntryStride;
    if (!ptr_readable_cached(vec_begin, vec_bytes) ||
        !is_writable(vec_begin, vec_bytes) ||
        !is_writable(rend_bytes + kRendererJewelSocketsEndOffset, sizeof(void*))) {
        return 0;
    }

    size_t write = 0;
    size_t pruned = 0;
    for (size_t i = 0; i < vec_count; ++i) {
        uint8_t* entry = vec_begin + i * kRendererJewelSocketEntryStride;
        void* entry_node = *reinterpret_cast<void* const*>(entry);
        uint32_t entry_id = UINT32_MAX;
        bool id_loaded = false;
        bool match = false;
        for (size_t t = 0; t < target_count; ++t) {
            if (entry_node == target_nodes[t]) {
                match = true;
                break;
            }
            if (target_ids[t] != UINT32_MAX && entry_node != nullptr) {
                if (!id_loaded) {
                    uint32_t tmp = 0;
                    if (get_node_id(entry_node, tmp)) entry_id = tmp;
                    id_loaded = true;
                }
                if (entry_id == target_ids[t]) {
                    match = true;
                    break;
                }
            }
        }
        if (match) {
            ++pruned;
            continue;
        }
        if (write != i) {
            std::memcpy(vec_begin + write * kRendererJewelSocketEntryStride, entry, kRendererJewelSocketEntryStride);
        }
        ++write;
    }
    if (write != vec_count) {
        *reinterpret_cast<uint8_t**>(rend_bytes + kRendererJewelSocketsEndOffset) =
            vec_begin + write * kRendererJewelSocketEntryStride;
    }
    return pruned;
}

// Zero-allocation helper: collects PassiveSkillNodeUI* pointers belonging to `cg` from renderer+0x1438
// and erase-removes them in-place from every vector in renderer+0x6F0 (hover map) before removal frees them.
// Returns the number of stale pointers removed. Caller must invoke inside guarded_access with no mutex held.
template <typename GetNodeId, typename IsWritable>
size_t atlas_prune_cluster_nodes_from_hover_map(
    void*       renderer,
    void*       cg,
    GetNodeId&& get_node_id,
    IsWritable&& is_writable) noexcept {
    if (!renderer || !cg) return 0;
    const auto* cg_bytes = static_cast<const uint8_t*>(cg);
    if (!ptr_readable_cached(cg_bytes, kClusterGraphNodesEndOffset + sizeof(void*))) return 0;
    const auto* cg_begin = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesBeginOffset);
    const auto* cg_end   = *reinterpret_cast<const uint8_t* const*>(cg_bytes + kClusterGraphNodesEndOffset);
    if (!atlas_valid_span(cg_begin, cg_end, kClusterGraphNodeEntryStride, kMaxClusterGraphNodes) ||
        cg_begin == cg_end) {
        return 0;
    }
    const size_t cg_count = static_cast<size_t>(cg_end - cg_begin) / kClusterGraphNodeEntryStride;
    if (!ptr_readable_cached(cg_begin, cg_count * kClusterGraphNodeEntryStride)) return 0;

    uint32_t target_ids[kMaxClusterGraphNodes]{};
    size_t   target_count = 0;
    for (size_t i = 0; i < cg_count; ++i) {
        void* graph_node = *reinterpret_cast<void* const*>(
            cg_begin + i * kClusterGraphNodeEntryStride + kClusterGraphNodePtrOffset);
        uint32_t node_id = 0;
        if (graph_node && get_node_id(graph_node, node_id)) {
            target_ids[target_count++] = node_id;
        }
    }
    if (target_count == 0) return 0;

    const auto* rend_bytes = static_cast<const uint8_t*>(renderer);
    if (!ptr_readable_cached(rend_bytes + kRendererNodeMapHeadOffset, sizeof(void*))) return 0;
    const void* node_head = *reinterpret_cast<const void* const*>(rend_bytes + kRendererNodeMapHeadOffset);
    if (!node_head || !ptr_readable_cached(node_head, sizeof(void*))) return 0;

    void*  dead_nodes[kMaxClusterGraphNodes]{};
    size_t dead_count = 0;
    const void* node_entry = *reinterpret_cast<const void* const*>(node_head);
    for (size_t steps = 0; node_entry && node_entry != node_head && steps < kMaxRendererNodeMapEntries; ++steps) {
        const auto* entry_bytes = static_cast<const uint8_t*>(node_entry);
        if (!ptr_readable_cached(entry_bytes, kRendererNodeMapUiNodeOffset + sizeof(void*))) break;
        const uint32_t key = *reinterpret_cast<const uint32_t*>(entry_bytes + kRendererNodeMapKeyOffset);
        void* ui_node = *reinterpret_cast<void* const*>(entry_bytes + kRendererNodeMapUiNodeOffset);
        if (ui_node != nullptr && dead_count < kMaxClusterGraphNodes) {
            bool wanted = false;
            for (size_t t = 0; t < target_count; ++t) {
                if (target_ids[t] == key) {
                    wanted = true;
                    break;
                }
            }
            if (wanted) {
                bool dup = false;
                for (size_t d = 0; d < dead_count; ++d) {
                    if (dead_nodes[d] == ui_node) {
                        dup = true;
                        break;
                    }
                }
                if (!dup) dead_nodes[dead_count++] = ui_node;
            }
        }
        node_entry = *reinterpret_cast<const void* const*>(entry_bytes);
    }
    if (dead_count == 0) return 0;

    if (!ptr_readable_cached(rend_bytes + kRendererHoverMapHeadOffset, sizeof(void*))) return 0;
    const void* hover_head = *reinterpret_cast<const void* const*>(rend_bytes + kRendererHoverMapHeadOffset);
    if (!hover_head || !ptr_readable_cached(hover_head, sizeof(void*))) return 0;

    size_t pruned = 0;
    void* entry = *reinterpret_cast<void* const*>(hover_head);
    for (size_t bsteps = 0; entry && entry != hover_head && bsteps < kMaxRendererHoverMapBuckets; ++bsteps) {
        auto* entry_bytes = static_cast<uint8_t*>(entry);
        if (!ptr_readable_cached(entry_bytes, kRendererHoverMapVecEndOffset + sizeof(void*))) break;
        void** vec_begin = *reinterpret_cast<void***>(entry_bytes + kRendererHoverMapVecBeginOffset);
        void** vec_end   = *reinterpret_cast<void***>(entry_bytes + kRendererHoverMapVecEndOffset);
        if (atlas_valid_span(vec_begin, vec_end, sizeof(void*), kMaxRendererHoverMapVectorNodes) &&
            vec_begin != vec_end) {
            const size_t vec_count = static_cast<size_t>(vec_end - vec_begin);
            const size_t vec_bytes = vec_count * sizeof(void*);
            if (ptr_readable_cached(vec_begin, vec_bytes)) {
                size_t write = 0;
                bool   writable_checked = false;
                bool   bucket_writable  = false;
                for (size_t i = 0; i < vec_count; ++i) {
                    void* candidate = vec_begin[i];
                    bool  is_dead   = false;
                    for (size_t d = 0; d < dead_count; ++d) {
                        if (dead_nodes[d] == candidate) {
                            is_dead = true;
                            break;
                        }
                    }
                    if (is_dead) {
                        if (!writable_checked) {
                            writable_checked = true;
                            bucket_writable = is_writable(vec_begin, vec_bytes) &&
                                              is_writable(entry_bytes + kRendererHoverMapVecEndOffset, sizeof(void*));
                            if (!bucket_writable) break;
                        }
                        ++pruned;
                        continue;
                    }
                    if (write != i && bucket_writable) {
                        vec_begin[write] = candidate;
                    }
                    ++write;
                }
                if (bucket_writable && write != vec_count) {
                    *reinterpret_cast<void***>(entry_bytes + kRendererHoverMapVecEndOffset) = vec_begin + write;
                }
            }
        }
        entry = *reinterpret_cast<void* const*>(entry_bytes);
    }
    return pruned;
}

// Runs `remove_one(i)` inside its own `guarded_access` after checking `is_valid()`.
// A fault on one graph does not skip the rest, while invalidation stops further calls.
template <typename RemoveOne, typename IsValid>
bool atlas_remove_all_guarded(size_t count, RemoveOne&& remove_one, IsValid&& is_valid) noexcept {
    bool all_ok = true;
    for (size_t i = 0; i < count; ++i) {
        bool valid = false;
        bool ran   = false;
        const bool ok = guarded_access([&] {
            valid = is_valid();
            if (!valid) return;
            ran = true;
            remove_one(i);
        });
        if (!ok && !ran) return false;
        if (!valid) return false;
        all_ok &= ok;
    }
    return all_ok;
}

// Returns true iff a graph control bound to the Atlas graph is the one that draws the Atlas tree. Controls with the skip
// vtable (an ascendancy wheel on the tree) share the graph but must not take the cluster renderer over.
constexpr bool atlas_tracks_renderer(uint64_t control_vtable, uint64_t skip_vtable) noexcept {
    return skip_vtable == 0 || control_vtable != skip_vtable;
}

// Sets the control vtable that the SetGraph detour does not track as the Atlas renderer; 0 clears it.
void atlas_set_renderer_skip_vtable(uint64_t vtable) noexcept;

// Live Win64 hook lifecycle (fail-closed, gated on NM_BUILD_3_29_3D_328228).
bool install_atlas_cluster_hooks(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept;
bool uninstall_atlas_cluster_hooks(HookEngine* hooks) noexcept;

// Unbinds attached Atlas cluster graphs before entering an area loading screen.
void atlas_cluster_on_area_loading_enter() noexcept;

// Offset of PassiveTreeGraphRenderer's staggered allocation-callback queue (sub_140982950).
inline constexpr size_t kGraphRendererStaggeredOffset = 0x1760;

// ABI layout of stock sub_141F034E0 return value (8 bytes).
struct AtlasRefundSubtreeResult {
    uint32_t cost   = 0;
    uint8_t  valid  = 0;
    uint8_t  pad[3] = {};
};
static_assert(sizeof(AtlasRefundSubtreeResult) == 8, "RefundSubtreeResult must be 8 bytes");

struct AtlasClusterSubtreeNode {
    uint16_t id              = 0;
    bool     is_allocated    = false;
    bool     is_just_icon    = false;
    bool     has_respec_mult = false;
    int32_t  respec_mult     = 1;
};

// Computes RefundSubtreeResult for an Atlas cluster jewel's own nodes.
// Returns {0, 0} when a nested child jewel is attached or no refundable nodes are allocated.
inline AtlasRefundSubtreeResult atlas_compute_cluster_subtree_refund(
    const AtlasClusterSubtreeNode* nodes,
    size_t                         count,
    bool                           has_nested_child) noexcept {
    AtlasRefundSubtreeResult res{};
    if (has_nested_child || !nodes || count == 0) {
        return res;
    }
    uint32_t allocated_count = 0;
    uint64_t total_cost      = 0;
    for (size_t i = 0; i < count; ++i) {
        const auto& n = nodes[i];
        if (!n.is_allocated || n.is_just_icon) {
            continue;
        }
        ++allocated_count;
        // Match detour_psg_get_refund_subtree: only IsJewelSocket (+0x65) / IsKeystone (+0x4A) set respec_mult;
        // small passives and notables default to 0 refund points.
        uint64_t node_cost = 0;
        if (n.has_respec_mult) {
            node_cost = n.respec_mult > 0 ? static_cast<uint64_t>(n.respec_mult) : 0ULL;
        }
        total_cost += node_cost;
    }
    if (allocated_count == 0) {
        return res;
    }
    res.cost  = total_cost > UINT32_MAX ? UINT32_MAX : static_cast<uint32_t>(total_cost);
    res.valid = 1;
    return res;
}

// Returns true if `root_cg` has any nested child cluster graph attached.
// Fails closed (returns true) if `get_children` reports an unreadable graph edge.
template <typename GetChildren>
bool atlas_cluster_has_nested_child(void* root_cg, GetChildren&& get_children) noexcept {
    if (!root_cg) return false;
    void*  children[kMaxClusterGraphNodes]{};
    size_t child_count = 0;
    if (!get_children(root_cg, children, kMaxClusterGraphNodes, child_count)) {
        return true;
    }
    for (size_t i = 0; i < child_count; ++i) {
        void* child = children[i];
        if (child && child != root_cg) {
            return true;
        }
    }
    return false;
}

// Fail-closed slot gate for ClusterGraph_CollectAlsoGrant.
template <typename IsReadable>
inline bool atlas_cg_is_atlas_slot(const void* cg, size_t slot_offset, IsReadable&& is_readable) noexcept {
    if (!cg) return false;
    const auto* slot_ptr = static_cast<const uint8_t*>(cg) + slot_offset;
    if (!is_readable(slot_ptr, sizeof(uint32_t))) return false;
    const uint32_t slot_val = *reinterpret_cast<const uint32_t*>(slot_ptr);
    return atlas_is_cluster_detach_clone_slot(slot_val);
}

// RAII scope guard for restoring state even when a wrapped call throws.
template <typename RestoreFn>
class ScopedRestore {
    RestoreFn restore_;
    bool      active_ = true;

public:
    explicit ScopedRestore(RestoreFn&& restore) noexcept : restore_(std::move(restore)) {}
    ScopedRestore(const ScopedRestore&)            = delete;
    ScopedRestore& operator=(const ScopedRestore&) = delete;
    ~ScopedRestore() noexcept {
        if (active_) restore_();
    }
    void dismiss() noexcept { active_ = false; }
};

// RAII guard that temporarily replaces a uint32_t field (e.g. main_psg->RefundPoints) and
// restores the original value (preserving any concurrent delta) if the target is still writable.
class ScopedUint32Swap {
    uint32_t* target_      = nullptr;
    uint32_t  saved_       = 0;
    uint32_t  replacement_ = 0;
    bool      swapped_     = false;

public:
    ScopedUint32Swap() noexcept = default;
    ScopedUint32Swap(uint32_t* target, uint32_t replacement) noexcept
        : target_(target), replacement_(replacement) {
        if (!target_) return;
        guarded_access([&] {
#if defined(_WIN32)
            if (!ptr_writable(target_, sizeof(uint32_t))) return;
#endif
            saved_   = *target_;
            *target_ = replacement_;
            swapped_ = true;
        });
    }
    ScopedUint32Swap(const ScopedUint32Swap&)            = delete;
    ScopedUint32Swap& operator=(const ScopedUint32Swap&) = delete;
    ~ScopedUint32Swap() noexcept { restore(); }

    bool swapped() const noexcept { return swapped_; }

    void restore() noexcept {
        if (!swapped_ || !target_) return;
        uint32_t*      target      = target_;
        const uint32_t saved       = saved_;
        const uint32_t replacement = replacement_;
        target_  = nullptr;
        swapped_ = false;
        guarded_access([&] {
#if defined(_WIN32)
            if (!ptr_writable(target, sizeof(uint32_t))) return;
#endif
            const uint32_t current = *target;
            // Restore saved_ when unchanged or decremented (call_orig spending an Atlas refund point
            // must not debit character RefundPoints); preserve positive concurrent updates via delta.
            if (current <= replacement) {
                *target = saved;
            } else {
                const uint64_t delta = static_cast<uint64_t>(current - replacement);
                const uint64_t next  = static_cast<uint64_t>(saved) + delta;
                *target = next > UINT32_MAX ? UINT32_MAX : static_cast<uint32_t>(next);
            }
        });
    }
};

// True when ClearStaggeredAnims(queue) should be skipped during an Atlas preset swap
// so pending OnNodeAllocated (video + jewel sound) callbacks survive RemoveClusterGraph.
inline bool atlas_should_skip_clear_staggered_anims(
    bool        preserving_on_preset_swap,
    const void* atlas_renderer,
    const void* queue) noexcept {
    if (!preserving_on_preset_swap || !atlas_renderer || !queue) {
        return false;
    }
    return queue == static_cast<const uint8_t*>(atlas_renderer) + kGraphRendererStaggeredOffset;
}

// Cooperative callbacks invoked by passive_tree_patch's single PassiveTreeState::IsAllocated hook
// so passive_tree_patch and atlas_cluster_jewels never double-hook 0x141efc8d0.
void atlas_cluster_observe_main_psg(void* psg) noexcept;
bool atlas_cluster_try_redirect_is_allocated(const void* node_ref, uint8_t& out_allocated) noexcept;

inline constexpr int32_t  kPassiveSkillTypeRegular      = 0;
inline constexpr int32_t  kPassiveSkillTypeAtlasVal     = 1;
inline constexpr int32_t  kPassiveSkillTypeGenesis      = 2;
inline constexpr uint32_t kClusterJewelThemeStatId      = 0x2B47u; // 11079 (1-based)
// Disabled by default (0) so stock stat 11115 (0x2B6B) is never misclassified as an Atlas marker.
inline constexpr uint32_t kAtlasJewelMarkerStatId       = 0u;
inline constexpr uint32_t kItemClassJewel               = 0x2Au;   // 42
inline constexpr uint32_t kInvSlotTypePassiveJewels     = 0x0Du;   // 13

// True when a PassiveSkills.Id string starts with "atlas_".
inline bool atlas_is_atlas_cluster_theme_id(const wchar_t* id) noexcept {
    if (!id) return false;
    static constexpr wchar_t kPrefix[] = L"atlas_";
    for (size_t i = 0; i < 6; ++i) {
        if (id[i] != kPrefix[i]) return false;
    }
    return true;
}

// Recognizes an Atlas cluster jewel (including Atlas Voices) from either
// an Atlas PassiveTreeExpansionSkills theme (SkillType == 1 or "atlas_" id prefix)
// or an explicit Atlas marker stat.
inline bool atlas_is_atlas_cluster_jewel(
    bool           has_theme,
    int32_t        theme_skill_type,
    const wchar_t* theme_id,
    bool           has_atlas_marker) noexcept {
    if (has_atlas_marker) return true;
    if (!has_theme) return false;
    if (theme_skill_type == kPassiveSkillTypeAtlasVal) return true;
    return atlas_is_atlas_cluster_theme_id(theme_id);
}

// Returns true iff ClusterGraph_Build should take the Atlas retry path for slot >= 60,
// pass through directly (slot < 60 or already owned by Atlas), or fail closed (return 0).
enum class AtlasClusterBuildAction {
    CallOrig,
    RetryWithAtlas,
    FailClosed,
};

inline constexpr AtlasClusterBuildAction atlas_cluster_build_action(
    uint32_t slot_val,
    bool     owner_is_atlas,
    bool     should_retry,
    bool     has_atlas) noexcept {
    if (!atlas_is_cluster_detach_clone_slot(slot_val) || owner_is_atlas) {
        return AtlasClusterBuildAction::CallOrig;
    }
    if (should_retry && has_atlas) {
        return AtlasClusterBuildAction::RetryWithAtlas;
    }
    return AtlasClusterBuildAction::FailClosed;
}

// Cross-tree socket compatibility predicate for Inventory::CanPlaceItem.
// Returns true to allow (defer to stock size/allocation checks),
// false to reject (return 0 -> PoE plays GenericFail.ogg and red highlight).
inline bool atlas_check_cross_tree_jewel_socket(
    int32_t socket_skill_type,
    bool    is_cluster_jewel,
    bool    is_atlas_cluster_jewel) noexcept {
    if (!is_cluster_jewel || socket_skill_type == kPassiveSkillTypeGenesis) {
        return true;
    }
    if (socket_skill_type == kPassiveSkillTypeAtlasVal) {
        return is_atlas_cluster_jewel;
    }
    if (socket_skill_type == kPassiveSkillTypeRegular) {
        return !is_atlas_cluster_jewel;
    }
    return true;
}

// Fail-closed CanPlaceItem predicate for non-Genesis passive jewel sockets.
// Returns true to reject placement immediately (return 0).
inline bool atlas_should_reject_can_place_jewel(
    bool    sock_ok,
    int32_t socket_skill_type,
    bool    cls_ok,
    bool    is_cluster,
    bool    is_atlas) noexcept {
    const bool is_non_genesis_socket = !sock_ok || socket_skill_type != kPassiveSkillTypeGenesis;
    if (!is_non_genesis_socket) {
        return false;
    }
    if (!cls_ok) {
        return true;
    }
    if (!is_cluster) {
        // Match Core LE#2579 Items.cs:686: reject non-cluster jewels in Atlas sockets.
        return sock_ok && socket_skill_type == kPassiveSkillTypeAtlasVal;
    }
    if (!sock_ok) {
        return true;
    }
    return !atlas_check_cross_tree_jewel_socket(socket_skill_type, is_cluster, is_atlas);
}

// Generic registration API (empty rule tables by default; marker defaults to 0 / disabled).
inline constexpr size_t kMaxAtlasEmptyNodeRewrites = 256;
inline constexpr size_t kMaxAtlasNodeIdChars       = 128;

struct AtlasAlsoGrantPair {
    uint32_t reused_stat_id = 0;
    uint32_t target_stat_id = 0;
};

struct AtlasEmptyNodeRewriteRule {
    std::wstring source_prefix;
    std::wstring target_id;
};

nm_status_t atlas_cluster_register_also_grant(uint32_t reused_stat_id, uint32_t target_stat_id) noexcept;
void        atlas_cluster_clear_also_grants() noexcept;
std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> atlas_cluster_snapshot_also_grant_pairs() noexcept;
size_t      atlas_cluster_copy_also_grant_pairs(std::vector<AtlasAlsoGrantPair>& out_pairs) noexcept;
size_t      atlas_cluster_also_grant_count() noexcept;

nm_status_t atlas_cluster_register_empty_node_rewrite(const char* source_prefix_utf8, const char* target_node_id_utf8) noexcept;
void        atlas_cluster_clear_empty_node_rewrites() noexcept;
size_t      atlas_cluster_copy_empty_node_rewrites(std::vector<AtlasEmptyNodeRewriteRule>& out_rules) noexcept;
size_t      atlas_cluster_empty_node_rewrite_count() noexcept;
bool        atlas_cluster_match_empty_node_rewrite(const wchar_t* node_id, size_t available_chars, std::wstring& out_target_id) noexcept;

bool        atlas_cluster_set_marker_stat_id(uint32_t stat_id) noexcept;
void        atlas_cluster_remove_marker_stat_id(uint32_t stat_id) noexcept;
uint32_t    atlas_cluster_get_marker_stat_id() noexcept;
size_t      atlas_cluster_copy_marker_stat_ids(std::vector<uint32_t>& out_ids) noexcept;
void        atlas_cluster_reset_registrations() noexcept;

} // namespace nativemods
