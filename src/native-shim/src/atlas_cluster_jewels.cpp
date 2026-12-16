#include "atlas_cluster_jewels.hpp"

#include "address_table.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstring>
#include <limits>
#include <mutex>
#include <queue>
#include <thread>
#include <type_traits>
#include <unordered_set>

#if defined(_WIN32)
#include <windows.h>
#endif

namespace nativemods {

bool atlas_allocated_contains(const uint16_t* begin, const uint16_t* end, uint16_t id) noexcept {
    if (!begin || !end || begin >= end) {
        return false;
    }
    return std::binary_search(begin, end, id);
}

bool atlas_can_allocate_cluster_node(
    const uint16_t* allocated_begin,
    const uint16_t* allocated_end,
    int32_t         unspent_points,
    uint16_t        target_id,
    const uint16_t* neighbor_ids,
    size_t          neighbor_count,
    bool            ignore_already_allocated) noexcept {
    if (unspent_points <= 0 || !neighbor_ids || neighbor_count == 0) {
        return false;
    }
    if (!ignore_already_allocated && atlas_allocated_contains(allocated_begin, allocated_end, target_id)) {
        return false;
    }
    for (size_t i = 0; i < neighbor_count; ++i) {
        if (atlas_allocated_contains(allocated_begin, allocated_end, neighbor_ids[i])) {
            return true;
        }
    }
    return false;
}

bool atlas_can_refund_cluster_node(
    const uint16_t*               allocated_begin,
    const uint16_t*               allocated_end,
    uint16_t                      target_id,
    const AtlasClusterNeighborFn& get_neighbors) {
    if (!get_neighbors || !atlas_allocated_contains(allocated_begin, allocated_end, target_id)) {
        return false;
    }

    // 1. Discover the connected component of allocated cluster nodes containing target_id,
    //    and collect any allocated cluster nodes (other than target_id) that directly touch
    //    an allocated non-cluster anchor (the Atlas jewel socket).
    std::unordered_set<uint16_t>      component;
    std::queue<uint16_t>              explore;
    std::vector<uint16_t>             anchors;
    std::vector<AtlasClusterNeighbor> neighbors;

    component.insert(target_id);
    explore.push(target_id);

    constexpr size_t kMaxClusterComponent = 1024;
    while (!explore.empty()) {
        const uint16_t cur = explore.front();
        explore.pop();
        neighbors.clear();
        get_neighbors(cur, neighbors);

        bool touches_allocated_anchor = false;
        for (const AtlasClusterNeighbor& nb : neighbors) {
            if (!atlas_allocated_contains(allocated_begin, allocated_end, nb.id)) {
                continue;
            }
            if (!nb.is_cluster) {
                touches_allocated_anchor = true;
            } else if (component.insert(nb.id).second) {
                if (component.size() > kMaxClusterComponent) {
                    // Fail closed rather than silently evaluating a truncated subgraph.
                    return false;
                }
                explore.push(nb.id);
            }
        }
        if (touches_allocated_anchor && cur != target_id) {
            anchors.push_back(cur);
        }
    }

    // If target_id is the only allocated cluster node in this component, refunding it is always valid.
    if (component.size() <= 1) {
        return true;
    }

    // 2. BFS from all remaining anchored cluster nodes, excluding target_id.
    std::unordered_set<uint16_t> reached;
    std::queue<uint16_t>         bfs;
    for (uint16_t a : anchors) {
        if (reached.insert(a).second) {
            bfs.push(a);
        }
    }

    while (!bfs.empty()) {
        const uint16_t cur = bfs.front();
        bfs.pop();
        neighbors.clear();
        get_neighbors(cur, neighbors);
        for (const AtlasClusterNeighbor& nb : neighbors) {
            if (!nb.is_cluster || nb.id == target_id) {
                continue;
            }
            if (component.count(nb.id) && reached.insert(nb.id).second) {
                bfs.push(nb.id);
            }
        }
    }

    return reached.size() == (component.size() - 1);
}

bool atlas_can_refund_static_node(
    const std::vector<uint16_t>& static_allocated,
    uint16_t                     target_id,
    const AtlasStaticNeighborFn& get_neighbors) {
    if (!get_neighbors || static_allocated.empty()) {
        return false;
    }
    if (!std::binary_search(static_allocated.begin(), static_allocated.end(), target_id)) {
        return false;
    }
    if (static_allocated.size() <= 1) {
        return true;
    }

    std::unordered_set<uint16_t> remaining;
    remaining.reserve(static_allocated.size());
    for (uint16_t id : static_allocated) {
        if (id != target_id) {
            remaining.insert(id);
        }
    }

    std::unordered_set<uint16_t> reached;
    reached.reserve(remaining.size());
    std::queue<uint16_t>  bfs;
    std::vector<uint16_t> neighbors;

    // Seed BFS with every remaining static allocated node adjacent to the Atlas start root.
    for (uint16_t id : static_allocated) {
        if (id == target_id) {
            continue;
        }
        neighbors.clear();
        bool adj_root = false;
        get_neighbors(id, neighbors, adj_root);
        if (adj_root && reached.insert(id).second) {
            bfs.push(id);
        }
    }

    while (!bfs.empty()) {
        const uint16_t cur = bfs.front();
        bfs.pop();
        neighbors.clear();
        bool adj_root = false;
        get_neighbors(cur, neighbors, adj_root);
        for (uint16_t nb : neighbors) {
            if (remaining.count(nb) && reached.insert(nb).second) {
                bfs.push(nb);
            }
        }
    }

    return reached.size() == remaining.size();
}

bool atlas_should_block_socket_refund(bool is_jewel_socket, bool has_cluster_neighbor) noexcept {
    return is_jewel_socket && has_cluster_neighbor;
}

bool atlas_cluster_filter_matches_view(const void* cg_owner_psg, const void* view_psg) noexcept {
    return cg_owner_psg != nullptr && view_psg != nullptr && cg_owner_psg == view_psg;
}

#if defined(_WIN32)
namespace {

// Verified 3.29.3d (build 328228) RVAs (ImageBase 0x140000000).
constexpr uint64_t kRvaGraphSetGraph           = 0x009955c0;
constexpr uint64_t kRvaGraphAddClusterGraph    = 0x00996970;
constexpr uint64_t kRvaGraphRemoveClusterGraph = 0x00996cc0;
constexpr uint64_t kRvaAtlasCtor               = 0x01ef2b50;
constexpr uint64_t kRvaPsgForEachClusterGraph  = 0x01efe2b0;
constexpr uint64_t kRvaPsgFindNode             = 0x01efe330;
constexpr uint64_t kRvaPsgOnItemAdded          = 0x01f01440;
constexpr uint64_t kRvaPsgOnItemRemoved        = 0x01f014f0;
constexpr uint64_t kRvaClusterGraphBuild       = 0x01f16a00;
constexpr uint64_t kRvaAtlasIsAllocated        = 0x01ef4ab0;
constexpr uint64_t kRvaAtlasCanAllocate        = 0x01ef4840;
constexpr uint64_t kRvaAtlasCanRefund          = 0x01ef4b20;
constexpr uint64_t kRvaAtlasFindNode           = 0x01ef5410;
constexpr uint64_t kRvaAtlasSyncFromServer     = 0x01ef3040;
constexpr uint64_t kRvaAtlasGetGoldRespecCost  = 0x01ef5b10;
constexpr uint64_t kRvaAtlasAllocateInternal   = 0x01ef4de0;
constexpr uint64_t kRvaAtlasDeallocateInternal = 0x01ef3540;
constexpr uint64_t kRvaGetClusterNodeId        = 0x01f15060;
constexpr uint64_t kRvaGetGoldRespecConfig     = 0x024840d0;
constexpr uint64_t kRvaVtableAtlas             = 0x035c1670;
constexpr uint64_t kRvaVtablePsg               = 0x035c1b30;

// Verified 3.29.3d std::function _Impl vtable RVAs for all 4 PSG_ForEachClusterGraph callers:
// - PassiveShellPC (2 callers): shell at [impl+0x08], renderer at [shell+0x4c8], in_game_state at [shell+0x498]
// - PassiveShellConsole (2 callers): shell at [impl+0x08], renderer at [shell+0x458], in_game_state at [shell+0x298]
constexpr uint64_t kRvaVtForEachPcRemove       = 0x0318eec0;
constexpr uint64_t kRvaVtForEachPcAdd          = 0x0318e638;
constexpr uint64_t kRvaVtForEachConsoleRemove  = 0x03182848;
constexpr uint64_t kRvaVtForEachConsoleAdd     = 0x0317f608;

// Struct field offsets verified in stock PathOfExileSteam.exe 3.29.3d.
constexpr size_t kShellPcRendererOffset        = 0x4c8;
constexpr size_t kShellPcInGameStateOffset     = 0x498;
constexpr size_t kShellConsoleRendererOffset   = 0x458;
constexpr size_t kShellConsoleInGameStateOff   = 0x298;
constexpr size_t kInGameStateMainPsgOffset     = 0xc2e0;
constexpr size_t kGraphRendererGraphOffset     = 0x728; // Graph_SetGraph stores active graph* here
constexpr size_t kGraphRendererZoomOffset      = 0x168;
constexpr size_t kGraphRendererRefreshSlot     = 0x58;
constexpr size_t kPsgInventoryObserverOffset   = 0x18;
constexpr size_t kInventoryTypeOffset          = 0x144;
constexpr size_t kAtlasStartRowOffset          = 0x458;
constexpr uint64_t kRvaNotifyUnspentPoints     = 0x01f1a9c0;
constexpr size_t kClusterGraphSlotOffset       = 0x58;
constexpr size_t kGraphPsgOffset               = 0x160;
constexpr size_t kPsgClusterGraphsHeadOffset   = 0x2a0;
constexpr size_t kAtlasAllocatedBeginOffset    = 0x178;
constexpr size_t kAtlasAllocatedEndOffset      = 0x180;
constexpr size_t kAtlasBonusPointsOffset       = 0x46c;
constexpr size_t kAtlasTotalPointsOffset       = 0x470;
constexpr size_t kClusterGraphOwnerOffset      = 0x68;
constexpr size_t kClusterGraphFailedOffset     = 0x79;
constexpr size_t kGraphNodeRowRefOffset        = 0x08;
constexpr size_t kGraphNodeInBeginOffset       = 0x40;
constexpr size_t kGraphNodeInEndOffset         = 0x48;
constexpr size_t kGraphNodeOutBeginOffset      = 0x58;
constexpr size_t kGraphNodeOutEndOffset        = 0x60;
constexpr size_t kGraphNodeClusterIndexOffset  = 0x90;
constexpr size_t kPassiveRowGraphIdOffset      = 0x30;
constexpr size_t kPassiveRowIsJewelSocketOff   = 0x65;
constexpr size_t kPassiveRowRespecMultOffset   = 0xb2;
constexpr size_t kPassiveRowHasRespecMultOff   = 0xb6;
constexpr size_t kPassiveRowSkillTypeOffset    = 0xb8;
constexpr size_t kGoldRespecUnitCostOffset     = 0x74;
constexpr int32_t kPassiveSkillTypeAtlas       = 1;
constexpr size_t kMaxAllocatedNodes            = 4096;

struct NodeRef {
    const uint8_t* row;       // +0x00 PassiveSkills.dat row*
    void*          dat_ref;   // +0x08 dat file ref
    uint16_t       graph_id;  // +0x10 uint16_t node/cluster ID
    uint8_t        is_cluster;// +0x12 bool isCluster
    uint8_t        pad[5];
};

// MSVC x64 std::vector<uint16_t> ABI layout (passed by const ref to Atlas_SyncFromServer).
struct MsvcU16VectorView {
    const uint16_t* first;
    const uint16_t* last;
    const uint16_t* end;
};

using GraphSetGraphFn           = void(__fastcall*)(void* renderer, void* graph);
using GraphAddClusterGraphFn    = void(__fastcall*)(void* renderer, void* graph, void* cg, uint8_t animate);
using GraphRemoveClusterGraphFn = void(__fastcall*)(void* renderer, void* graph, void* cg);
using GraphRefreshLayoutFn      = void(__fastcall*)(void* renderer, float zoom, uint8_t force, uint8_t flag);
using AtlasCtorFn               = void*(__fastcall*)(void* self, void* a2, void* a3, void* a4);
using PsgIsAllocatedFn          = uint8_t(__fastcall*)(void* psg, const NodeRef* ref);
using PsgForEachClusterGraphFn  = void(__fastcall*)(void* psg, void* std_fn);
using PsgFindNodeFn             = void*(__fastcall*)(void* psg, uint16_t id, uint8_t is_cluster, const NodeRef* ref);
using PsgOnItemEventFn          = void(__fastcall*)(void* observer, void* inv, void* item, const uint32_t* slot);
using ClusterGraphBuildFn       = uint8_t(__fastcall*)(void* cg);
using AtlasIsAllocatedFn        = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref);
using AtlasCanAllocateFn        = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref, uint8_t ignore_alloc);
using AtlasCanRefundFn          = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref);
using AtlasFindNodeFn           = void*(__fastcall*)(void* atlas, uint16_t id, uint8_t is_cluster, const NodeRef* ref);
using AtlasSyncFromServerFn     = void(__fastcall*)(void* atlas, const void* nodes_vec, uint32_t respec, uint32_t total);
using AtlasGetGoldRespecCostFn  = uint32_t(__fastcall*)(void* atlas);
using AtlasAllocateInternalFn   = void(__fastcall*)(void* atlas, void* unused_rdx, const NodeRef* ref);
using AtlasDeallocateInternalFn = void(__fastcall*)(void* atlas, const NodeRef* ref);
using GetClusterNodeIdFn        = int32_t(__fastcall*)(void* graph_node);
using GetGoldRespecConfigFn     = const uint8_t*(__fastcall*)();

