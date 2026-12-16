#include "atlas_cluster_jewels.hpp"

#include "address_table.hpp"
#include "hook_engine.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <mutex>
#include <queue>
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
    std::unordered_set<uint16_t> component;
    std::queue<uint16_t>         explore;
    std::vector<uint16_t>        anchors;
    std::vector<AtlasClusterNeighbor> neighbors;

    component.insert(target_id);
    explore.push(target_id);

    constexpr size_t kMaxClusterComponent = 64;
    while (!explore.empty() && component.size() <= kMaxClusterComponent) {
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
constexpr uint64_t kRvaVtableAtlas             = 0x035c1670;
constexpr uint64_t kRvaVtablePsg               = 0x035c1b30;

// Struct field offsets verified in Game.patched.exe 3.29.3d.
constexpr size_t kViewPsgOffset                = 0x448;
constexpr size_t kGraphRendererZoomOffset      = 0x168;
constexpr size_t kGraphRendererRefreshSlot     = 0x58;
constexpr size_t kPsgInventoryObserverOffset   = 0x18;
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
constexpr size_t kPassiveRowSkillTypeOffset    = 0xb8;
constexpr int32_t kPassiveSkillTypeAtlas       = 1;

struct NodeRef {
    const uint8_t* row;       // +0x00 PassiveSkills.dat row*
    void*          dat_ref;   // +0x08 dat file ref
    uint16_t       graph_id;  // +0x10 uint16_t node/cluster ID
    uint8_t        is_cluster;// +0x12 bool isCluster
    uint8_t        pad[5];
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
using GetClusterNodeIdFn        = uint16_t(__fastcall*)(void* graph_node);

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
std::atomic<uint64_t>                  g_vtable_atlas{0};
std::atomic<uint64_t>                  g_vtable_psg{0};
std::atomic<void*>                     g_main_psg{nullptr};
std::atomic<void*>                     g_active_atlas{nullptr};
std::atomic<void*>                     g_atlas_renderer{nullptr};
std::atomic<void*>                     g_atlas_attached_renderer{nullptr};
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

bool ptr_readable(const void* ptr, size_t bytes) noexcept {
    if (!ptr) {
        return false;
    }
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    if (addr < 0x10000) {
        return false;
    }
    MEMORY_BASIC_INFORMATION mbi{};
    if (!VirtualQuery(ptr, &mbi, sizeof(mbi))) {
        return false;
    }
    if (mbi.State != MEM_COMMIT) {
        return false;
    }
    if ((mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0) {
        return false;
    }
    const uintptr_t region_end = reinterpret_cast<uintptr_t>(mbi.BaseAddress) + mbi.RegionSize;
    return addr + bytes <= region_end;
}

void* get_main_psg() noexcept {
    void* psg = g_main_psg.load(std::memory_order_acquire);
    return ptr_readable(psg, kPsgClusterGraphsHeadOffset + sizeof(void*)) ? psg : nullptr;
}

void* get_active_atlas_graph() noexcept {
    void* atlas = g_active_atlas.load(std::memory_order_acquire);
    return ptr_readable(atlas, kAtlasTotalPointsOffset + sizeof(int32_t)) ? atlas : nullptr;
}

bool read_graph_node_neighbor(void* graph_node, AtlasClusterNeighbor& out) noexcept {
    if (!ptr_readable(graph_node, kGraphNodeClusterIndexOffset + sizeof(int32_t))) {
        return false;
    }
    const auto* node_bytes = static_cast<const uint8_t*>(graph_node);
    const int32_t cluster_idx = *reinterpret_cast<const int32_t*>(node_bytes + kGraphNodeClusterIndexOffset);
    if (cluster_idx != -1) {
        auto fn = g_fn_get_cluster_node_id.load(std::memory_order_acquire);
        if (!fn) {
            return false;
        }
        out.id = fn(graph_node);
        out.is_cluster = true;
        return true;
    }
    const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(node_bytes + kGraphNodeRowRefOffset);
    if (!ptr_readable(row, kPassiveRowGraphIdOffset + sizeof(uint16_t))) {
        return false;
    }
    out.id = *reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset);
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
    if (in_begin && in_end && in_begin <= in_end && static_cast<size_t>(in_end - in_begin) <= 64) {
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
    if (out_begin && out_end && out_begin <= out_end && static_cast<size_t>(out_end - out_begin) <= 64) {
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
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!atlas_psg || !ptr_readable(head, sizeof(void*))) {
        return;
    }
    static thread_local bool t_in_attach = false;
    if (t_in_attach) {
        return;
    }
    struct BoolScope {
        bool& flag;
        explicit BoolScope(bool& f) : flag(f) { flag = true; }
        ~BoolScope() { flag = false; }
    } attach_scope(t_in_attach);
    int attached = 0;
    void** node = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
            void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
            if (ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                if (atlas_cluster_filter_matches_view(owner_psg, atlas_psg)) {
                    auto* rbytes = static_cast<const uint8_t*>(renderer);
                    auto* cg_b0 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0x688);
                    auto* cg_e0 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0x690);
                    auto* ch_b0 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0xc0);
                    auto* ch_e0 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0xc8);
                    float zoom  = *reinterpret_cast<const float*>(rbytes + 0x168);
                    const uint8_t* psgf = *reinterpret_cast<const uint8_t* const*>(rbytes + 0x648);
                    int32_t psg_type = -1;
                    float r0=0, r1=0, r2=0, r3=0, r4=0;
                    int32_t s0=0, s1=0, s2=0, s3=0, s4=0;
                    if (psgf && ptr_readable(psgf, 0xc8)) {
                        psg_type = *reinterpret_cast<const int32_t*>(psgf);
                        const auto* spo = *reinterpret_cast<const int32_t* const*>(psgf + 8);
                        const auto* rad = *reinterpret_cast<const float* const*>(psgf + 0xc0);
                        if (spo && ptr_readable(spo, 20)) { s0=spo[0]; s1=spo[1]; s2=spo[2]; s3=spo[3]; s4=spo[4]; }
                        if (rad && ptr_readable(rad, 20)) { r0=rad[0]; r1=rad[1]; r2=rad[2]; r3=rad[3]; r4=rad[4]; }
                    }
                    logger_logf("DEBUG",
                                "[ATLAS-CLUSTER] Attach pre: renderer=%p psg_type=%d zoom=%.3f cg_cnt=%td ch_cnt=%td spo=[%d,%d,%d,%d,%d] rad=[%.0f,%.0f,%.0f,%.0f,%.0f]",
                                renderer, psg_type, zoom, (cg_e0 - cg_b0) / 0x10, (ch_e0 - ch_b0) / 8,
                                s0, s1, s2, s3, s4, r0, r1, r2, r3, r4);
                    add_fn(renderer, atlas, cg, 0);
                    auto* cg_b1 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0x688);
                    auto* cg_e1 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0x690);
                    auto* ch_b1 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0xc0);
                    auto* ch_e1 = *reinterpret_cast<const uint8_t* const*>(rbytes + 0xc8);
                    logger_logf("DEBUG", "[ATLAS-CLUSTER] Attach post: cg_cnt=%td ch_cnt=%td",
                                (cg_e1 - cg_b1) / 0x10, (ch_e1 - ch_b1) / 8);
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
        void* prev = g_active_atlas.exchange(self, std::memory_order_acq_rel);
        if (prev != self) {
            // A fresh AtlasPassiveSkillGraph (e.g. character switch/relog) invalidates any prior UI renderer and pending queue.
            g_atlas_renderer.store(nullptr, std::memory_order_release);
            g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
            g_last_built_atlas_cg.store(nullptr, std::memory_order_release);
            {
                std::lock_guard<std::mutex> lk(g_pending_mutex);
                g_pending_cluster_allocs.clear();
            }
            logger_logf("INFO", "[ATLAS-CLUSTER] Captured AtlasPassiveSkillGraph=%p (prev=%p)", self, prev);
        }
    }
    return ret;
}

