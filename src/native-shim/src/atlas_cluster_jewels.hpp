#pragma once

#include "nativemods_abi.h"
#include "readable_cache.hpp"

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <functional>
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
    if (!atlas_valid_span(begin, end, sizeof(void*), 64)) return false;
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

// Returns true iff a ClusterGraph's owner .psg matches the target PassiveSkillTreeGraphView's .psg.
bool atlas_cluster_filter_matches_view(const void* cg_owner_psg, const void* view_psg) noexcept;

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

// Cooperative callbacks invoked by passive_tree_patch's single PassiveTreeState::IsAllocated hook
// so passive_tree_patch and atlas_cluster_jewels never double-hook 0x141efc8d0.
void atlas_cluster_observe_main_psg(void* psg) noexcept;
bool atlas_cluster_try_redirect_is_allocated(const void* node_ref, uint8_t& out_allocated) noexcept;

} // namespace nativemods