HookOriginal<GraphSetGraphFn>          g_orig_graph_set_graph;
HookOriginal<AtlasCtorFn>              g_orig_atlas_ctor;
HookOriginal<PsgForEachClusterGraphFn> g_orig_for_each_cg;
HookOriginal<PsgOnItemEventFn>         g_orig_psg_item_added;
HookOriginal<PsgOnItemEventFn>         g_orig_psg_item_removed;
HookOriginal<ClusterGraphBuildFn>      g_orig_cg_build;
HookOriginal<AtlasCanAllocateFn>       g_orig_atlas_can_alloc;
HookOriginal<AtlasCanRefundFn>         g_orig_atlas_can_refund;
HookOriginal<AtlasFindNodeFn>          g_orig_atlas_find_node;
HookOriginal<AtlasSyncFromServerFn>    g_orig_atlas_sync;
HookOriginal<AtlasGetGoldRespecCostFn> g_orig_atlas_gold_respec;

std::atomic<GraphAddClusterGraphFn>    g_fn_graph_add_cg{nullptr};
std::atomic<GraphRemoveClusterGraphFn> g_fn_graph_remove_cg{nullptr};
std::atomic<PsgFindNodeFn>             g_fn_psg_find_node{nullptr};
std::atomic<AtlasIsAllocatedFn>        g_fn_atlas_is_alloc{nullptr};
std::atomic<AtlasAllocateInternalFn>   g_fn_atlas_alloc_internal{nullptr};
std::atomic<AtlasDeallocateInternalFn> g_fn_atlas_dealloc_internal{nullptr};
std::atomic<GetClusterNodeIdFn>        g_fn_get_cluster_node_id{nullptr};
std::atomic<GetGoldRespecConfigFn>     g_fn_get_gold_respec_config{nullptr};
std::atomic<uint64_t>                  g_vtable_atlas{0};
std::atomic<uint64_t>                  g_vtable_psg{0};
std::atomic<uint64_t>                  g_vt_pc_rem{0};
std::atomic<uint64_t>                  g_vt_pc_add{0};
std::atomic<uint64_t>                  g_vt_console_rem{0};
std::atomic<uint64_t>                  g_vt_console_add{0};
std::atomic<void*>                     g_main_psg{nullptr};
std::atomic<NotifyUnspentPointsFn>     g_notify_unspent_points{nullptr};
std::atomic<void*>                     g_active_atlas{nullptr};
std::atomic<void*>                     g_atlas_renderer{nullptr};
std::atomic<void*>                     g_atlas_attached_renderer{nullptr};
std::atomic<void*>                     g_atlas_attached_graph{nullptr};
std::atomic<void*>                     g_last_built_atlas_cg{nullptr};

struct PendingAtlasClusterAlloc {
    void*    atlas;
    uint16_t id;
};
std::mutex                            g_pending_mutex;
std::vector<PendingAtlasClusterAlloc> g_pending_cluster_allocs;

std::mutex                    g_install_mutex;
std::vector<nm_hook_handle_t> g_atlas_handles;
std::atomic<bool>             g_installed{false};
std::atomic<bool>             g_installing{false};
std::atomic<int>              g_active_calls{0};

struct ActiveCallGuard {
    ActiveCallGuard() noexcept { g_active_calls.fetch_add(1, std::memory_order_acq_rel); }
    ~ActiveCallGuard() noexcept { g_active_calls.fetch_sub(1, std::memory_order_release); }
};

// Count the whole detour outside the VEH frame, including fault recovery.
template <auto Fn>
struct GuardedDetour;

template <typename Result, typename... Args, Result(__fastcall* Fn)(Args...)>
struct GuardedDetour<Fn> {
    static Result __fastcall call(Args... args) {
        ActiveCallGuard guard;
        if constexpr (std::is_void_v<Result>) {
            guarded_access([&] { Fn(args...); });
        } else {
            Result result{};
            guarded_access([&] { result = Fn(args...); });
            return result;
        }
    }
};

bool ptr_readable(const void* ptr, size_t bytes) noexcept {
    return ptr_readable_cached(ptr, bytes);
}

bool read_cluster_node_id_checked(void* graph_node, uint16_t& out_id) noexcept {
    auto fn = g_fn_get_cluster_node_id.load(std::memory_order_acquire);
    if (!fn || !graph_node) {
        return false;
    }
    const int32_t raw = fn(graph_node);
    if (raw < 0 || raw > 0xFFFF) {
        return false;
    }
    out_id = static_cast<uint16_t>(raw);
    return true;
}

bool read_atlas_allocated_range(
    const void*      atlas,
    const uint16_t*& out_begin,
    const uint16_t*& out_end) noexcept {
    out_begin = nullptr;
    out_end   = nullptr;
    if (!atlas || !ptr_readable(atlas, kAtlasAllocatedEndOffset + sizeof(void*))) {
        return false;
    }
    const auto*     ab = static_cast<const uint8_t*>(atlas);
    const uint16_t* b  = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedBeginOffset);
    const uint16_t* e  = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedEndOffset);
    if (!b || !e || e < b) {
        return false;
    }
    const size_t cnt = static_cast<size_t>(e - b);
    if (cnt > kMaxAllocatedNodes) {
        return false;
    }
    if (cnt > 0 && !ptr_readable(b, cnt * sizeof(uint16_t))) {
        return false;
    }
    out_begin = b;
    out_end   = e;
    return true;
}