void __fastcall detour_graph_set_graph(void* renderer, void* graph) {
    auto orig = g_orig_graph_set_graph.load();
    if (orig) {
        orig(renderer, graph);
    }
    if (renderer && !graph) {
        void* expected = renderer;
        if (g_atlas_renderer.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel)) {
            g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
        }
        return;
    }
    if (renderer && graph && ptr_readable(graph, sizeof(uint64_t))) {
        const uint64_t vt = *reinterpret_cast<const uint64_t*>(graph);
        if (vt == g_vtable_atlas.load(std::memory_order_relaxed)) {
            void* prev_atlas    = g_active_atlas.exchange(graph, std::memory_order_acq_rel);
            void* prev_renderer = g_atlas_renderer.exchange(renderer, std::memory_order_acq_rel);
            if (prev_atlas != graph || prev_renderer != renderer) {
                logger_logf("INFO", "[ATLAS-CLUSTER] SetGraph Atlas renderer=%p atlas=%p", renderer, graph);
            }
            if (g_atlas_attached_renderer.load(std::memory_order_acquire) != renderer) {
                g_atlas_attached_renderer.store(renderer, std::memory_order_release);
                attach_existing_atlas_clusters_to_renderer(renderer, graph);
            }
        } else if (vt == g_vtable_psg.load(std::memory_order_relaxed)) {
            g_main_psg.store(graph, std::memory_order_release);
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
    void* renderer = g_atlas_renderer.load(std::memory_order_acquire);
    void* atlas    = get_active_atlas_graph();
    auto  add_fn   = g_fn_graph_add_cg.load(std::memory_order_acquire);
    if (renderer && atlas && add_fn) {
        logger_logf("INFO", "[ATLAS-CLUSTER] Live AddClusterGraph renderer=%p atlas=%p cg=%p",
                    renderer, atlas, cg);
        add_fn(renderer, atlas, cg, 0);
        refresh_graph_renderer_layout(renderer);
    }
}

void __fastcall detour_psg_on_item_removed(void* observer, void* inv, void* item, const uint32_t* slot) {
    if (observer) {
        g_main_psg.store(static_cast<uint8_t*>(observer) - kPsgInventoryObserverOffset, std::memory_order_release);
    }
    void* renderer = g_atlas_renderer.load(std::memory_order_acquire);
    void* atlas    = get_active_atlas_graph();
    void* main_psg = get_main_psg();
    auto  rem_fn   = g_fn_graph_remove_cg.load(std::memory_order_acquire);
    if (renderer && atlas && main_psg && rem_fn && slot && ptr_readable(slot, sizeof(uint32_t)) &&
        ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
        void* atlas_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(atlas) + kGraphPsgOffset);
        const uint32_t slot_val = *slot;
        void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
        if (atlas_psg && ptr_readable(head, sizeof(void*))) {
            void** node = reinterpret_cast<void**>(*head);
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
    auto orig = g_orig_psg_item_removed.load();
    if (orig) {
        orig(observer, inv, item, slot);
    }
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
        auto* cg_bytes   = static_cast<uint8_t*>(cg);
        void* orig_owner = *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset);
        void* atlas      = get_active_atlas_graph();
        const bool is_main_owner =
            orig_owner && ptr_readable(orig_owner, sizeof(uint64_t)) &&
            *reinterpret_cast<const uint64_t*>(orig_owner) == g_vtable_psg.load(std::memory_order_relaxed);
        if (is_main_owner) {
            g_main_psg.store(orig_owner, std::memory_order_release);
        }
        if (atlas && is_main_owner && atlas != orig_owner) {
            *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset) = atlas;
            *(cg_bytes + kClusterGraphFailedOffset) = 0;
            const uint8_t atlas_ok = orig(cg);
            size_t n_nodes = 0, n_edges = 0;
            float gx = 0.0f, gy = 0.0f, n0gx = 0.0f, n0gy = 0.0f;
            int32_t n0_orbit = -1, n0_oidx = -1, n0_cidx = -1;
            if (atlas_ok != 0 && ptr_readable(cg_bytes, 0x50)) {
                auto nb = *reinterpret_cast<const uint8_t* const*>(cg_bytes + 0x18);
                auto ne = *reinterpret_cast<const uint8_t* const*>(cg_bytes + 0x20);
                if (nb && ne && ne >= nb) {
                    n_nodes = static_cast<size_t>(ne - nb) / 0x18;
                    if (n_nodes > 0 && ptr_readable(nb, 0x18)) {
                        const uint8_t* n0 = *reinterpret_cast<const uint8_t* const*>(nb + 8);
                        if (n0 && ptr_readable(n0, 0x94)) {
                            n0_orbit = *reinterpret_cast<const int32_t*>(n0 + 0x1c);
                            n0_oidx  = *reinterpret_cast<const int32_t*>(n0 + 0x20);
                            n0_cidx  = *reinterpret_cast<const int32_t*>(n0 + 0x90);
                            const uint8_t* n0g = *reinterpret_cast<const uint8_t* const*>(n0 + 0x28);
                            if (n0g && ptr_readable(n0g, 8)) {
                                n0gx = *reinterpret_cast<const float*>(n0g + 0);
                                n0gy = *reinterpret_cast<const float*>(n0g + 4);
                            }
                        }
                    }
                }
                auto eb = *reinterpret_cast<const uint8_t* const*>(cg_bytes + 0x30);
                auto ee = *reinterpret_cast<const uint8_t* const*>(cg_bytes + 0x38);
                if (eb && ee && ee >= eb) n_edges = static_cast<size_t>(ee - eb) / 0x10;
                uint8_t* grp = *reinterpret_cast<uint8_t**>(cg_bytes + 0x48);
                if (grp && ptr_readable(grp, 0x20)) {
                    gx = *reinterpret_cast<const float*>(grp + 0);
                    gy = *reinterpret_cast<const float*>(grp + 4);
                    // Offset the cluster ring out from under the Start Compass into clear space
                    // when ProxySlot == Socket (both share the Start Compass group at (-0.4, 0.2)).
                    if (gx > -10.0f && gx < 10.0f && gy > -10.0f && gy < 10.0f) {
                        gx -= 1100.0f;
                        gy += 50.0f;
                        *reinterpret_cast<float*>(grp + 0) = gx;
                        *reinterpret_cast<float*>(grp + 4) = gy;
                        n0gx = gx;
                        n0gy = gy;
                    }
                    logger_logf("DEBUG", "[ATLAS-CLUSTER] grp flags: bg=%d b10=%u b11=%u b12=%u b13=%u b17=%u",
                                *reinterpret_cast<const int32_t*>(grp + 0x0c),
                                static_cast<unsigned>(grp[0x10]), static_cast<unsigned>(grp[0x11]),
                                static_cast<unsigned>(grp[0x12]), static_cast<unsigned>(grp[0x13]),
                                static_cast<unsigned>(grp[0x17]));
                }
                if (nb && ne && n_nodes > 0 && n_nodes <= 16) {
                    auto get_cid = g_fn_get_cluster_node_id.load(std::memory_order_acquire);
                    for (size_t i = 0; i < n_nodes; ++i) {
                        uint8_t* ni = *reinterpret_cast<uint8_t* const*>(nb + i * 0x18 + 8);
                        if (ni && ptr_readable(ni, 0x94)) {
                            const uint16_t cid = get_cid ? get_cid(ni) : 0;
                            std::vector<AtlasClusterNeighbor> nbs;
                            collect_graph_node_neighbors(ni, nbs);
                            uint16_t nb0 = nbs.size() > 0 ? nbs[0].id : 0;
                            uint16_t nb1 = nbs.size() > 1 ? nbs[1].id : 0;
                            uint16_t nb2 = nbs.size() > 2 ? nbs[2].id : 0;
                            logger_logf("DEBUG", "[ATLAS-CLUSTER]   node[%zu]: cid=%u orb=%d oidx=%d cidx=%d nbs(%zu)=[%u,%u,%u]",
                                        i, static_cast<unsigned>(cid),
                                        *reinterpret_cast<const int32_t*>(ni + 0x1c),
                                        *reinterpret_cast<const int32_t*>(ni + 0x20),
                                        *reinterpret_cast<const int32_t*>(ni + 0x90),
                                        nbs.size(), static_cast<unsigned>(nb0),
                                        static_cast<unsigned>(nb1), static_cast<unsigned>(nb2));
                        }
                    }
                }
            }
            logger_logf("DEBUG",
                        "[ATLAS-CLUSTER] ClusterGraph::Build fallback cg=%p atlas=%p -> ok=%u nodes=%zu edges=%zu grp=(%.1f,%.1f) n0=(orb=%d oidx=%d cidx=%d grp=(%.1f,%.1f))",
                        cg, atlas, static_cast<unsigned>(atlas_ok), n_nodes, n_edges, gx, gy, n0_orbit, n0_oidx, n0_cidx, n0gx, n0gy);
            if (atlas_ok != 0) {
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

void __fastcall detour_psg_for_each_cluster_graph(void* psg, void* std_fn) {
    auto orig = g_orig_for_each_cg.load();
    if (!ptr_readable(psg, kPsgClusterGraphsHeadOffset + sizeof(void*)) ||
        !ptr_readable(std_fn, 0x40)) {
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    // MSVC std::function layout: [fn + 0x38] is _Impl*; captured PassiveSkillTreeGraphView* sits at [impl + 0x08].
    void* impl = *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38);
    if (!ptr_readable(impl, 0x10)) {
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    void* view = *reinterpret_cast<void**>(static_cast<uint8_t*>(impl) + 0x08);
    if (!ptr_readable(view, kViewPsgOffset + sizeof(void*))) {
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }
    void* view_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(view) + kViewPsgOffset);
    if (!view_psg) {
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    using InvokeFn  = void(__fastcall*)(void* impl_ptr, void* cg_ptr_slot);
    using DestroyFn = void(__fastcall*)(void* impl_ptr, uint8_t deallocate);

    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(psg) + kPsgClusterGraphsHeadOffset);
    if (ptr_readable(head, sizeof(void*))) {
        void** node = reinterpret_cast<void**>(*head);
        size_t guard = 0;
        while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
            void** cg_slot = reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
            void*  cg      = *cg_slot;
            bool   matches = false;
            if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
                void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
                if (ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                    void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                    matches = atlas_cluster_filter_matches_view(owner_psg, view_psg);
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
    auto get_cid = g_fn_get_cluster_node_id.load(std::memory_order_acquire);
    if (!main_psg || !get_cid || !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return nullptr;
    }
    void** node = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 256 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cg && ptr_readable(cg, 0x28)) {
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
            if (nb && ne && ne >= nb) {
                const size_t n = static_cast<size_t>(ne - nb) / 0x18;
                for (size_t i = 0; i < n && i < 64; ++i) {
                    void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
                    if (ni && ptr_readable(ni, 0x94) &&
                        *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset) != nullptr &&
                        get_cid(ni) == id) {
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

    const auto*     atlas_bytes = static_cast<const uint8_t*>(atlas);
    const uint16_t* alloc_begin = *reinterpret_cast<const uint16_t* const*>(atlas_bytes + kAtlasAllocatedBeginOffset);
    const uint16_t* alloc_end   = *reinterpret_cast<const uint16_t* const*>(atlas_bytes + kAtlasAllocatedEndOffset);
    const int32_t   alloc_count = (alloc_begin && alloc_end && alloc_end >= alloc_begin)
                                      ? static_cast<int32_t>(alloc_end - alloc_begin)
                                      : 0;
    const int32_t   total_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasTotalPointsOffset);
    const int32_t   bonus_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasBonusPointsOffset);
    const int32_t   unspent     = (total_pts - alloc_count) + bonus_pts;

    if (unspent <= 0) {
        return 0;
    }
    if (!ignore_alloc && atlas_allocated_contains(alloc_begin, alloc_end, ref->graph_id)) {
        return 0;
    }

    void* node = detour_atlas_find_node(atlas, ref->graph_id, 1, ref);
    if (!node) {
        static std::atomic<int> s_miss_logs{0};
        if (s_miss_logs.fetch_add(1, std::memory_order_relaxed) < 8) {
            logger_logf("INFO", "[ATLAS-CLUSTER] CanAllocate miss: atlas=%p gid=%u is_cluster=%u unspent=%d",
                        atlas, static_cast<unsigned>(ref->graph_id), static_cast<unsigned>(ref->is_cluster), unspent);
        }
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
    static std::atomic<int> s_can_logs{0};
    if (s_can_logs.fetch_add(1, std::memory_order_relaxed) < 16) {
        uint16_t nb0 = nb_ids.size() > 0 ? nb_ids[0] : 0;
        uint16_t nb1 = nb_ids.size() > 1 ? nb_ids[1] : 0;
        uint16_t nb2 = nb_ids.size() > 2 ? nb_ids[2] : 0;
        logger_logf("INFO", "[ATLAS-CLUSTER] CanAllocate gid=%u unspent=%d alloc_cnt=%d nbs(%zu)=[%u,%u,%u] -> %d",
                    static_cast<unsigned>(ref->graph_id), unspent, alloc_count, nb_ids.size(),
                    static_cast<unsigned>(nb0), static_cast<unsigned>(nb1), static_cast<unsigned>(nb2), ok ? 1 : 0);
    }
    return ok ? 1 : 0;
    } catch (...) {
        return 0;
    }
}

bool build_cluster_node_ref(void* cluster_node, uint16_t id, NodeRef& out) noexcept {
    if (!cluster_node || !ptr_readable(cluster_node, kGraphNodeRowRefOffset + 2 * sizeof(void*))) {
        return false;
    }
    const auto* nb = static_cast<const uint8_t*>(cluster_node);
    const auto* row = *reinterpret_cast<const uint8_t* const*>(nb + kGraphNodeRowRefOffset);
    void* dat_ref   = *reinterpret_cast<void* const*>(nb + kGraphNodeRowRefOffset + sizeof(void*));
    if (!row) {
        return false;
    }
    out = {};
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
    auto alloc_fn  = g_fn_atlas_alloc_internal.load(std::memory_order_acquire);
    auto get_cid   = g_fn_get_cluster_node_id.load(std::memory_order_acquire);
    if (!alloc_fn || !get_cid) {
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
    const size_t n = static_cast<size_t>(ne - nb) / 0x18;
    std::vector<PendingAtlasClusterAlloc> remaining;
    std::vector<void*> dirty_atlases;
    for (const auto& entry : pending) {
        void* found = nullptr;
        for (size_t i = 0; i < n && i < 64; ++i) {
            void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
            if (ni && ptr_readable(ni, 0x94) &&
                *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset) != nullptr &&
                get_cid(ni) == entry.id) {
                found = ni;
                break;
            }
        }
        if (found && ptr_readable(entry.atlas, kAtlasAllocatedEndOffset + sizeof(void*))) {
            const auto* ab = static_cast<const uint8_t*>(entry.atlas);
            const uint16_t* b = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedBeginOffset);
            const uint16_t* e = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedEndOffset);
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
    if (!dirty_atlases.empty()) {
        if (void* renderer = g_atlas_renderer.load(std::memory_order_acquire)) {
            refresh_graph_renderer_layout(renderer);
        }
    }
}

void __fastcall detour_atlas_sync_from_server(void* atlas, const void* nodes_vec, uint32_t respec, uint32_t total) {
    auto orig = g_orig_atlas_sync.load();
    if (orig) {
        orig(atlas, nodes_vec, respec, total);
    }
    if (!atlas || !nodes_vec ||
        !ptr_readable(atlas, kAtlasAllocatedEndOffset + sizeof(void*)) ||
        !ptr_readable(nodes_vec, 2 * sizeof(void*))) {
        return;
    }

    const uint16_t* srv_begin = *reinterpret_cast<const uint16_t* const*>(nodes_vec);
    const uint16_t* srv_end   = *reinterpret_cast<const uint16_t* const*>(static_cast<const uint8_t*>(nodes_vec) + sizeof(void*));
    const size_t srv_cnt = (srv_begin && srv_end && srv_end >= srv_begin) ? static_cast<size_t>(srv_end - srv_begin) : 0;
    {
        const auto* ab0 = static_cast<const uint8_t*>(atlas);
        const uint16_t* cb0 = *reinterpret_cast<const uint16_t* const*>(ab0 + kAtlasAllocatedBeginOffset);
        const uint16_t* ce0 = *reinterpret_cast<const uint16_t* const*>(ab0 + kAtlasAllocatedEndOffset);
        const size_t cur_cnt = (cb0 && ce0 && ce0 >= cb0) ? static_cast<size_t>(ce0 - cb0) : 0;
        logger_logf("DEBUG", "[ATLAS-CLUSTER] SyncFromServer atlas=%p srv_cnt=%zu cur_cnt=%zu total=%u main_psg=%p",
                    atlas, srv_cnt, cur_cnt, total, get_main_psg());
    }
    if (!srv_begin || !srv_end || srv_end < srv_begin || srv_cnt > 4096) {
        return;
    }

    auto alloc_fn   = g_fn_atlas_alloc_internal.load(std::memory_order_acquire);
    auto dealloc_fn = g_fn_atlas_dealloc_internal.load(std::memory_order_acquire);
    if (!alloc_fn || !dealloc_fn) {
        return;
    }

    try {
    const auto* ab = static_cast<const uint8_t*>(atlas);
    bool changed = false;

    // 1) Remove any currently allocated cluster nodes that the server no longer includes.
    {
        const uint16_t* cur_b = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedBeginOffset);
        const uint16_t* cur_e = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedEndOffset);
        std::vector<uint16_t> to_remove;
        if (cur_b && cur_e && cur_e >= cur_b) {
            for (const uint16_t* it = cur_b; it != cur_e; ++it) {
                if (!atlas_allocated_contains(srv_begin, srv_end, *it)) {
                    to_remove.push_back(*it);
                }
            }
        }
        for (uint16_t id : to_remove) {
            void* cnode = find_cluster_node_in_psg_graphs(get_main_psg(), id);
            NodeRef ref{};
            if (build_cluster_node_ref(cnode, id, ref)) {
                dealloc_fn(atlas, &ref);
                changed = true;
                logger_logf("DEBUG", "[ATLAS-CLUSTER] SyncFromServer deallocated cluster gid=%u", static_cast<unsigned>(id));
            }
        }
    }

    // 2) Allocate any server-sent cluster nodes that stock SyncFromServer skipped (not in static .psg).
    {
        const uint16_t* cur_b = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedBeginOffset);
        const uint16_t* cur_e = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedEndOffset);
        std::vector<uint16_t> missing;
        for (const uint16_t* it = srv_begin; it != srv_end; ++it) {
            if (!atlas_allocated_contains(cur_b, cur_e, *it)) {
                missing.push_back(*it);
            }
        }
        for (uint16_t id : missing) {
            void* cnode = find_cluster_node_in_psg_graphs(get_main_psg(), id);
            NodeRef ref{};
            if (build_cluster_node_ref(cnode, id, ref)) {
                alloc_fn(atlas, nullptr, &ref);
                changed = true;
                logger_logf("DEBUG", "[ATLAS-CLUSTER] SyncFromServer allocated cluster gid=%u", static_cast<unsigned>(id));
            } else {
                logger_logf("DEBUG", "[ATLAS-CLUSTER] SyncFromServer defer cluster gid=%u cnode=%p", static_cast<unsigned>(id), cnode);
                // ClusterGraph may not be built yet on cold relog; queue for replay on Build().
                std::lock_guard<std::mutex> lk(g_pending_mutex);
                bool already_queued = false;
                for (const auto& p : g_pending_cluster_allocs) {
                    if (p.atlas == atlas && p.id == id) {
                        already_queued = true;
                        break;
                    }
                }
                if (!already_queued && g_pending_cluster_allocs.size() < 256) {
                    g_pending_cluster_allocs.push_back({atlas, id});
                }
            }
        }
    }

    if (changed) {
        if (void* renderer = g_atlas_renderer.load(std::memory_order_acquire)) {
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
    if (!atlas || !ptr_readable(atlas, kAtlasAllocatedEndOffset + sizeof(void*))) {
        return orig(atlas);
    }
    auto* ab = static_cast<uint8_t*>(atlas);
    const uint16_t* orig_b = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedBeginOffset);
    const uint16_t* orig_e = *reinterpret_cast<const uint16_t* const*>(ab + kAtlasAllocatedEndOffset);
    if (!orig_b || !orig_e || orig_e <= orig_b) {
        return orig(atlas);
    }
    const ptrdiff_t count = orig_e - orig_b;
    if (count > 4096) {
        return orig(atlas);
    }
    try {
    void* main_psg = get_main_psg();
    std::vector<uint16_t> static_only;
    uint32_t cluster_count = 0;
    static_only.reserve(static_cast<size_t>(count));
    for (const uint16_t* it = orig_b; it != orig_e; ++it) {
        if (main_psg && find_cluster_node_in_psg_graphs(main_psg, *it) != nullptr) {
            ++cluster_count;
        } else {
            static_only.push_back(*it);
        }
    }
    if (cluster_count == 0) {
        return orig(atlas);
    }
    const uint16_t* tmp_b = static_only.empty() ? orig_b : static_only.data();
    const uint16_t* tmp_e = static_only.empty() ? orig_b : (static_only.data() + static_only.size());
    struct AtlasVecRestoreGuard {
        uint8_t*        ab_ptr;
        const uint16_t* b;
        const uint16_t* e;
        ~AtlasVecRestoreGuard() {
            *reinterpret_cast<const uint16_t**>(ab_ptr + kAtlasAllocatedBeginOffset) = b;
            *reinterpret_cast<const uint16_t**>(ab_ptr + kAtlasAllocatedEndOffset)   = e;
        }
    };
    uint32_t static_cost = 0;
    {
        AtlasVecRestoreGuard guard{ab, orig_b, orig_e};
        *reinterpret_cast<const uint16_t**>(ab + kAtlasAllocatedBeginOffset) = tmp_b;
        *reinterpret_cast<const uint16_t**>(ab + kAtlasAllocatedEndOffset)   = tmp_e;
        static_cost = orig(atlas);
    }
    const uint32_t unit_cost = static_only.empty() ? 0u : (static_cost / static_cast<uint32_t>(static_only.size()));
    return static_cost + cluster_count * unit_cost;
    } catch (...) {
        return orig(atlas);
    }
}

uint8_t __fastcall detour_atlas_can_refund(void* atlas, const NodeRef* ref) {
    auto orig = g_orig_atlas_can_refund.load();
    if (!orig) {
        return 0;
    }
    if (!ref || !ptr_readable(ref, sizeof(NodeRef)) || !ref->row) {
        return orig(atlas, ref);
    }
    if (!ptr_readable(atlas, kAtlasAllocatedEndOffset + sizeof(void*))) {
        return orig(atlas, ref);
    }

    const auto*     atlas_bytes = static_cast<const uint8_t*>(atlas);
    const uint16_t* alloc_begin = *reinterpret_cast<const uint16_t* const*>(atlas_bytes + kAtlasAllocatedBeginOffset);
    const uint16_t* alloc_end   = *reinterpret_cast<const uint16_t* const*>(atlas_bytes + kAtlasAllocatedEndOffset);

    try {
    // Case 1: Normal Atlas jewel socket -> refuse refund if an expanded cluster jewel is attached.
    if (ref->is_cluster == 0) {
        if (ptr_readable(ref->row, kPassiveRowIsJewelSocketOff + 1) &&
            *(ref->row + kPassiveRowIsJewelSocketOff) != 0) {
            void* socket_node = detour_atlas_find_node(atlas, ref->graph_id, 0, ref);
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
        return orig(atlas, ref);
    }

    // Case 2: Atlas cluster node -> validate connectivity within the cluster component.
    if (!atlas_allocated_contains(alloc_begin, alloc_end, ref->graph_id)) {
        return 0;
    }

    NodeRef lookup_ref = *ref;
    auto    get_neighbors = [atlas, &lookup_ref](uint16_t nid, std::vector<AtlasClusterNeighbor>& out) {
        lookup_ref.graph_id   = nid;
        lookup_ref.is_cluster = 1;
        void* n = detour_atlas_find_node(atlas, nid, 1, &lookup_ref);
        if (n) {
            collect_graph_node_neighbors(n, out);
        }
    };

    return atlas_can_refund_cluster_node(alloc_begin, alloc_end, ref->graph_id, get_neighbors) ? 1 : 0;
    } catch (...) {
        return 0;
    }
}

} // namespace
#endif // _WIN32

#if defined(_WIN32)
void uninstall_atlas_cluster_hooks_locked(HookEngine* hooks) noexcept {
    if (hooks) {
        for (nm_hook_handle_t h : g_atlas_handles) {
            (void)hooks->remove(h);
        }
    }
    g_atlas_handles.clear();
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
    g_vtable_atlas.store(0, std::memory_order_release);
    g_vtable_psg.store(0, std::memory_order_release);
    g_main_psg.store(nullptr, std::memory_order_release);
    g_active_atlas.store(nullptr, std::memory_order_release);
    g_atlas_renderer.store(nullptr, std::memory_order_release);
    g_atlas_attached_renderer.store(nullptr, std::memory_order_release);
    g_last_built_atlas_cg.store(nullptr, std::memory_order_release);
    {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        g_pending_cluster_allocs.clear();
    }
    g_installed.store(false, std::memory_order_release);
}
#endif

bool install_atlas_cluster_hooks(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    std::lock_guard<std::mutex> install_lk(g_install_mutex);
    if (g_installed.load(std::memory_order_acquire)) {
        return true;
    }
    if (build_id != NM_BUILD_3_29_3D_328228 || image_base == 0) {
        return false;
    }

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
    };

    // Fail-closed: verify ALL signatures before mutating a single byte.
    for (const auto& c : kChecks) {
        const uint64_t addr = image_base + c.rva;
        if (!ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 16) ||
            verify_memory_bytes(addr, c.bytes_hex) != NM_OK) {
            logger_logf("WARN", "[ATLAS-CLUSTER] SKIP: signature mismatch at %s (RVA 0x%llx)",
                        c.name, static_cast<unsigned long long>(c.rva));
            return false;
        }
    }

    g_vtable_atlas.store(image_base + kRvaVtableAtlas, std::memory_order_release);
    g_vtable_psg.store(image_base + kRvaVtablePsg, std::memory_order_release);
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

    auto arm = [&](uint64_t rva, const char* sig, void* detour, void** orig_slot) -> bool {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        if (hooks.install_inline(image_base + rva, sig, detour, orig_slot, &h) != NM_OK || h == NM_HOOK_INVALID) {
            return false;
        }
        g_atlas_handles.push_back(h);
        return true;
    };

    const bool hooks_ok =
        arm(kRvaGraphSetGraph,            kChecks[0].bytes_hex,  reinterpret_cast<void*>(&detour_graph_set_graph),              g_orig_graph_set_graph.slot()) &&
        arm(kRvaAtlasCtor,                kChecks[3].bytes_hex,  reinterpret_cast<void*>(&detour_atlas_ctor),                   g_orig_atlas_ctor.slot()) &&
        arm(kRvaPsgForEachClusterGraph,   kChecks[4].bytes_hex,  reinterpret_cast<void*>(&detour_psg_for_each_cluster_graph),   g_orig_for_each_cg.slot()) &&
        arm(kRvaPsgOnItemAdded,           kChecks[6].bytes_hex,  reinterpret_cast<void*>(&detour_psg_on_item_added),            g_orig_psg_item_added.slot()) &&
        arm(kRvaPsgOnItemRemoved,         kChecks[7].bytes_hex,  reinterpret_cast<void*>(&detour_psg_on_item_removed),          g_orig_psg_item_removed.slot()) &&
        arm(kRvaClusterGraphBuild,        kChecks[8].bytes_hex,  reinterpret_cast<void*>(&detour_cluster_graph_build),          g_orig_cg_build.slot()) &&
        arm(kRvaAtlasCanAllocate,         kChecks[10].bytes_hex, reinterpret_cast<void*>(&detour_atlas_can_allocate),           g_orig_atlas_can_alloc.slot()) &&
        arm(kRvaAtlasCanRefund,           kChecks[11].bytes_hex, reinterpret_cast<void*>(&detour_atlas_can_refund),             g_orig_atlas_can_refund.slot()) &&
        arm(kRvaAtlasFindNode,            kChecks[12].bytes_hex, reinterpret_cast<void*>(&detour_atlas_find_node),              g_orig_atlas_find_node.slot()) &&
        arm(kRvaAtlasSyncFromServer,      kChecks[13].bytes_hex, reinterpret_cast<void*>(&detour_atlas_sync_from_server),       g_orig_atlas_sync.slot()) &&
        arm(kRvaAtlasGetGoldRespecCost,   kChecks[14].bytes_hex, reinterpret_cast<void*>(&detour_atlas_get_gold_respec_cost),   g_orig_atlas_gold_respec.slot());

    if (!hooks_ok) {
        logger_logf("WARN", "[ATLAS-CLUSTER] Failed to arm one or more inline hooks; rolling back");
        uninstall_atlas_cluster_hooks_locked(&hooks);
        return false;
    }

    g_installed.store(true, std::memory_order_release);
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
    std::lock_guard<std::mutex> install_lk(g_install_mutex);
    uninstall_atlas_cluster_hooks_locked(hooks);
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
    const auto* ref = static_cast<const NodeRef*>(node_ref);
    if (!ptr_readable(ref, sizeof(NodeRef)) ||
        !ref->row || !ptr_readable(ref->row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
        return false;
    }
    const int32_t skill_type = *reinterpret_cast<const int32_t*>(ref->row + kPassiveRowSkillTypeOffset);
    if (skill_type != kPassiveSkillTypeAtlas) {
        return false;
    }
    void* atlas = get_active_atlas_graph();
    auto  fn    = g_fn_atlas_is_alloc.load(std::memory_order_acquire);
    if (atlas && fn) {
        out_allocated = fn(atlas, ref);
        return true;
    }
    out_allocated = 0;
    return true;
#else
    (void)node_ref;
    return false;
#endif
}

} // namespace nativemods
