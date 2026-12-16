#pragma once

#include "nativemods_abi.h"

#include <cstddef>
#include <cstdint>
#include <functional>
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

struct AtlasClusterNeighbor {
    uint16_t id = 0;
    bool     is_cluster = false;
};

using AtlasClusterNeighborFn = std::function<void(uint16_t node_id, std::vector<AtlasClusterNeighbor>& out_neighbors)>;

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
using AtlasStaticNeighborFn = std::function<void(uint16_t node_id, std::vector<uint16_t>& out_neighbors, bool& out_adjacent_to_root)>;
bool atlas_can_refund_static_node(
    const std::vector<uint16_t>& static_allocated,
    uint16_t                     target_id,
    const AtlasStaticNeighborFn& get_neighbors);

// Returns true iff refunding a normal Atlas node must be blocked because it is a jewel socket
// that currently has an expanded cluster jewel attached.
bool atlas_should_block_socket_refund(bool is_jewel_socket, bool has_cluster_neighbor) noexcept;

// Returns true iff a ClusterGraph's owner .psg matches the target PassiveSkillTreeGraphView's .psg.
bool atlas_cluster_filter_matches_view(const void* cg_owner_psg, const void* view_psg) noexcept;

// Live Win64 hook lifecycle (fail-closed, gated on NM_BUILD_3_29_3D_328228).
bool install_atlas_cluster_hooks(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept;
void uninstall_atlas_cluster_hooks(HookEngine* hooks) noexcept;

// Cooperative callbacks invoked by passive_tree_patch's single PassiveTreeState::IsAllocated hook
// so passive_tree_patch and atlas_cluster_jewels never double-hook 0x141efc8d0.
void atlas_cluster_observe_main_psg(void* psg) noexcept;
bool atlas_cluster_try_redirect_is_allocated(const void* node_ref, uint8_t& out_allocated) noexcept;

} // namespace nativemods