void* get_main_psg() noexcept {
    void* psg = g_main_psg.load(std::memory_order_acquire);
    if (!ptr_readable(psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    const uint64_t expected_vt = g_vtable_psg.load(std::memory_order_relaxed);
    if (expected_vt != 0 && *reinterpret_cast<const uint64_t*>(psg) != expected_vt) {
        return nullptr;
    }
    return psg;
}

void* get_active_atlas_graph() noexcept {
    void* atlas = g_active_atlas.load(std::memory_order_acquire);
    if (!ptr_readable(atlas, kAtlasTotalPointsOffset + sizeof(int32_t))) {
        return nullptr;
    }
    const uint64_t expected_vt = g_vtable_atlas.load(std::memory_order_relaxed);
    if (expected_vt != 0 && *reinterpret_cast<const uint64_t*>(atlas) != expected_vt) {
        return nullptr;
    }
    return atlas;
}

// Returns g_atlas_renderer only if it is readable and still bound to `expected_atlas` (or any live Atlas graph if null).
void* get_validated_atlas_renderer(void* expected_atlas) noexcept {
    void* renderer = g_atlas_renderer.load(std::memory_order_acquire);
    if (!renderer || !ptr_readable(renderer, kGraphRendererGraphOffset + sizeof(void*))) {
        return nullptr;
    }
    void* bound_graph = *reinterpret_cast<void* const*>(
        static_cast<const uint8_t*>(renderer) + kGraphRendererGraphOffset);
    if (!bound_graph || !ptr_readable(bound_graph, sizeof(uint64_t))) {
        return nullptr;
    }
    if (expected_atlas && bound_graph != expected_atlas) {
        return nullptr;
    }
    const uint64_t expected_vt = g_vtable_atlas.load(std::memory_order_relaxed);
    if (expected_vt != 0 && *reinterpret_cast<const uint64_t*>(bound_graph) != expected_vt) {
        return nullptr;
    }
    return renderer;
}

// Calls stock Atlas_FindNode for a static (non-cluster) node ID, passing a non-null zeroed NodeRef
// because 0x141ef5410 dereferences r9 (ref->row).
void* find_static_atlas_node(void* atlas, uint16_t id) noexcept {
    auto orig_find = g_orig_atlas_find_node.load();
    if (!orig_find || !atlas) {
        return nullptr;
    }
    NodeRef dummy{};
    return orig_find(atlas, id, 0, &dummy);
}

bool read_graph_node_neighbor(void* graph_node, AtlasClusterNeighbor& out) noexcept {
    if (!ptr_readable(graph_node, kGraphNodeClusterIndexOffset + sizeof(int32_t))) {
        return false;
    }
    const auto*   node_bytes  = static_cast<const uint8_t*>(graph_node);
    const int32_t cluster_idx = *reinterpret_cast<const int32_t*>(node_bytes + kGraphNodeClusterIndexOffset);
    if (cluster_idx != -1) {
        uint16_t cid = 0;
        if (!read_cluster_node_id_checked(graph_node, cid)) {
            return false;
        }
        out.id         = cid;
        out.is_cluster = true;
        return true;
    }
    const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(node_bytes + kGraphNodeRowRefOffset);
    if (!ptr_readable(row, kPassiveRowGraphIdOffset + sizeof(uint16_t))) {
        return false;
    }
    out.id         = *reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset);
    out.is_cluster = false;
    return true;
}

void collect_graph_node_neighbors(void* graph_node, std::vector<AtlasClusterNeighbor>& out) {
    if (!ptr_readable(graph_node, kGraphNodeOutEndOffset + sizeof(void*))) {
        return;
    }
    const auto* bytes = static_cast<const uint8_t*>(graph_node);

    // Incoming edges: vector<Edge*> at +0x40..+0x48, source node at *(void**)edge.
    const auto* in_begin = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeInBeginOffset);
    const auto* in_end   = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeInEndOffset);
    if (in_begin && in_end && in_begin <= in_end && static_cast<size_t>(in_end - in_begin) <= 64 &&
        ptr_readable(in_begin, static_cast<size_t>(in_end - in_begin) * sizeof(void*))) {
        for (auto* it = in_begin; it != in_end; ++it) {
            void* edge = *it;
            if (!ptr_readable(edge, sizeof(void*))) {
                continue;
            }
            void* nb = *reinterpret_cast<void**>(edge);
            AtlasClusterNeighbor item{};
            if (read_graph_node_neighbor(nb, item)) {
                out.push_back(item);
            }
        }
    }

    // Outgoing edges: vector<Edge*> at +0x58..+0x60, dest node at *(void**)(edge + 8).
    const auto* out_begin = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeOutBeginOffset);
    const auto* out_end   = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeOutEndOffset);
    if (out_begin && out_end && out_begin <= out_end && static_cast<size_t>(out_end - out_begin) <= 64 &&
        ptr_readable(out_begin, static_cast<size_t>(out_end - out_begin) * sizeof(void*))) {
        for (auto* it = out_begin; it != out_end; ++it) {
            void* edge = *it;
            if (!ptr_readable(edge, 2 * sizeof(void*))) {
                continue;
            }
            void* nb = *reinterpret_cast<void**>(static_cast<uint8_t*>(edge) + 8);
            AtlasClusterNeighbor item{};
            if (read_graph_node_neighbor(nb, item)) {
                out.push_back(item);
            }
        }
    }
}

void collect_static_node_neighbors_and_root(
    const uint8_t*         start_row,
    void*                  graph_node,
    std::vector<uint16_t>& out_neighbors,
    bool&                  out_adjacent_to_root) {
    out_adjacent_to_root = false;
    if (!ptr_readable(graph_node, kGraphNodeOutEndOffset + sizeof(void*))) {
        return;
    }
    const auto* bytes = static_cast<const uint8_t*>(graph_node);

    auto inspect_nb = [&](void* nb) {
        if (!ptr_readable(nb, kGraphNodeClusterIndexOffset + sizeof(int32_t))) {
            return;
        }
        const auto*   nb_bytes    = static_cast<const uint8_t*>(nb);
        const int32_t cluster_idx = *reinterpret_cast<const int32_t*>(nb_bytes + kGraphNodeClusterIndexOffset);
        if (cluster_idx != -1) {
            return; // Ignore cluster edges for static connectivity.
        }
        const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(nb_bytes + kGraphNodeRowRefOffset);
        if (row && row != start_row && !ptr_readable(row, 0x55)) return;
        const auto edge = atlas_static_edge(row, start_row);
        if (edge == AtlasStaticEdge::Root) {
            out_adjacent_to_root = true;
        } else if (edge == AtlasStaticEdge::Neighbor) {
            out_neighbors.push_back(*reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset));
        }
    };

    const auto* in_begin = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeInBeginOffset);
    const auto* in_end   = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeInEndOffset);
    if (in_begin && in_end && in_begin <= in_end && static_cast<size_t>(in_end - in_begin) <= 64 &&
        ptr_readable(in_begin, static_cast<size_t>(in_end - in_begin) * sizeof(void*))) {
        for (auto* it = in_begin; it != in_end; ++it) {
            void* edge = *it;
            if (ptr_readable(edge, sizeof(void*))) {
                inspect_nb(*reinterpret_cast<void**>(edge));
            }
        }
    }

    const auto* out_begin = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeOutBeginOffset);
    const auto* out_end   = *reinterpret_cast<void* const* const*>(bytes + kGraphNodeOutEndOffset);
    if (out_begin && out_end && out_begin <= out_end && static_cast<size_t>(out_end - out_begin) <= 64 &&
        ptr_readable(out_begin, static_cast<size_t>(out_end - out_begin) * sizeof(void*))) {
        for (auto* it = out_begin; it != out_end; ++it) {
            void* edge = *it;
            if (ptr_readable(edge, 2 * sizeof(void*))) {
                inspect_nb(*reinterpret_cast<void**>(static_cast<uint8_t*>(edge) + 8));
            }
        }
    }
}

void refresh_graph_renderer_layout(void* renderer) {
    if (!ptr_readable(renderer, kGraphRendererZoomOffset + sizeof(float))) {
        return;
    }
    void** vtable = *reinterpret_cast<void***>(renderer);
    if (!ptr_readable(vtable, kGraphRendererRefreshSlot + sizeof(void*))) {
        return;
    }
    auto fn = reinterpret_cast<GraphRefreshLayoutFn>(vtable[kGraphRendererRefreshSlot / sizeof(void*)]);
    if (!fn) {
        return;
    }
    const float zoom = *reinterpret_cast<const float*>(static_cast<const uint8_t*>(renderer) + kGraphRendererZoomOffset);
    fn(renderer, zoom, 1, 0);
}

void attach_existing_atlas_clusters_to_renderer(void* renderer, void* atlas) {
    void* main_psg = get_main_psg();
    auto  add_fn   = g_fn_graph_add_cg.load(std::memory_order_acquire);
    if (!renderer || !atlas || !main_psg || !add_fn) {
        return;
    }
    if (!ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
        return;
    }
    void* atlas_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(atlas) + kGraphPsgOffset);
    void** head     = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!atlas_psg || !ptr_readable(head, sizeof(void*))) {
        return;
    }
    int    attached = 0;
    void** node     = reinterpret_cast<void**>(*head);
    size_t guard    = 0;
    while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
            void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
            if (ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                if (atlas_cluster_filter_matches_view(owner_psg, atlas_psg)) {
                    add_fn(renderer, atlas, cg, 0);
                    ++attached;
                }
            }
        }
        node = reinterpret_cast<void**>(*node);
    }
    if (attached > 0) {
        refresh_graph_renderer_layout(renderer);
    }
}

void* __fastcall detour_atlas_ctor(void* self, void* a2, void* a3, void* a4) {
    auto orig = g_orig_atlas_ctor.load();
    void* ret = orig ? orig(self, a2, a3, a4) : self;
    if (self) {
        // Do NOT blindly clobber g_active_atlas or wipe g_atlas_renderer here:
        // Clone() and secondary Atlas presets invoke Atlas_Ctor for temporary/inactive instances.
        // Only seed g_active_atlas if we do not currently have a valid live Atlas instance;
        // Graph_SetGraph is authoritative for the displayed Atlas tree.
        if (get_active_atlas_graph() == nullptr) {
            g_active_atlas.store(self, std::memory_order_release);
            logger_logf("INFO", "[ATLAS-CLUSTER] Seeded AtlasPassiveSkillGraph=%p", self);
        }
    }
    return ret;
}

void __fastcall detour_graph_set_graph(void* renderer, void* graph) {
    auto orig = g_orig_graph_set_graph.load();
    if (orig) {
        orig(renderer, graph);
    }
    if (!renderer) {
        return;
    }
    if (!graph) {
        void* expected = renderer;
        if (g_atlas_renderer.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel)) {
            g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
            g_atlas_attached_graph.store(nullptr, std::memory_order_release);
        }
        return;
    }
    if (ptr_readable(graph, sizeof(uint64_t))) {
        const uint64_t vt = *reinterpret_cast<const uint64_t*>(graph);
        if (vt == g_vtable_atlas.load(std::memory_order_relaxed)) {
            void* prev_atlas    = g_active_atlas.exchange(graph, std::memory_order_acq_rel);
            void* prev_renderer = g_atlas_renderer.exchange(renderer, std::memory_order_acq_rel);
            if (prev_atlas != graph || prev_renderer != renderer) {
                logger_logf("INFO", "[ATLAS-CLUSTER] SetGraph Atlas renderer=%p atlas=%p", renderer, graph);
            }
            // Re-attach on EITHER renderer change OR preset/graph change (switching Atlas presets reuses renderer).
            const bool need_attach =
                g_atlas_attached_renderer.load(std::memory_order_acquire) != renderer ||
                g_atlas_attached_graph.load(std::memory_order_acquire) != graph;
            static thread_local bool attaching = false;
            if (need_attach && !attaching) {
                attaching = true;
                const bool attached = guarded_access([&] { attach_existing_atlas_clusters_to_renderer(renderer, graph); });
                attaching = false;
                if (attached) {
                    g_atlas_attached_renderer.store(renderer, std::memory_order_release);
                    g_atlas_attached_graph.store(graph, std::memory_order_release);
                }
            }
        } else if (vt == g_vtable_psg.load(std::memory_order_relaxed)) {
            g_main_psg.store(graph, std::memory_order_release);
            void* expected = renderer;
            if (g_atlas_renderer.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel)) {
                g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
                g_atlas_attached_graph.store(nullptr, std::memory_order_release);
            }
        } else {
            // Renderer switched to another graph type (e.g. Chayula/league graph); release Atlas renderer binding.
            void* expected = renderer;
            if (g_atlas_renderer.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel)) {
                g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
                g_atlas_attached_graph.store(nullptr, std::memory_order_release);
            }
        }
    }
}

void __fastcall detour_psg_on_item_added(void* observer, void* inv, void* item, const uint32_t* slot) {
    if (observer) {
        g_main_psg.store(static_cast<uint8_t*>(observer) - kPsgInventoryObserverOffset, std::memory_order_release);
    }
    g_last_built_atlas_cg.store(nullptr, std::memory_order_release);
    auto orig = g_orig_psg_item_added.load();
    if (orig) {
        orig(observer, inv, item, slot);
    }
    void* cg = g_last_built_atlas_cg.exchange(nullptr, std::memory_order_acq_rel);
    if (!cg) {
        return;
    }
    void* atlas    = get_active_atlas_graph();
    void* renderer = get_validated_atlas_renderer(atlas);
    auto  add_fn   = g_fn_graph_add_cg.load(std::memory_order_acquire);
    if (renderer && atlas && add_fn) {
        logger_logf("INFO", "[ATLAS-CLUSTER] Live AddClusterGraph renderer=%p atlas=%p cg=%p",
                    renderer, atlas, cg);
        add_fn(renderer, atlas, cg, 0);
        refresh_graph_renderer_layout(renderer);
    }
}

void detach_atlas_cluster(void* inv, const uint32_t* slot) {
    const bool is_passive_jewels_inv =
        inv && ptr_readable(inv, kInventoryTypeOffset + sizeof(uint32_t)) &&
        *reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(inv) + kInventoryTypeOffset) ==
            kInventoryTypePassiveJewels;
    if (is_passive_jewels_inv) {
        void* atlas    = get_active_atlas_graph();
        void* renderer = get_validated_atlas_renderer(atlas);
        void* main_psg = get_main_psg();
        auto  rem_fn   = g_fn_graph_remove_cg.load(std::memory_order_acquire);
        if (renderer && atlas && main_psg && rem_fn && slot && ptr_readable(slot, sizeof(uint32_t)) &&
            ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
            void*          atlas_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(atlas) + kGraphPsgOffset);
            const uint32_t slot_val  = *slot;
            void**         head      = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
            if (atlas_psg && ptr_readable(head, sizeof(void*))) {
                void** node  = reinterpret_cast<void**>(*head);
                size_t guard = 0;
                while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
                    void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
                    if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
                        const uint32_t cg_slot = *reinterpret_cast<const uint32_t*>(
                            static_cast<const uint8_t*>(cg) + kClusterGraphSlotOffset);
                        void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
                        if (cg_slot == slot_val && ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                            void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                            if (atlas_cluster_filter_matches_view(owner_psg, atlas_psg)) {
                                logger_logf("INFO", "[ATLAS-CLUSTER] Live RemoveClusterGraph renderer=%p atlas=%p cg=%p slot=%u",
                                            renderer, atlas, cg, slot_val);
                                rem_fn(renderer, atlas, cg);
                                refresh_graph_renderer_layout(renderer);
                                break;
                            }
                        }
                    }
                    node = reinterpret_cast<void**>(*node);
                }
            }
        }
    }
}

void __fastcall detour_psg_on_item_removed(void* observer, void* inv, void* item, const uint32_t* slot) {
    ActiveCallGuard guard;
    if (observer) {
        g_main_psg.store(static_cast<uint8_t*>(observer) - kPsgInventoryObserverOffset, std::memory_order_release);
    }
    guarded_access([&] { detach_atlas_cluster(inv, slot); });
    if (auto orig = g_orig_psg_item_removed.load()) {
        orig(observer, inv, item, slot);
    }
}

void notify_unspent_points(void* atlas) {
    atlas_notify_unspent_points(atlas, g_notify_unspent_points.load(std::memory_order_acquire));
}

void replay_pending_atlas_cluster_allocs(void* cg);

uint8_t __fastcall detour_cluster_graph_build(void* cg) {
    auto orig = g_orig_cg_build.load();
    if (!orig) {
        return 0;
    }
    const uint8_t ok = orig(cg);
    if (ok != 0) {
        return ok;
    }

    try {
        // If building against Main PSG failed (socket not found in Main .psg), retry with active AtlasPassiveSkillGraph.
        if (ptr_readable(cg, kClusterGraphFailedOffset + 1)) {
            auto*      cg_bytes      = static_cast<uint8_t*>(cg);
            void*      orig_owner    = *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset);
            void*      atlas         = get_active_atlas_graph();
            const bool is_main_owner =
                orig_owner && ptr_readable(orig_owner, sizeof(uint64_t)) &&
                *reinterpret_cast<const uint64_t*>(orig_owner) == g_vtable_psg.load(std::memory_order_relaxed);
            if (is_main_owner) {
                g_main_psg.store(orig_owner, std::memory_order_release);
            }
            if (atlas && is_main_owner && atlas != orig_owner) {
                *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset) = atlas;
                *(cg_bytes + kClusterGraphFailedOffset)                        = 0;
                const uint8_t atlas_ok                                         = orig(cg);
                if (atlas_ok != 0 && ptr_readable(cg_bytes, 0x50)) {
                    uint8_t* grp = *reinterpret_cast<uint8_t**>(cg_bytes + 0x48);
                    if (grp && ptr_readable(grp, 0x20)) {
                        float gx = *reinterpret_cast<const float*>(grp + 0);
                        float gy = *reinterpret_cast<const float*>(grp + 4);
                        // Offset the cluster ring out from under the Start Compass into clear space.
                        // The +/-10 window around the origin only matches the Start Compass group at
                        // (-0.4, 0.2), which is what the ring inherits when ProxySlot == Socket; Atlas
                        // jewel-socket groups are not at the origin, so other layouts are left untouched.
                        if (std::isfinite(gx) && std::isfinite(gy) &&
                            gx > -10.0f && gx < 10.0f && gy > -10.0f && gy < 10.0f) {
                            gx -= 1100.0f;
                            gy += 50.0f;
                            *reinterpret_cast<float*>(grp + 0) = gx;
                            *reinterpret_cast<float*>(grp + 4) = gy;
                        }
                    }
                    g_last_built_atlas_cg.store(cg, std::memory_order_release);
                    replay_pending_atlas_cluster_allocs(cg);
                    return atlas_ok;
                }
                // Restore original owner on failure so nothing is left pointing at Atlas.
                *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset) = orig_owner;
            }
        }
    } catch (...) {
        return 0;
    }
    return 0;
}

// Resolves the target PassiveSkillGraph* (.psg) for one of the 4 verified 3.29.3d callers of
// PSG_ForEachClusterGraph (2 PassiveShellPC lambdas + 2 PassiveShellConsole lambdas).
// Returns nullptr for any unknown/unrecognized caller so detour_psg_for_each_cluster_graph fails open to orig.
void* resolve_for_each_view_psg(void* impl) noexcept {
    if (!ptr_readable(impl, 0x10)) {
        return nullptr;
    }
    const uint64_t vt = *reinterpret_cast<const uint64_t*>(impl);
    size_t         renderer_off = 0;
    size_t         igs_off      = 0;
    if (vt == g_vt_pc_rem.load(std::memory_order_relaxed) ||
        vt == g_vt_pc_add.load(std::memory_order_relaxed)) {
        renderer_off = kShellPcRendererOffset;
        igs_off      = kShellPcInGameStateOffset;
    } else if (vt == g_vt_console_rem.load(std::memory_order_relaxed) ||
               vt == g_vt_console_add.load(std::memory_order_relaxed)) {
        renderer_off = kShellConsoleRendererOffset;
        igs_off      = kShellConsoleInGameStateOff;
    } else {
        return nullptr;
    }

    void* shell = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(impl) + 0x08);
    if (!shell) {
        return nullptr;
    }

    // Prefer the renderer's currently bound graph* ([renderer + 0x728]) -> psg* ([graph + 0x160]).
    if (ptr_readable(shell, renderer_off + sizeof(void*))) {
        void* renderer = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(shell) + renderer_off);
        if (renderer && ptr_readable(renderer, kGraphRendererGraphOffset + sizeof(void*))) {
            void* view_graph = *reinterpret_cast<void* const*>(
                static_cast<const uint8_t*>(renderer) + kGraphRendererGraphOffset);
            if (view_graph && ptr_readable(view_graph, kGraphPsgOffset + sizeof(void*))) {
                void* view_psg = *reinterpret_cast<void* const*>(
                    static_cast<const uint8_t*>(view_graph) + kGraphPsgOffset);
                if (view_psg) {
                    return view_psg;
                }
            }
        }
    }

    // Fallback: [shell + igs_off] -> InGameState* -> [+0xc2e0] -> main_psg* -> [+0x160] -> .psg*
    if (ptr_readable(shell, igs_off + sizeof(void*))) {
        void* igs = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(shell) + igs_off);
        if (igs && ptr_readable(igs, kInGameStateMainPsgOffset + sizeof(void*))) {
            void* main_psg = *reinterpret_cast<void* const*>(
                static_cast<const uint8_t*>(igs) + kInGameStateMainPsgOffset);
            if (main_psg && ptr_readable(main_psg, kGraphPsgOffset + sizeof(void*))) {
                return *reinterpret_cast<void* const*>(
                    static_cast<const uint8_t*>(main_psg) + kGraphPsgOffset);
            }
        }
    }
    return nullptr;
}

void __fastcall detour_psg_for_each_cluster_graph(void* psg, void* std_fn) {
    auto orig = g_orig_for_each_cg.load();
    if (!ptr_readable(psg, kPsgClusterGraphsHeadOffset + sizeof(void*)) ||
        !ptr_readable(std_fn, 0x40)) {
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    // MSVC std::function layout: [fn + 0x38] is _Impl*.
    void* impl     = *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38);
    void* view_psg = resolve_for_each_view_psg(impl);
    if (!view_psg) {
        // Fail open to stock ForEachClusterGraph for unrecognized callers or unreadable layouts.
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    using InvokeFn  = void(__fastcall*)(void* impl_ptr, void* cg_ptr_slot);
    using DestroyFn = void(__fastcall*)(void* impl_ptr, uint8_t deallocate);

    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(psg) + kPsgClusterGraphsHeadOffset);
    if (ptr_readable(head, sizeof(void*))) {
        void** node  = reinterpret_cast<void**>(*head);
        size_t guard = 0;
        while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
            void** cg_slot = reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
            void*  cg      = *cg_slot;
            bool   matches = false;
            if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
                void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
                if (ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                    void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                    matches         = atlas_cluster_filter_matches_view(owner_psg, view_psg);
                }
            }
            if (matches) {
                void* cur_impl = *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38);
                if (ptr_readable(cur_impl, sizeof(void*))) {
                    void** vt = *reinterpret_cast<void***>(cur_impl);
                    if (ptr_readable(vt, 0x18)) {
                        auto invoke = reinterpret_cast<InvokeFn>(vt[2]); // +0x10
                        invoke(cur_impl, cg_slot);
                    }
                }
            }
            node = reinterpret_cast<void**>(*node);
        }
    }

    // Match stock ForEachClusterGraph: destroy the std::function argument before returning.
    void* cur_impl = *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38);
    if (cur_impl && ptr_readable(cur_impl, sizeof(void*))) {
        void** vt = *reinterpret_cast<void***>(cur_impl);
        if (ptr_readable(vt, 0x28)) {
            auto destroy = reinterpret_cast<DestroyFn>(vt[4]); // +0x20
            destroy(cur_impl, cur_impl != std_fn ? 1 : 0);
        }
        *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38) = nullptr;
    }
}

void* find_cluster_node_in_psg_graphs(void* main_psg, uint16_t id) noexcept {
    if (!main_psg || !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return nullptr;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cg && ptr_readable(cg, 0x28)) {
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
            if (nb && ne && ne >= nb) {
                const size_t n = static_cast<size_t>(ne - nb) / 0x18;
                for (size_t i = 0; i < n && i < 64; ++i) {
                    if (!ptr_readable(nb + i * 0x18, 0x18)) {
                        break;
                    }
                    void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
                    uint16_t cid = 0;
                    if (ni && ptr_readable(ni, 0x94) &&
                        *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset) != nullptr &&
                        read_cluster_node_id_checked(ni, cid) && cid == id) {
                        return ni;
                    }
                }
            }
        }
        node = reinterpret_cast<void**>(*node);
    }
    return nullptr;
}

void* __fastcall detour_atlas_find_node(void* atlas, uint16_t id, uint8_t is_cluster, const NodeRef* ref) {
    if (is_cluster != 0) {
        void* main_psg = get_main_psg();
        auto  fn       = g_fn_psg_find_node.load(std::memory_order_acquire);
        if (main_psg && fn) {
            void* found = fn(main_psg, id, is_cluster, ref);
            if (found) {
                return found;
            }
        }
        return find_cluster_node_in_psg_graphs(main_psg, id);
    }
    auto orig = g_orig_atlas_find_node.load();
    return orig ? orig(atlas, id, is_cluster, ref) : nullptr;
}

uint8_t __fastcall detour_atlas_can_allocate(void* atlas, const NodeRef* ref, uint8_t ignore_alloc) {
    auto orig = g_orig_atlas_can_alloc.load();
    if (!orig) {
        return 0;
    }
    const uint8_t stock = orig(atlas, ref, ignore_alloc);
    if (stock != 0) {
        return stock;
    }

    if (!ref || !ptr_readable(ref, sizeof(NodeRef)) || ref->is_cluster == 0 || !ref->row) {
        return 0;
    }
    if (!ptr_readable(atlas, kAtlasTotalPointsOffset + sizeof(int32_t))) {
        return 0;
    }

    const uint16_t* alloc_begin = nullptr;
    const uint16_t* alloc_end   = nullptr;
    if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) {
        return 0;
    }

    const auto*   atlas_bytes = static_cast<const uint8_t*>(atlas);
    const int32_t alloc_count = static_cast<int32_t>(alloc_end - alloc_begin);
    const int32_t total_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasTotalPointsOffset);
    const int32_t bonus_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasBonusPointsOffset);
    const int32_t unspent     = (total_pts - alloc_count) + bonus_pts;

    if (unspent <= 0) {
        return 0;
    }
    if (!ignore_alloc && atlas_allocated_contains(alloc_begin, alloc_end, ref->graph_id)) {
        return 0;
    }

    void* node = detour_atlas_find_node(atlas, ref->graph_id, 1, ref);
    if (!node) {
        return 0;
    }

    try {
        std::vector<AtlasClusterNeighbor> neighbors;
        collect_graph_node_neighbors(node, neighbors);
        std::vector<uint16_t> nb_ids;
        nb_ids.reserve(neighbors.size());
        for (const auto& nb : neighbors) {
            nb_ids.push_back(nb.id);
        }

        const bool ok = atlas_can_allocate_cluster_node(
            alloc_begin, alloc_end, unspent, ref->graph_id, nb_ids.data(), nb_ids.size(), ignore_alloc != 0);
        return ok ? 1 : 0;
    } catch (...) {
        return 0;
    }
}

bool build_cluster_node_ref(void* cluster_node, uint16_t id, NodeRef& out) noexcept {
    if (!cluster_node || !ptr_readable(cluster_node, kGraphNodeRowRefOffset + 2 * sizeof(void*))) {
        return false;
    }
    const auto* nb      = static_cast<const uint8_t*>(cluster_node);
    const auto* row     = *reinterpret_cast<const uint8_t* const*>(nb + kGraphNodeRowRefOffset);
    void*       dat_ref = *reinterpret_cast<void* const*>(nb + kGraphNodeRowRefOffset + sizeof(void*));
    if (!row) {
        return false;
    }
    out            = {};
    out.row        = row;
    out.dat_ref    = dat_ref;
    out.graph_id   = id;
    out.is_cluster = 1;
    return true;
}

void replay_pending_atlas_cluster_allocs(void* cg) {
    if (!cg || !ptr_readable(cg, 0x28)) {
        return;
    }
    std::vector<PendingAtlasClusterAlloc> pending;
    {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        if (g_pending_cluster_allocs.empty()) {
            return;
        }
        pending.swap(g_pending_cluster_allocs);
    }
    auto alloc_fn = g_fn_atlas_alloc_internal.load(std::memory_order_acquire);
    if (!alloc_fn) {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        for (const auto& p : pending) {
            if (g_pending_cluster_allocs.size() < 256) {
                g_pending_cluster_allocs.push_back(p);
            }
        }
        return;
    }
    const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
    const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
    if (!nb || !ne || ne <= nb) {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        for (const auto& p : pending) {
            if (g_pending_cluster_allocs.size() < 256) {
                g_pending_cluster_allocs.push_back(p);
            }
        }
        return;
    }
    const size_t                          n = static_cast<size_t>(ne - nb) / 0x18;
    std::vector<PendingAtlasClusterAlloc> remaining;
    std::vector<void*>                    dirty_atlases;
    for (const auto& entry : pending) {
        void* found = nullptr;
        for (size_t i = 0; i < n && i < 64; ++i) {
            if (!ptr_readable(nb + i * 0x18, 0x18)) {
                break;
            }
            void*    ni  = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
            uint16_t cid = 0;
            if (ni && ptr_readable(ni, 0x94) &&
                *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset) != nullptr &&
                read_cluster_node_id_checked(ni, cid) && cid == entry.id) {
                found = ni;
                break;
            }
        }
        const uint16_t* b = nullptr;
        const uint16_t* e = nullptr;
        if (found && read_atlas_allocated_range(entry.atlas, b, e)) {
            if (!atlas_allocated_contains(b, e, entry.id)) {
                NodeRef ref{};
                if (build_cluster_node_ref(found, entry.id, ref)) {
                    alloc_fn(entry.atlas, nullptr, &ref);
                    if (std::find(dirty_atlases.begin(), dirty_atlases.end(), entry.atlas) == dirty_atlases.end()) {
                        dirty_atlases.push_back(entry.atlas);
                    }
                    logger_logf("DEBUG", "[ATLAS-CLUSTER] Replayed pending cluster alloc atlas=%p gid=%u",
                                entry.atlas, static_cast<unsigned>(entry.id));
                }
            }
        } else {
            remaining.push_back(entry);
        }
    }
    if (!remaining.empty()) {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        for (const auto& p : remaining) {
            if (g_pending_cluster_allocs.size() < 256) {
                g_pending_cluster_allocs.push_back(p);
            }
        }
    }
    for (void* atlas : dirty_atlases) notify_unspent_points(atlas);
    if (!dirty_atlases.empty()) {
        if (void* renderer = get_validated_atlas_renderer(dirty_atlases.front())) {
            refresh_graph_renderer_layout(renderer);
        }
    }
}

void __fastcall detour_atlas_sync_from_server(void* atlas, const void* nodes_vec, uint32_t respec, uint32_t total) {
    auto orig = g_orig_atlas_sync.load();
    if (!orig) {
        return;
    }
    if (!atlas || !nodes_vec ||
        !ptr_readable(atlas, kAtlasAllocatedEndOffset + sizeof(void*)) ||
        !ptr_readable(nodes_vec, 2 * sizeof(void*))) {
        orig(atlas, nodes_vec, respec, total);
        return;
    }

    const uint16_t* srv_begin = *reinterpret_cast<const uint16_t* const*>(nodes_vec);
    const uint16_t* srv_end   = *reinterpret_cast<const uint16_t* const*>(static_cast<const uint8_t*>(nodes_vec) + sizeof(void*));
    if ((srv_begin == nullptr) != (srv_end == nullptr) || srv_end < srv_begin) {
        orig(atlas, nodes_vec, respec, total);
        return;
    }
    const size_t srv_cnt = srv_begin ? static_cast<size_t>(srv_end - srv_begin) : 0;
    if (srv_cnt > kMaxAllocatedNodes || (srv_cnt > 0 && !ptr_readable(srv_begin, srv_cnt * sizeof(uint16_t)))) {
        orig(atlas, nodes_vec, respec, total);
        return;
    }

    auto alloc_fn   = g_fn_atlas_alloc_internal.load(std::memory_order_acquire);
    auto dealloc_fn = g_fn_atlas_dealloc_internal.load(std::memory_order_acquire);
    if (!alloc_fn || !dealloc_fn) {
        orig(atlas, nodes_vec, respec, total);
        return;
    }

    try {
        // 1) Strip ALL currently-allocated cluster IDs from `atlas` BEFORE calling stock SyncFromServer,
        //    so stock SyncFromServer never encounters a non-static ID in [atlas+0x178..+0x180)
        //    (which previously caused memmove(end, end+2, -2) heap corruption on a 2nd sync).
        bool removed_any_cluster = false;
        {
            const uint16_t* cur_b = nullptr;
            const uint16_t* cur_e = nullptr;
            if (read_atlas_allocated_range(atlas, cur_b, cur_e)) {
                std::vector<uint16_t> cur_clusters;
                for (const uint16_t* it = cur_b; it != cur_e; ++it) {
                    if (find_static_atlas_node(atlas, *it) == nullptr) {
                        cur_clusters.push_back(*it);
                    }
                }
                void* main_psg = get_main_psg();
                for (uint16_t cid : cur_clusters) {
                    void*   cnode = find_cluster_node_in_psg_graphs(main_psg, cid);
                    NodeRef ref{};
                    if (build_cluster_node_ref(cnode, cid, ref)) {
                        dealloc_fn(atlas, &ref);
                        removed_any_cluster = true;
                    }
                }
                // If any cluster ID still remained (e.g. ClusterGraph already removed/not built),
                // compact it out of [atlas+0x178..+0x180) in place without touching capacity at +0x188.
                if (read_atlas_allocated_range(atlas, cur_b, cur_e)) {
                    auto*     mut_b = const_cast<uint16_t*>(cur_b);
                    auto*     mut_e = const_cast<uint16_t*>(cur_e);
                    uint16_t* write = mut_b;
                    for (uint16_t* it = mut_b; it != mut_e; ++it) {
                        if (find_static_atlas_node(atlas, *it) != nullptr) {
                            *write++ = *it;
                        } else {
                            removed_any_cluster = true;
                        }
                    }
                    if (write != mut_e) {
                        *reinterpret_cast<uint16_t**>(static_cast<uint8_t*>(atlas) + kAtlasAllocatedEndOffset) = write;
                    }
                }
            }
        }

        // 2) Partition server-sent node IDs into static-only vs cluster IDs.
        std::vector<uint16_t> static_nodes;
        std::vector<uint16_t> cluster_nodes;
        static_nodes.reserve(srv_cnt);
        for (const uint16_t* it = srv_begin; it != srv_end; ++it) {
            if (find_static_atlas_node(atlas, *it) != nullptr) {
                static_nodes.push_back(*it);
            } else {
                cluster_nodes.push_back(*it);
            }
        }

        // 3) Run stock SyncFromServer on static-only vector so stock never sees cluster IDs.
        const uint16_t*   s_first = static_nodes.empty() ? nullptr : static_nodes.data();
        const uint16_t*   s_last  = static_nodes.empty() ? nullptr : (static_nodes.data() + static_nodes.size());
        MsvcU16VectorView static_vec_view{s_first, s_last, s_last};
        orig(atlas, &static_vec_view, respec, total);

        // 4) Clear stale pending cluster allocations for this atlas and reconcile server cluster IDs.
        {
            std::lock_guard<std::mutex> lk(g_pending_mutex);
            g_pending_cluster_allocs.erase(
                std::remove_if(g_pending_cluster_allocs.begin(), g_pending_cluster_allocs.end(),
                               [atlas](const PendingAtlasClusterAlloc& p) { return p.atlas == atlas; }),
                g_pending_cluster_allocs.end());
        }

        bool  added_any_cluster = false;
        void* main_psg          = get_main_psg();
        for (uint16_t cid : cluster_nodes) {
            void*   cnode = find_cluster_node_in_psg_graphs(main_psg, cid);
            NodeRef ref{};
            if (build_cluster_node_ref(cnode, cid, ref)) {
                alloc_fn(atlas, nullptr, &ref);
                added_any_cluster = true;
                logger_logf("DEBUG", "[ATLAS-CLUSTER] SyncFromServer allocated cluster gid=%u",
                            static_cast<unsigned>(cid));
            } else {
                // ClusterGraph may not be built yet on cold relog; queue for replay on Build().
                std::lock_guard<std::mutex> lk(g_pending_mutex);
                bool                        already_queued = false;
                for (const auto& p : g_pending_cluster_allocs) {
                    if (p.atlas == atlas && p.id == cid) {
                        already_queued = true;
                        break;
                    }
                }
                if (!already_queued && g_pending_cluster_allocs.size() < 256) {
                    g_pending_cluster_allocs.push_back({atlas, cid});
                }
            }
        }

        if (removed_any_cluster || added_any_cluster) {
            notify_unspent_points(atlas);
            if (void* renderer = get_validated_atlas_renderer(atlas)) {
                refresh_graph_renderer_layout(renderer);
            }
        }
    } catch (...) {
        // Swallow allocation failures across native detour boundary.
    }
}

uint32_t __fastcall detour_atlas_get_gold_respec_cost(void* atlas) {
    auto orig = g_orig_atlas_gold_respec.load();
    if (!orig) {
        return 0;
    }
    const uint16_t* alloc_begin = nullptr;
    const uint16_t* alloc_end   = nullptr;
    if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end) || alloc_begin == alloc_end) {
        return orig(atlas);
    }

    // Fast path: if all allocated IDs are static Atlas nodes, delegate directly to stock.
    bool has_cluster = false;
    for (const uint16_t* it = alloc_begin; it != alloc_end; ++it) {
        if (find_static_atlas_node(atlas, *it) == nullptr) {
            has_cluster = true;
            break;
        }
    }
    if (!has_cluster) {
        return orig(atlas);
    }

    // Non-mutating exact computation matching 3.29.3d Atlas_GetGoldRespecCost (0x141ef5b10):
    // never swaps atlas+0x178/+0x180 pointers, handles cluster IDs safely, and guards uint32 overflow.
    auto get_cfg = g_fn_get_gold_respec_config.load(std::memory_order_acquire);
    if (!get_cfg) {
        return 0;
    }
    const uint8_t* cfg = get_cfg();
    if (!cfg || !ptr_readable(cfg, kGoldRespecUnitCostOffset + sizeof(uint32_t))) {
        return 0;
    }
    const uint64_t unit_cost = *reinterpret_cast<const uint32_t*>(cfg + kGoldRespecUnitCostOffset);
    void*          main_psg  = get_main_psg();
    uint64_t       total     = 0;

    for (const uint16_t* it = alloc_begin; it != alloc_end; ++it) {
        void* node = find_static_atlas_node(atlas, *it);
        if (!node && main_psg) {
            node = find_cluster_node_in_psg_graphs(main_psg, *it);
        }
        uint64_t mult = 1;
        if (node && ptr_readable(node, kGraphNodeRowRefOffset + sizeof(void*))) {
            const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(
                static_cast<const uint8_t*>(node) + kGraphNodeRowRefOffset);
            if (row && ptr_readable(row, kPassiveRowHasRespecMultOff + 1) &&
                *(row + kPassiveRowHasRespecMultOff) != 0) {
                const int32_t raw_mult = *reinterpret_cast<const int32_t*>(row + kPassiveRowRespecMultOffset);
                mult                   = raw_mult > 0 ? static_cast<uint64_t>(raw_mult) : 0ULL;
            }
        }
        const uint64_t add = (mult > 0 && unit_cost > (std::numeric_limits<uint64_t>::max() / mult))
                                 ? static_cast<uint64_t>(std::numeric_limits<uint32_t>::max())
                                 : (mult * unit_cost);
        if (total >= std::numeric_limits<uint32_t>::max() ||
            add >= static_cast<uint64_t>(std::numeric_limits<uint32_t>::max()) - total) {
            return std::numeric_limits<uint32_t>::max();
        }
        total += add;
    }

    return static_cast<uint32_t>(total);
}

uint8_t __fastcall detour_atlas_can_refund(void* atlas, const NodeRef* ref) {
    auto orig = g_orig_atlas_can_refund.load();
    if (!orig) {
        return 0;
    }
    if (!ref || !ptr_readable(ref, sizeof(NodeRef)) || !ref->row) {
        return orig(atlas, ref);
    }

    const uint16_t* alloc_begin = nullptr;
    const uint16_t* alloc_end   = nullptr;
    if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) {
        return orig(atlas, ref);
    }

    try {
        // Case 1: Normal static Atlas node.
        if (ref->is_cluster == 0) {
            // 1a. Jewel socket -> refuse refund if an expanded cluster jewel is attached.
            if (ptr_readable(ref->row, kPassiveRowIsJewelSocketOff + 1) &&
                *(ref->row + kPassiveRowIsJewelSocketOff) != 0) {
                void* socket_node = find_static_atlas_node(atlas, ref->graph_id);
                if (socket_node) {
                    std::vector<AtlasClusterNeighbor> neighbors;
                    collect_graph_node_neighbors(socket_node, neighbors);
                    const bool has_cluster = std::any_of(
                        neighbors.begin(), neighbors.end(), [](const AtlasClusterNeighbor& n) { return n.is_cluster; });
                    if (atlas_should_block_socket_refund(true, has_cluster)) {
                        return 0;
                    }
                }
            }

            // 1b. Partition allocated IDs into static vs cluster.
            //     If no cluster nodes are allocated, stock Atlas_CanRefund works natively.
            //     If cluster nodes ARE allocated, stock Atlas_CanRefund fails on 0x141f14c20(static_psg, cluster_id),
            //     so run non-mutating static connectivity BFS anchored at the Atlas start root.
            std::vector<uint16_t> static_alloc;
            static_alloc.reserve(static_cast<size_t>(alloc_end - alloc_begin));
            bool has_cluster = false;
            for (const uint16_t* it = alloc_begin; it != alloc_end; ++it) {
                if (find_static_atlas_node(atlas, *it) != nullptr) {
                    static_alloc.push_back(*it);
                } else {
                    has_cluster = true;
                }
            }
            if (!has_cluster) {
                return orig(atlas, ref);
            }

            if (!ptr_readable(atlas, kAtlasStartRowOffset + sizeof(void*))) return 0;
            const auto* start_row = *reinterpret_cast<const uint8_t* const*>(
                static_cast<const uint8_t*>(atlas) + kAtlasStartRowOffset);
            auto get_static_neighbors = [atlas, start_row](uint16_t nid, std::vector<uint16_t>& out, bool& adj_root) {
                void* n = find_static_atlas_node(atlas, nid);
                if (n) {
                    collect_static_node_neighbors_and_root(start_row, n, out, adj_root);
                } else {
                    adj_root = false;
                }
            };
            return atlas_can_refund_static_node(static_alloc, ref->graph_id, get_static_neighbors) ? 1 : 0;
        }

        // Case 2: Atlas cluster node -> validate connectivity within the cluster component.
        if (!atlas_allocated_contains(alloc_begin, alloc_end, ref->graph_id)) {
            return 0;
        }

        NodeRef lookup_ref = *ref;
        auto    get_neighbors = [atlas, &lookup_ref](uint16_t nid, std::vector<AtlasClusterNeighbor>& out) {
            lookup_ref.graph_id   = nid;
            lookup_ref.is_cluster = 1;
            void* n               = detour_atlas_find_node(atlas, nid, 1, &lookup_ref);
            if (n) {
                collect_graph_node_neighbors(n, out);
            }
        };

        return atlas_can_refund_cluster_node(alloc_begin, alloc_end, ref->graph_id, get_neighbors) ? 1 : 0;
    } catch (...) {
        return 0;
    }
}

void reset_atlas_cluster_state() noexcept {
    g_notify_unspent_points.store(nullptr, std::memory_order_release);
    g_orig_graph_set_graph.reset();
    g_orig_atlas_ctor.reset();
    g_orig_for_each_cg.reset();
    g_orig_psg_item_added.reset();
    g_orig_psg_item_removed.reset();
    g_orig_cg_build.reset();
    g_orig_atlas_can_alloc.reset();
    g_orig_atlas_can_refund.reset();
    g_orig_atlas_find_node.reset();
    g_orig_atlas_sync.reset();
    g_orig_atlas_gold_respec.reset();
    g_fn_graph_add_cg.store(nullptr, std::memory_order_release);
    g_fn_graph_remove_cg.store(nullptr, std::memory_order_release);
    g_fn_psg_find_node.store(nullptr, std::memory_order_release);
    g_fn_atlas_is_alloc.store(nullptr, std::memory_order_release);
    g_fn_atlas_alloc_internal.store(nullptr, std::memory_order_release);
    g_fn_atlas_dealloc_internal.store(nullptr, std::memory_order_release);
    g_fn_get_cluster_node_id.store(nullptr, std::memory_order_release);
    g_fn_get_gold_respec_config.store(nullptr, std::memory_order_release);
    g_vtable_atlas.store(0, std::memory_order_release);
    g_vtable_psg.store(0, std::memory_order_release);
    g_vt_pc_rem.store(0, std::memory_order_release);
    g_vt_pc_add.store(0, std::memory_order_release);
    g_vt_console_rem.store(0, std::memory_order_release);
    g_vt_console_add.store(0, std::memory_order_release);
    g_main_psg.store(nullptr, std::memory_order_release);
    g_active_atlas.store(nullptr, std::memory_order_release);
    g_atlas_renderer.store(nullptr, std::memory_order_release);
    g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
    g_atlas_attached_graph.store(nullptr, std::memory_order_release);
    g_last_built_atlas_cg.store(nullptr, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        g_pending_cluster_allocs.clear();
    }
}

void drain_active_calls() noexcept {
    for (int i = 0; i < 500 && g_active_calls.load(std::memory_order_acquire) > 0; ++i) {
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
}

} // namespace
#endif // _WIN32

bool install_atlas_cluster_hooks(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    {
        std::lock_guard<std::mutex> lk(g_install_mutex);
        if (g_installed.load(std::memory_order_acquire)) {
            return true;
        }
        if (g_installing.load(std::memory_order_acquire)) {
            return false;
        }
        if (build_id != NM_BUILD_3_29_3D_328228 || image_base == 0) {
            return false;
        }
        g_installing.store(true, std::memory_order_release);
    }

    struct InstallingGuard {
        ~InstallingGuard() noexcept { g_installing.store(false, std::memory_order_release); }
    } installing_guard;

    struct SigCheck {
        const char* name;
        uint64_t    rva;
        const char* bytes_hex;
    };
    static constexpr SigCheck kChecks[] = {
        {"Graph_SetGraph",           kRvaGraphSetGraph,            "40574883EC304C8BC2488BF948399128"},
        {"Graph_AddClusterGraph",    kRvaGraphAddClusterGraph,     "48895C24184889542410555657415441"},
        {"Graph_RemoveClusterGraph", kRvaGraphRemoveClusterGraph,  "488BC4488958084C8940184889501055"},
        {"Atlas_Ctor",               kRvaAtlasCtor,                "48894C24085553565741544155415641"},
        {"PSG_ForEachClusterGraph",  kRvaPsgForEachClusterGraph,   "48895C24084889742418488954241057"},
        {"PSG_FindNode",             kRvaPsgFindNode,              "48895C240848896C2410488974242057"},
        {"PSG_OnItemAdded",          kRvaPsgOnItemAdded,           "48895C241048896C2418574883EC2083"},
        {"PSG_OnItemRemoved",        kRvaPsgOnItemRemoved,         "48895C241848896C2420574883EC2083"},
        {"ClusterGraph_Build",       kRvaClusterGraphBuild,        "48894C24085553565741544155415641"},
        {"Atlas_IsAllocated",        kRvaAtlasIsAllocated,         "48895C2408574883EC2048833A00488B"},
        {"Atlas_CanAllocate",        kRvaAtlasCanAllocate,         "48895C240848896C2418488974242057"},
        {"Atlas_CanRefund",          kRvaAtlasCanRefund,           "48895C2408488974241848897C242055"},
        {"Atlas_FindNode",           kRvaAtlasFindNode,            "48895C240848896C2410488974242057"},
        {"Atlas_SyncFromServer",     kRvaAtlasSyncFromServer,      "48895C24105556574154415541564157"},
        {"Atlas_GetGoldRespecCost",  kRvaAtlasGetGoldRespecCost,   "48895C241048896C2418488974242057"},
        {"Atlas_AllocateInternal",   kRvaAtlasAllocateInternal,    "48897C241841564883EC20488B918001"},
        {"Atlas_DeallocateInternal", kRvaAtlasDeallocateInternal,  "48895C2410488974241848897C242055"},
        {"GetClusterNodeId",         kRvaGetClusterNodeId,         "488BC448895818488948085556574154"},
        {"GetGoldRespecConfig",      kRvaGetGoldRespecConfig,      "40534883EC2065488B042558000000B9"},
        {"NotifyUnspentPoints",      kRvaNotifyUnspentPoints,      "48895C240848896C2418488954241056"},
    };

    // Fail-closed: verify ALL signatures before mutating a single byte.
    for (const auto& c : kChecks) {
        const uint64_t addr = image_base + c.rva;
        bool matches = false;
        if (!ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 16) ||
            !guarded_access([&] { matches = verify_memory_bytes(addr, c.bytes_hex) == NM_OK; }) || !matches) {
            logger_logf("WARN", "[ATLAS-CLUSTER] SKIP: signature mismatch at %s (RVA 0x%llx)",
                        c.name, static_cast<unsigned long long>(c.rva));
            return false;
        }
    }

    g_notify_unspent_points.store(
        reinterpret_cast<NotifyUnspentPointsFn>(static_cast<uintptr_t>(image_base + kRvaNotifyUnspentPoints)),
        std::memory_order_release);
    g_vtable_atlas.store(image_base + kRvaVtableAtlas, std::memory_order_release);
    g_vtable_psg.store(image_base + kRvaVtablePsg, std::memory_order_release);
    g_vt_pc_rem.store(image_base + kRvaVtForEachPcRemove, std::memory_order_release);
    g_vt_pc_add.store(image_base + kRvaVtForEachPcAdd, std::memory_order_release);
    g_vt_console_rem.store(image_base + kRvaVtForEachConsoleRemove, std::memory_order_release);
    g_vt_console_add.store(image_base + kRvaVtForEachConsoleAdd, std::memory_order_release);
    g_fn_graph_add_cg.store(
        reinterpret_cast<GraphAddClusterGraphFn>(static_cast<uintptr_t>(image_base + kRvaGraphAddClusterGraph)),
        std::memory_order_release);
    g_fn_graph_remove_cg.store(
        reinterpret_cast<GraphRemoveClusterGraphFn>(static_cast<uintptr_t>(image_base + kRvaGraphRemoveClusterGraph)),
        std::memory_order_release);
    g_fn_psg_find_node.store(
        reinterpret_cast<PsgFindNodeFn>(static_cast<uintptr_t>(image_base + kRvaPsgFindNode)),
        std::memory_order_release);
    g_fn_atlas_is_alloc.store(
        reinterpret_cast<AtlasIsAllocatedFn>(static_cast<uintptr_t>(image_base + kRvaAtlasIsAllocated)),
        std::memory_order_release);
    g_fn_atlas_alloc_internal.store(
        reinterpret_cast<AtlasAllocateInternalFn>(static_cast<uintptr_t>(image_base + kRvaAtlasAllocateInternal)),
        std::memory_order_release);
    g_fn_atlas_dealloc_internal.store(
        reinterpret_cast<AtlasDeallocateInternalFn>(static_cast<uintptr_t>(image_base + kRvaAtlasDeallocateInternal)),
        std::memory_order_release);
    g_fn_get_cluster_node_id.store(
        reinterpret_cast<GetClusterNodeIdFn>(static_cast<uintptr_t>(image_base + kRvaGetClusterNodeId)),
        std::memory_order_release);
    g_fn_get_gold_respec_config.store(
        reinterpret_cast<GetGoldRespecConfigFn>(static_cast<uintptr_t>(image_base + kRvaGetGoldRespecConfig)),
        std::memory_order_release);

    // Install inline hooks WITHOUT holding g_install_mutex (HookEngine suspends threads).
    std::vector<nm_hook_handle_t> local_handles;
    local_handles.reserve(11);
    auto arm = [&](uint64_t rva, const char* sig, void* detour, void** orig_slot) -> bool {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        if (hooks.install_inline(image_base + rva, sig, detour, orig_slot, &h) != NM_OK || h == NM_HOOK_INVALID) {
            return false;
        }
        local_handles.push_back(h);
        return true;
    };

    const bool hooks_ok =
        arm(kRvaGraphSetGraph,            kChecks[0].bytes_hex,  reinterpret_cast<void*>(&GuardedDetour<detour_graph_set_graph>::call),              g_orig_graph_set_graph.slot()) &&
        arm(kRvaAtlasCtor,                kChecks[3].bytes_hex,  reinterpret_cast<void*>(&GuardedDetour<detour_atlas_ctor>::call),                   g_orig_atlas_ctor.slot()) &&
        arm(kRvaPsgForEachClusterGraph,   kChecks[4].bytes_hex,  reinterpret_cast<void*>(&GuardedDetour<detour_psg_for_each_cluster_graph>::call),   g_orig_for_each_cg.slot()) &&
        arm(kRvaPsgOnItemAdded,           kChecks[6].bytes_hex,  reinterpret_cast<void*>(&GuardedDetour<detour_psg_on_item_added>::call),            g_orig_psg_item_added.slot()) &&
        arm(kRvaPsgOnItemRemoved,         kChecks[7].bytes_hex,  reinterpret_cast<void*>(&detour_psg_on_item_removed),          g_orig_psg_item_removed.slot()) &&
        arm(kRvaClusterGraphBuild,        kChecks[8].bytes_hex,  reinterpret_cast<void*>(&GuardedDetour<detour_cluster_graph_build>::call),          g_orig_cg_build.slot()) &&
        arm(kRvaAtlasCanAllocate,         kChecks[10].bytes_hex, reinterpret_cast<void*>(&GuardedDetour<detour_atlas_can_allocate>::call),           g_orig_atlas_can_alloc.slot()) &&
        arm(kRvaAtlasCanRefund,           kChecks[11].bytes_hex, reinterpret_cast<void*>(&GuardedDetour<detour_atlas_can_refund>::call),             g_orig_atlas_can_refund.slot()) &&
        arm(kRvaAtlasFindNode,            kChecks[12].bytes_hex, reinterpret_cast<void*>(&GuardedDetour<detour_atlas_find_node>::call),              g_orig_atlas_find_node.slot()) &&
        arm(kRvaAtlasSyncFromServer,      kChecks[13].bytes_hex, reinterpret_cast<void*>(&GuardedDetour<detour_atlas_sync_from_server>::call),       g_orig_atlas_sync.slot()) &&
        arm(kRvaAtlasGetGoldRespecCost,   kChecks[14].bytes_hex, reinterpret_cast<void*>(&GuardedDetour<detour_atlas_get_gold_respec_cost>::call),   g_orig_atlas_gold_respec.slot());

    if (!hooks_ok) {
        logger_logf("WARN", "[ATLAS-CLUSTER] Failed to arm one or more inline hooks; rolling back");
        for (nm_hook_handle_t h : local_handles) {
            (void)hooks.remove(h);
        }
        drain_active_calls();
        reset_atlas_cluster_state();
        return false;
    }

    {
        std::lock_guard<std::mutex> lk(g_install_mutex);
        g_atlas_handles = std::move(local_handles);
        g_installed.store(true, std::memory_order_release);
    }
    logger_logf("INFO", "[ATLAS-CLUSTER] Armed Atlas Cluster Jewel hooks (11 inline hooks; IsAllocated shared with passive_tree_patch)");
    return true;
#else
    (void)build_id;
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

void uninstall_atlas_cluster_hooks(HookEngine* hooks) noexcept {
#if defined(_WIN32)
    std::vector<nm_hook_handle_t> local_handles;
    {
        std::lock_guard<std::mutex> lk(g_install_mutex);
        local_handles.swap(g_atlas_handles);
        g_installed.store(false, std::memory_order_release);
    }
    // Remove hooks OUTSIDE g_install_mutex so suspended detour threads cannot deadlock.
    if (hooks) {
        for (nm_hook_handle_t h : local_handles) {
            (void)hooks->remove(h);
        }
    }
    drain_active_calls();
    reset_atlas_cluster_state();
#else
    (void)hooks;
#endif
}

void atlas_cluster_observe_main_psg(void* psg) noexcept {
#if defined(_WIN32)
    if (psg) {
        g_main_psg.store(psg, std::memory_order_release);
    }
#else
    (void)psg;
#endif
}

bool atlas_cluster_try_redirect_is_allocated(const void* node_ref, uint8_t& out_allocated) noexcept {
    out_allocated = 0;
#if defined(_WIN32)
    if (!g_installed.load(std::memory_order_acquire) || !node_ref) {
        return false;
    }
    ActiveCallGuard guard;
    bool handled = false;
    return guarded_access([&] {
        const auto* ref = static_cast<const NodeRef*>(node_ref);
        if (!ptr_readable(ref, sizeof(NodeRef)) ||
            !ref->row || !ptr_readable(ref->row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
            return;
        }
        const int32_t skill_type = *reinterpret_cast<const int32_t*>(ref->row + kPassiveRowSkillTypeOffset);
        if (skill_type != kPassiveSkillTypeAtlas) {
            return;
        }
        void* atlas = get_active_atlas_graph();
        auto  fn    = g_fn_atlas_is_alloc.load(std::memory_order_acquire);
        out_allocated = atlas && fn ? fn(atlas, ref) : 0;
        handled = true;
    }) && handled;
#else
    (void)node_ref;
    return false;
#endif
}

} // namespace nativemods
