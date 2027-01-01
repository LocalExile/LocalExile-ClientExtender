#include "atlas_cluster_jewels.hpp"

#include "address_table.hpp"
#include "hook_engine.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstring>
#include <limits>
#include <mutex>
#include <queue>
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

    constexpr size_t kMaxClusterComponent = 4096;
    while (!explore.empty()) {
        const uint16_t cur = explore.front();
        explore.pop();
        neighbors.clear();
        if (!get_neighbors(cur, neighbors)) return false;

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
        if (!get_neighbors(cur, neighbors)) return false;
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
        neighbors.clear();
        bool adj_root = false;
        if (!get_neighbors(id, neighbors, adj_root)) return false;
        if (id != target_id && adj_root && reached.insert(id).second) {
            bfs.push(id);
        }
    }

    while (!bfs.empty()) {
        const uint16_t cur = bfs.front();
        bfs.pop();
        neighbors.clear();
        bool adj_root = false;
        if (!get_neighbors(cur, neighbors, adj_root)) return false;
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

namespace {

// Thread-safe generic registration tables (empty by default; no hardcoded mod content).
std::mutex                                             g_reg_mutex;
std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> g_also_grant_pairs;
std::vector<AtlasEmptyNodeRewriteRule>                 g_empty_node_rewrites;
std::vector<uint32_t>                                  g_marker_stat_stack;
std::atomic<uint32_t>                                  g_atlas_jewel_marker_stat_id{kAtlasJewelMarkerStatId};

bool utf8_to_wstring_bounded(const char* src, size_t max_chars, std::wstring& out) noexcept {
    out.clear();
    if (!src || src[0] == '\0') {
        return false;
    }
    try {
        const auto* p = reinterpret_cast<const unsigned char*>(src);
        size_t utf16_units = 0;
        while (*p != 0) {
            if (utf16_units >= max_chars) {
                out.clear();
                return false;
            }
            uint32_t cp = 0;
            const unsigned char c0 = *p++;
            if (c0 < 0x80u) {
                cp = c0;
            } else if ((c0 & 0xE0u) == 0xC0u) {
                const unsigned char c1 = *p++;
                if ((c1 & 0xC0u) != 0x80u) { out.clear(); return false; }
                cp = ((c0 & 0x1Fu) << 6) | (c1 & 0x3Fu);
                if (cp < 0x80u) { out.clear(); return false; }
            } else if ((c0 & 0xF0u) == 0xE0u) {
                const unsigned char c1 = *p++;
                if ((c1 & 0xC0u) != 0x80u) { out.clear(); return false; }
                const unsigned char c2 = *p++;
                if ((c2 & 0xC0u) != 0x80u) { out.clear(); return false; }
                cp = ((c0 & 0x0Fu) << 12) | ((c1 & 0x3Fu) << 6) | (c2 & 0x3Fu);
                if (cp < 0x800u || (cp >= 0xD800u && cp <= 0xDFFFu)) { out.clear(); return false; }
            } else if ((c0 & 0xF8u) == 0xF0u) {
                const unsigned char c1 = *p++;
                if ((c1 & 0xC0u) != 0x80u) { out.clear(); return false; }
                const unsigned char c2 = *p++;
                if ((c2 & 0xC0u) != 0x80u) { out.clear(); return false; }
                const unsigned char c3 = *p++;
                if ((c3 & 0xC0u) != 0x80u) { out.clear(); return false; }
                cp = ((c0 & 0x07u) << 18) | ((c1 & 0x3Fu) << 12) | ((c2 & 0x3Fu) << 6) | (c3 & 0x3Fu);
                if (cp < 0x10000u || cp > 0x10FFFFu) { out.clear(); return false; }
            } else {
                out.clear();
                return false;
            }
            const size_t code_units = (cp > 0xFFFFu) ? 2u : 1u;
            if (code_units > max_chars - utf16_units) {
                out.clear();
                return false;
            }
            utf16_units += code_units;
#if defined(_WIN32)
            if (cp <= 0xFFFFu) {
                out.push_back(static_cast<wchar_t>(cp));
            } else {
                const uint32_t v = cp - 0x10000u;
                out.push_back(static_cast<wchar_t>(0xD800u + (v >> 10)));
                out.push_back(static_cast<wchar_t>(0xDC00u + (v & 0x3FFu)));
            }
#else
            out.push_back(static_cast<wchar_t>(cp));
#endif
        }
        return !out.empty();
    } catch (...) {
        out.clear();
        return false;
    }
}

} // namespace

// Deterministic ordered last-writer-wins registration (matching Core LE#2579 unbounded semantics):
// re-registering an existing reused_stat_id moves it to the back of the list.
// Copy-on-write snapshot so readers take only a shared_ptr copy under g_reg_mutex (zero allocation under lock).
nm_status_t atlas_cluster_register_also_grant(uint32_t reused_stat_id, uint32_t target_stat_id) noexcept {
    if (reused_stat_id == 0u || target_stat_id == 0u || reused_stat_id == target_stat_id) {
        return NM_ERR_INVALID_ARG;
    }
    std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> retired;
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        auto next = g_also_grant_pairs
            ? std::make_shared<std::vector<AtlasAlsoGrantPair>>(*g_also_grant_pairs)
            : std::make_shared<std::vector<AtlasAlsoGrantPair>>();
        auto it = std::find_if(next->begin(), next->end(),
                               [&](const AtlasAlsoGrantPair& p) { return p.reused_stat_id == reused_stat_id; });
        if (it != next->end()) {
            next->erase(it);
        }
        next->push_back({reused_stat_id, target_stat_id});
        retired = std::move(g_also_grant_pairs);
        g_also_grant_pairs = std::move(next);
        return NM_OK;
    } catch (const std::bad_alloc&) {
        return NM_ERR_ALLOC_FAILED;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

void atlas_cluster_clear_also_grants() noexcept {
    std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> retired;
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    retired = std::move(g_also_grant_pairs);
}

std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> atlas_cluster_snapshot_also_grant_pairs() noexcept {
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    return g_also_grant_pairs;
}

size_t atlas_cluster_copy_also_grant_pairs(std::vector<AtlasAlsoGrantPair>& out_pairs) noexcept {
    out_pairs.clear();
    auto snap = atlas_cluster_snapshot_also_grant_pairs();
    if (!snap || snap->empty()) {
        return 0;
    }
    try {
        out_pairs = *snap;
        return out_pairs.size();
    } catch (...) {
        out_pairs.clear();
        return 0;
    }
}

size_t atlas_cluster_also_grant_count() noexcept {
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    return g_also_grant_pairs ? g_also_grant_pairs->size() : 0u;
}

nm_status_t atlas_cluster_register_empty_node_rewrite(
    const char* source_prefix_utf8,
    const char* target_node_id_utf8) noexcept {
    std::wstring source_prefix;
    std::wstring target_id;
    if (!utf8_to_wstring_bounded(source_prefix_utf8, kMaxAtlasNodeIdChars, source_prefix) ||
        !utf8_to_wstring_bounded(target_node_id_utf8, kMaxAtlasNodeIdChars, target_id)) {
        return NM_ERR_INVALID_ARG;
    }
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        for (auto& rule : g_empty_node_rewrites) {
            if (rule.source_prefix == source_prefix) {
                rule.target_id = std::move(target_id);
                return NM_OK;
            }
        }
        if (g_empty_node_rewrites.size() >= kMaxAtlasEmptyNodeRewrites) {
            return NM_ERR_QUEUE_FULL;
        }
        g_empty_node_rewrites.push_back({std::move(source_prefix), std::move(target_id)});
        return NM_OK;
    } catch (...) {
        return NM_ERR_ALLOC_FAILED;
    }
}

void atlas_cluster_clear_empty_node_rewrites() noexcept {
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    g_empty_node_rewrites.clear();
}

size_t atlas_cluster_copy_empty_node_rewrites(std::vector<AtlasEmptyNodeRewriteRule>& out_rules) noexcept {
    out_rules.clear();
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        out_rules = g_empty_node_rewrites;
        return out_rules.size();
    } catch (...) {
        out_rules.clear();
        return 0;
    }
}

size_t atlas_cluster_empty_node_rewrite_count() noexcept {
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    return g_empty_node_rewrites.size();
}

static bool match_empty_node_rewrite_unlocked(
    const std::vector<AtlasEmptyNodeRewriteRule>& rules,
    const wchar_t*                                node_id,
    size_t                                        available_chars,
    size_t&                                       out_best_idx) noexcept {
    out_best_idx = rules.size();
    if (!node_id || available_chars == 0) {
        return false;
    }
    size_t best_len = 0;
    for (size_t i = 0; i < rules.size(); ++i) {
        const size_t len = rules[i].source_prefix.size();
        if (len == 0 || len > available_chars || len <= best_len) {
            continue;
        }
        if (std::wcsncmp(node_id, rules[i].source_prefix.c_str(), len) == 0) {
            best_len     = len;
            out_best_idx = i;
        }
    }
    return out_best_idx < rules.size();
}

bool atlas_cluster_match_empty_node_rewrite(
    const wchar_t* node_id,
    size_t         available_chars,
    std::wstring&  out_target_id) noexcept {
    out_target_id.clear();
    if (!node_id || available_chars == 0) {
        return false;
    }
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        size_t best_idx = 0;
        if (!match_empty_node_rewrite_unlocked(g_empty_node_rewrites, node_id, available_chars, best_idx)) {
            return false;
        }
        out_target_id = g_empty_node_rewrites[best_idx].target_id;
        return true;
    } catch (...) {
        out_target_id.clear();
        return false;
    }
}

bool atlas_cluster_set_marker_stat_id(uint32_t stat_id) noexcept {
    // Match Core LE#2579 SetMarkerStatId(owner, statId): 0 is a no-op; non-zero pushes/moves to top of stack.
    if (stat_id == 0u) {
        return true;
    }
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        auto it = std::find(g_marker_stat_stack.begin(), g_marker_stat_stack.end(), stat_id);
        if (it != g_marker_stat_stack.end()) {
            g_marker_stat_stack.erase(it);
        }
        g_marker_stat_stack.push_back(stat_id);
        g_atlas_jewel_marker_stat_id.store(stat_id, std::memory_order_release);
        return true;
    } catch (...) {
        return false;
    }
}

void atlas_cluster_remove_marker_stat_id(uint32_t stat_id) noexcept {
    if (stat_id == 0u) {
        return;
    }
    std::lock_guard<std::mutex> lock(g_reg_mutex);
    auto it = std::find(g_marker_stat_stack.begin(), g_marker_stat_stack.end(), stat_id);
    if (it != g_marker_stat_stack.end()) {
        g_marker_stat_stack.erase(it);
    }
    const uint32_t active = g_marker_stat_stack.empty() ? kAtlasJewelMarkerStatId : g_marker_stat_stack.back();
    g_atlas_jewel_marker_stat_id.store(active, std::memory_order_release);
}

uint32_t atlas_cluster_get_marker_stat_id() noexcept {
    return g_atlas_jewel_marker_stat_id.load(std::memory_order_acquire);
}

size_t atlas_cluster_copy_marker_stat_ids(std::vector<uint32_t>& out_ids) noexcept {
    try {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        out_ids = g_marker_stat_stack;
        return out_ids.size();
    } catch (...) {
        out_ids.clear();
        return 0;
    }
}

void atlas_cluster_reset_registrations() noexcept {
    std::shared_ptr<const std::vector<AtlasAlsoGrantPair>> retired_also_grants;
    {
        std::lock_guard<std::mutex> lock(g_reg_mutex);
        retired_also_grants = std::move(g_also_grant_pairs);
        g_empty_node_rewrites.clear();
        g_marker_stat_stack.clear();
        g_atlas_jewel_marker_stat_id.store(kAtlasJewelMarkerStatId, std::memory_order_release);
    }
}

bool atlas_cluster_filter_matches_view(const void* cg_owner_psg, const void* view_psg) noexcept {
    return cg_owner_psg != nullptr && view_psg != nullptr && cg_owner_psg == view_psg;
}

#if defined(_WIN32)
namespace {

// Verified 3.29.3d (build 328228) RVAs (ImageBase 0x140000000).
constexpr uint64_t kRvaGraphSetGraph           = 0x009955c0;
constexpr uint64_t kRvaGraphSetGraphWithNode   = 0x009956d0;
constexpr uint64_t kRvaGraphRebuildEdges       = 0x00996790;
constexpr uint64_t kRvaGraphAddClusterGraph    = 0x00996970;
constexpr uint64_t kRvaGraphRemoveClusterGraph = 0x00996cc0;
constexpr uint64_t kRvaAtlasDtor               = 0x01ef2ed0;
constexpr uint64_t kRvaPsgDtor                 = 0x01ef8e00;
constexpr uint64_t kRvaAtlasCtor               = 0x01ef2b50;
constexpr uint64_t kRvaPsgForEachClusterGraph  = 0x01efe2b0;
constexpr uint64_t kRvaPsgFindNode             = 0x01efe330;
constexpr uint64_t kRvaPsgOnItemAdded          = 0x01f01440;
constexpr uint64_t kRvaPsgOnItemRemoved        = 0x01f014f0;
constexpr uint64_t kRvaClusterGraphBuild       = 0x01f16a00;
// Inside ClusterGraphBuild: `44 39 65 c0 74 38` skips loading Mastery_PassiveSkillsKey when Size == 0 (Small).
// NOPing `74 38` lets Small Atlas Cluster themes (all 17 populated) render center category icons; stock Small themes have NULL mastery.
constexpr uint64_t kRvaClusterGraphBuildSmallMasterySkip = 0x01f1720b;
constexpr uint64_t kRvaPassiveSkillsFindById   = 0x0222f300;
constexpr uint64_t kRvaAtlasGetNodeStats       = 0x01ef5500;
constexpr uint64_t kRvaPsgGetNodeStats         = 0x01efee40;
constexpr uint64_t kRvaNodeModsMapFind         = 0x01f1c3c0;
constexpr uint64_t kRvaClusterGraphApplySmallPassiveMods = 0x01f18740;
constexpr uint64_t kRvaClusterGraphCollectAlsoGrant = 0x01f18a00;
constexpr uint64_t kRvaStatContainerAdd        = 0x0242e350;
constexpr uint64_t kRvaPsgFindParentClusterGraph = 0x01efe560;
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
constexpr uint64_t kRvaGetGroupBgArt           = 0x009e6ec0;
constexpr uint64_t kRvaGetNodeAllocVideo       = 0x009a8c00;
constexpr uint64_t kRvaGetNodeAllocSounds      = 0x009a8ed0;
constexpr uint64_t kRvaClearStaggeredAnims     = 0x00982bf0;
constexpr uint64_t kRvaPsgGetRefundSubtree     = 0x01f034e0;
constexpr uint64_t kRvaUiRefundSubtreePc       = 0x00305a80;
constexpr uint64_t kRvaUiRefundSubtreeConsole  = 0x003061d0;
constexpr uint64_t kRvaCanPlaceItem            = 0x01d65f80;
constexpr uint64_t kRvaInvLookupById           = 0x01d65830;
constexpr uint64_t kRvaAssignPassiveJewelSlots = 0x00307dd0;
constexpr uint64_t kRvaLookupPassiveJewelSlot  = 0x0225b3e0;
constexpr uint64_t kRvaGetBaseComponent        = 0x00140f90;
constexpr uint64_t kRvaGetModsComponent        = 0x0013fb60;
constexpr uint64_t kRvaGetLocalStats           = 0x00309200;
constexpr uint64_t kRvaModsEnsureDeserialised  = 0x021e82a0;
constexpr uint64_t kRvaModsRefreshStats        = 0x02205b40;
constexpr uint64_t kRvaBaseGetItemClass        = 0x023bf520;
constexpr uint64_t kRvaEntityGetObjectType     = 0x001297c0;
constexpr uint64_t kRvaResourceMgrInstance     = 0x021d6540;
constexpr uint64_t kRvaGetExpansionJewelsTable = 0x016f1a70;
constexpr uint64_t kRvaGetExpansionSkillsTable = 0x00e1f2e0;
constexpr uint64_t kRvaExpansionJewelsFind     = 0x00833450;
constexpr uint64_t kRvaGraphDrawEdge           = 0x0099b390;
constexpr uint64_t kRvaRendererFindNodeUI      = 0x0098d470;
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
constexpr size_t kGraphRendererEdgesBeginOffset= 0x1378;
constexpr size_t kGraphRendererEdgesEndOffset  = 0x1380;
constexpr size_t kGraphRendererEdgeStride      = 0x78;
constexpr size_t kGraphRendererDirtyEdgesOffset= 0x15fc;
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
constexpr size_t kAtlasRespecPointsOffset      = 0x468;
constexpr size_t kAtlasBonusPointsOffset       = 0x46c;
constexpr size_t kAtlasTotalPointsOffset       = 0x470;
constexpr size_t kPsgRefundPointsOffset        = 0x270;
constexpr size_t kUiRefundIgsOffset            = 0x2e0;
constexpr size_t kUiRefundSlotHolderOffset     = 0x758;
constexpr size_t kUiRefundSlotIndexOffset      = 0x680;
constexpr size_t kClusterGraphOwnerOffset      = 0x68;
constexpr size_t kClusterGraphFailedOffset     = 0x79;
constexpr size_t kGraphNodeRowRefOffset        = 0x08;
constexpr size_t kGraphNodeInBeginOffset       = 0x40;
constexpr size_t kGraphNodeInEndOffset         = 0x48;
constexpr size_t kGraphNodeOutBeginOffset      = 0x58;
constexpr size_t kGraphNodeOutEndOffset        = 0x60;
constexpr size_t kGraphNodeClusterIndexOffset  = 0x90;
constexpr size_t kPassiveRowGraphIdOffset      = 0x30;
constexpr size_t kPassiveRowIsKeystoneOff      = 0x4a;
constexpr size_t kPassiveRowIsJewelSocketOff   = 0x65;
constexpr size_t kPassiveRowRespecMultOffset   = 0xb2;
constexpr size_t kPassiveRowHasRespecMultOff   = 0xb6;
constexpr size_t kPassiveRowSkillTypeOffset    = 0xb8;
constexpr size_t kPsgNodeModsMapOffset         = 0x228;
constexpr size_t kInvSlotTypeOffset            = 0x140;
constexpr size_t kBaseStaticBaseItemTypeOffset = 0x68;
constexpr size_t kModsDeserialisedFlagOffset   = 0x2e2;
constexpr size_t kModsStatsBlockOffset         = 0x38;
constexpr size_t kStatsIfaceOffset             = 0x18;
constexpr size_t kIntrusiveRefCountOffset      = 0x3c;
constexpr size_t kSharedPtrStrongCountOffset   = 0x08;
constexpr size_t kSharedPtrWeakCountOffset     = 0x0c;
constexpr size_t kDatTableRowsVecOffset        = 0x28;
constexpr size_t kExpansionSkillsRowStride     = 0x40;
constexpr size_t kUiNodeRowSlotOffset          = 0x298; // PassiveSkillNodeUI -> {?, PassiveSkills*, dat_ref*}
constexpr size_t kGoldRespecUnitCostOffset     = 0x74;
constexpr size_t kMaxAllocatedNodes            = 16384;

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
using GraphSetGraphWithNodeFn   = void(__fastcall*)(void* renderer, void* graph, void* node_ref, uint8_t forward_flag, uint64_t arg5);
using GraphRebuildEdgesFn       = void(__fastcall*)(void* renderer, void* graph);
using GraphAddClusterGraphFn    = void(__fastcall*)(void* renderer, void* graph, void* cg, uint8_t animate);
using GraphRemoveClusterGraphFn = void(__fastcall*)(void* renderer, void* graph, void* cg);
using GraphRefreshLayoutFn      = void(__fastcall*)(void* renderer, float zoom, uint8_t force, uint8_t flag);
using GraphDtorFn               = void*(__fastcall*)(void*, uint32_t);
using AtlasCtorFn               = void*(__fastcall*)(void* self, void* a2, void* a3, void* a4);
using PsgIsAllocatedFn          = uint8_t(__fastcall*)(void* psg, const NodeRef* ref);
using PsgForEachClusterGraphFn  = void(__fastcall*)(void* psg, void* std_fn);
using PsgFindNodeFn             = void*(__fastcall*)(void* psg, uint16_t id, uint8_t is_cluster, const NodeRef* ref);
using PsgOnItemEventFn          = void(__fastcall*)(void* observer, void* inv, void* item, const uint32_t* slot);
using ClusterGraphBuildFn       = uint8_t(__fastcall*)(void* cg);
using PassiveSkillsFindByIdFn   = void*(__fastcall*)(void* id_map, void** out_iter, const void* wsv);
using AtlasGetNodeStatsFn = void(__fastcall*)(void* atlas_psg, void* node_key, void* out_stats);
using PsgGetNodeStatsFn   = void(__fastcall*)(void* main_psg, void* node_key, void* out_stats);
using NodeModsMapFindFn   = void*(__fastcall*)(void* map_ptr, void** out_iter, void* node_key);
using ClusterGraphApplySmallPassiveModsFn = void(__fastcall*)(void* cg, uint8_t notify);
using ClusterGraphCollectAlsoGrantFn = void(__fastcall*)(void* cg, void* out_stats, void* local_stats);
using StatContainerAddFn        = void(__fastcall*)(void* stats, uint32_t stat_id_1based, int32_t value);
using AtlasIsAllocatedFn        = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref);
using AtlasCanAllocateFn        = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref, uint8_t ignore_alloc);
using AtlasCanRefundFn          = uint8_t(__fastcall*)(void* atlas, const NodeRef* ref);
using AtlasFindNodeFn           = void*(__fastcall*)(void* atlas, uint16_t id, uint8_t is_cluster, const NodeRef* ref);
using AtlasSyncFromServerFn     = void(__fastcall*)(void* atlas, const void* nodes_vec, uint32_t respec, uint32_t total);
using AtlasGetGoldRespecCostFn  = uint32_t(__fastcall*)(void* atlas);
using AtlasAllocateInternalFn   = void(__fastcall*)(void* atlas, void* unused_rdx, const NodeRef* ref);
using AtlasDeallocateInternalFn = void(__fastcall*)(void* atlas, const NodeRef* ref);
using GetClusterNodeIdFn        = int32_t(__fastcall*)(void* graph_node);
struct NodeAllocVideoResult {
    uint8_t        enabled;  // +0x00
    uint8_t        pad[3];   // +0x01
    float          width;    // +0x04
    float          height;   // +0x08
    uint32_t       pad2;     // +0x0C
    const wchar_t* path;     // +0x10
    uint64_t       path_len; // +0x18
};
static_assert(sizeof(NodeAllocVideoResult) == 0x20);

using PsgFindParentClusterGraphFn = void*(__fastcall*)(void* psg, const void* jewel_slot_ref);
using GetGoldRespecConfigFn     = const uint8_t*(__fastcall*)();
using GetGroupBgArtFn           = void*(__fastcall*)(void* out, const uint8_t* art, int size, uint8_t is_cluster);
using GetNodeAllocVideoFn       = void*(__fastcall*)(void* ui_node, void* out_video);
using GetNodeAllocSoundsFn      = void*(__fastcall*)(void* ui_node, void* out_sounds);
using ClearStaggeredAnimsFn     = void(__fastcall*)(void* queue);
using PsgGetRefundSubtreeFn     = AtlasRefundSubtreeResult*(__fastcall*)(void* main_psg, AtlasRefundSubtreeResult* out, uint32_t slot_index);
using UiRefundSubtreePcFn       = void(__fastcall*)(void* ui_self, uint32_t a2, uint16_t a3);
using UiRefundSubtreeConsoleFn  = void(__fastcall*)(void* ui_self, uint32_t a2);
using CanPlaceItemFn            = uint8_t(__fastcall*)(
    void*     inv_set,
    void*     item,
    uint32_t  inv_id,
    uint32_t  x,
    uint32_t  y,
    uint32_t* out_replace_id,
    uint32_t* out_flags,
    uint8_t   flag_a,
    uint32_t  flag_b,
    uint8_t   flag_c);
using InvLookupByIdFn           = void*(__fastcall*)(void* inv_set, void* out_sp, uint32_t inv_id);
using AssignDatTableFn          = void**(__fastcall*)(void** out_table_ptr);
using LookupDatRowByU32Fn       = void**(__fastcall*)(void** out_row_ref, uint32_t index, void** table_ptr);
using EntityGetComponentFn      = void*(__fastcall*)(void* entity);
using ModsEnsureDeserialisedFn  = void(__fastcall*)(void* mods);
using ModsRefreshStatsFn        = void(__fastcall*)(void* stats_block);
using BaseGetItemClassFn        = uint32_t(__fastcall*)(void* row_ref);
using EntityGetObjectTypeFn     = void*(__fastcall*)(void* entity_plus8);
using ResourceMgrInstanceFn     = void*(__fastcall*)();
using GetDatTableByViewFn       = void*(__fastcall*)(void* res_mgr, void* view1, void* view2);
using HashMapFindFn             = void**(__fastcall*)(void* map, void** out_iter, void* key);
using ModsGetStatFn             = int32_t(__fastcall*)(void* stats_iface, uint32_t stat_id);
using GraphDrawEdgeFn           = void(__fastcall*)(void* renderer, void* draw_ctx, const void* edge);
using RendererFindNodeUIFn      = void*(__fastcall*)(void* renderer, const NodeRef* ref, uint8_t a3, uint8_t a4);

struct DatStringView {
    const wchar_t* ptr;
    size_t         len;
};

struct IntrusiveRefPair {
    void* ptr;
    void* ctrl;
};

HookOriginal<GraphSetGraphFn>          g_orig_graph_set_graph;
HookOriginal<GraphSetGraphWithNodeFn>  g_orig_graph_set_graph_with_node;
HookOriginal<GraphAddClusterGraphFn>   g_orig_graph_add_cg;
HookOriginal<GraphRemoveClusterGraphFn> g_orig_graph_remove_cg;
HookOriginal<GraphDtorFn>              g_orig_atlas_dtor, g_orig_psg_dtor;
HookOriginal<AtlasCtorFn>              g_orig_atlas_ctor;
HookOriginal<PsgForEachClusterGraphFn> g_orig_for_each_cg;
HookOriginal<PsgOnItemEventFn>         g_orig_psg_item_added;
HookOriginal<PsgOnItemEventFn>         g_orig_psg_item_removed;
HookOriginal<ClusterGraphBuildFn>      g_orig_cg_build;
HookOriginal<AtlasGetNodeStatsFn>       g_orig_atlas_get_node_stats;
std::atomic<PsgGetNodeStatsFn>         g_fn_psg_get_node_stats{nullptr};
std::atomic<NodeModsMapFindFn>         g_fn_node_mods_map_find{nullptr};
HookOriginal<ClusterGraphApplySmallPassiveModsFn> g_orig_cg_apply_small_mods;
HookOriginal<ClusterGraphCollectAlsoGrantFn> g_orig_cg_collect_also_grant;
std::atomic<StatContainerAddFn>        g_fn_stat_container_add{nullptr};
HookOriginal<PsgFindParentClusterGraphFn> g_orig_psg_find_parent_cg;
HookOriginal<AtlasCanAllocateFn>       g_orig_atlas_can_alloc;
HookOriginal<AtlasCanRefundFn>         g_orig_atlas_can_refund;
HookOriginal<AtlasFindNodeFn>          g_orig_atlas_find_node;
HookOriginal<AtlasSyncFromServerFn>    g_orig_atlas_sync;
HookOriginal<AtlasGetGoldRespecCostFn> g_orig_atlas_gold_respec;
HookOriginal<GetGroupBgArtFn>          g_orig_get_group_bg_art;
HookOriginal<GetNodeAllocVideoFn>      g_orig_get_node_alloc_video;
HookOriginal<GetNodeAllocSoundsFn>     g_orig_get_node_alloc_sounds;
HookOriginal<ClearStaggeredAnimsFn>    g_orig_clear_staggered_anims;
HookOriginal<PsgGetRefundSubtreeFn>    g_orig_psg_get_refund_subtree;
HookOriginal<UiRefundSubtreePcFn>      g_orig_ui_refund_subtree_pc;
HookOriginal<UiRefundSubtreeConsoleFn> g_orig_ui_refund_subtree_console;
HookOriginal<CanPlaceItemFn>           g_orig_can_place_item;
HookOriginal<GraphDrawEdgeFn>          g_orig_graph_draw_edge;

std::atomic<InvLookupByIdFn>           g_fn_inv_lookup_by_id{nullptr};
std::atomic<RendererFindNodeUIFn>      g_fn_renderer_find_node_ui{nullptr};
std::atomic<AssignDatTableFn>          g_fn_assign_passive_jewel_slots{nullptr};
std::atomic<LookupDatRowByU32Fn>       g_fn_lookup_passive_jewel_slot{nullptr};
std::atomic<EntityGetComponentFn>      g_fn_get_base_component{nullptr};
std::atomic<EntityGetComponentFn>      g_fn_get_mods_component{nullptr};
std::atomic<EntityGetComponentFn>      g_fn_get_local_stats{nullptr};
std::atomic<ModsEnsureDeserialisedFn>  g_fn_mods_ensure_deserialised{nullptr};
std::atomic<ModsRefreshStatsFn>        g_fn_mods_refresh_stats{nullptr};
std::atomic<BaseGetItemClassFn>        g_fn_base_get_item_class{nullptr};
std::atomic<EntityGetObjectTypeFn>     g_fn_entity_get_object_type{nullptr};
std::atomic<ResourceMgrInstanceFn>     g_fn_resource_mgr_instance{nullptr};
std::atomic<GetDatTableByViewFn>       g_fn_get_expansion_jewels_table{nullptr};
std::atomic<GetDatTableByViewFn>       g_fn_get_expansion_skills_table{nullptr};
std::atomic<HashMapFindFn>             g_fn_expansion_jewels_find{nullptr};

std::atomic<GraphRebuildEdgesFn>       g_fn_graph_rebuild_edges{nullptr};
std::atomic<PsgFindNodeFn>             g_fn_psg_find_node{nullptr};
std::atomic<uint64_t>                  g_can_place_diag_key{0};
std::atomic<uint32_t>                  g_can_place_diag_count{0};
std::atomic<uint32_t>                  g_can_place_reject_count{0};
std::atomic<uint64_t>                  g_draw_edge_skip_key{0};
std::atomic<uint32_t>                  g_draw_edge_skip_count{0};
std::atomic<AtlasIsAllocatedFn>        g_fn_atlas_is_alloc{nullptr};
std::atomic<AtlasAllocateInternalFn>   g_fn_atlas_alloc_internal{nullptr};
std::atomic<AtlasDeallocateInternalFn> g_fn_atlas_dealloc_internal{nullptr};
std::atomic<GetClusterNodeIdFn>        g_fn_get_cluster_node_id{nullptr};
std::atomic<PassiveSkillsFindByIdFn>   g_fn_passive_skills_find_by_id{nullptr};
std::atomic<GetGoldRespecConfigFn>     g_fn_get_gold_respec_config{nullptr};
std::atomic<uint64_t>                  g_vtable_atlas{0};
std::atomic<uint64_t>                  g_vtable_psg{0};
std::atomic<uint64_t>                  g_vt_pc_rem{0};
std::atomic<uint64_t>                  g_vt_pc_add{0};
std::atomic<uint64_t>                  g_vt_console_rem{0};
std::atomic<uint64_t>                  g_vt_console_add{0};
std::atomic<NotifyUnspentPointsFn>     g_notify_unspent_points{nullptr};
AtlasBindingState                      g_binding;
thread_local void*                     g_last_built_atlas_cg = nullptr;
std::atomic<uint64_t>                  g_renderer_skip_vtable{0}; // host setting; survives a hook reset

std::mutex g_pending_mutex;
AtlasPendingSync g_pending;

void unbind_atlas_renderer(
    bool  allow_clone_fallback,
    void* expected_atlas    = nullptr,
    void* expected_psg      = nullptr,
    void* expected_renderer = nullptr) noexcept;

void retire_atlas(void* atlas) noexcept {
    {
        std::lock_guard<std::mutex> lock(g_pending_mutex);
        g_pending.retire(atlas);
    }
    if (g_binding.retire_atlas(atlas)) {
        g_last_built_atlas_cg = nullptr;
    }
}

HookBatch<29> g_hooks;

// Invariant: inline detours construct ActiveCallGuard unconditionally because HookEngine's
// patch_prologue/uninstall waits for g_hooks.active == 0 (drain semantics). External entry
// points (area_loading_enter, observe_main_psg, try_redirect_is_allocated) gate on g_hooks.ready().
struct ActiveCallGuard {
    ActiveCallGuard() noexcept { g_hooks.active.fetch_add(1, std::memory_order_acq_rel); }
    ~ActiveCallGuard() noexcept { g_hooks.active.fetch_sub(1, std::memory_order_release); }
};

struct ScopedBoolFlag {
    bool& flag;
    bool prev;
    explicit ScopedBoolFlag(bool& f, bool value = true) noexcept : flag(f), prev(f) {
        if (value) flag = true;
    }
    ~ScopedBoolFlag() noexcept { flag = prev; }
};

thread_local bool g_replacing_atlas_clone = false;

void* __fastcall detour_get_group_bg_art(void* out, const uint8_t* art, int size, uint8_t is_cluster) {
    ActiveCallGuard guard;
    auto orig = g_orig_get_group_bg_art.load();
    if (!orig) {
        return out;
    }
    void* ret = orig(out, art, size, is_cluster);
    if (ret != nullptr && atlas_should_flip_cluster_group_bg(is_cluster, size)) {
        // Draw both the top half and vertically flipped bottom half of the cluster medallion on Atlas.
        guarded_access([&] {
            auto* flip_flag = reinterpret_cast<uint8_t*>(ret) + 8;
            if (ptr_writable(flip_flag, 1)) {
                *flip_flag = 1;
            }
        });
    }
    return ret;
}

void* __fastcall detour_atlas_dtor(void* self, uint32_t flags) {
    ActiveCallGuard guard;
    const AtlasBindingSnapshot snap = g_binding.snapshot();
    const bool skip_clone_unbind = g_replacing_atlas_clone && self != snap.active_atlas;
    if (!skip_clone_unbind && atlas_should_unbind_on_dtor(self, snap)) {
        void* expected_atlas = (self == snap.active_atlas) ? self : nullptr;
        if (expected_atlas || snap.atlas_renderer) {
            unbind_atlas_renderer(true, expected_atlas, nullptr, snap.atlas_renderer);
        }
    }
    retire_atlas(self);
    auto orig = g_orig_atlas_dtor.load();
    return orig ? orig(self, flags) : self;
}

void* __fastcall detour_psg_dtor(void* self, uint32_t flags) {
    ActiveCallGuard guard;
    if (self && self == g_binding.snapshot().main_psg) {
        // On ~PassiveSkillGraph (relog/exit teardown), the renderer's node map at +0x1438 may
        // already be torn down; clearing the binding avoids calling Graph_RemoveClusterGraph
        // against a dying UI state (0x996D40 AV).
        g_binding.clear_if_owner(nullptr, self, nullptr);
    }
    if (g_binding.clear_main_psg_if(self)) retire_atlas(nullptr);
    auto orig = g_orig_psg_dtor.load();
    return orig ? orig(self, flags) : self;
}

bool ptr_readable_uncached(const void* ptr, size_t bytes,
                           uintptr_t* out_lo = nullptr, uintptr_t* out_hi = nullptr) noexcept {
    if (!ptr || bytes == 0) return false;
#if defined(_WIN32)
    uintptr_t start = reinterpret_cast<uintptr_t>(ptr);
    const uintptr_t end = start + bytes;
    if (end < start) return false;
    uintptr_t last_lo = 0;
    uintptr_t last_hi = 0;
    while (start < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (VirtualQuery(reinterpret_cast<const void*>(start), &mbi, sizeof(mbi)) == 0) return false;
        if (mbi.State != MEM_COMMIT || (mbi.Protect & PAGE_GUARD) != 0) return false;
        const DWORD prot = mbi.Protect & 0xFFu;
        const bool readable = prot == PAGE_READWRITE || prot == PAGE_WRITECOPY ||
                              prot == PAGE_EXECUTE_READWRITE || prot == PAGE_EXECUTE_WRITECOPY ||
                              prot == PAGE_READONLY || prot == PAGE_EXECUTE_READ;
        if (!readable) return false;
        const uintptr_t lo = reinterpret_cast<uintptr_t>(mbi.BaseAddress);
        const uintptr_t hi = lo + mbi.RegionSize;
        if (hi <= start) return false;
        last_lo = lo;
        last_hi = hi;
        start = hi;
    }
    if (out_lo) *out_lo = last_lo;
    if (out_hi) *out_hi = last_hi;
    return true;
#else
    (void)out_lo;
    (void)out_hi;
    return ptr_readable_cached(ptr, bytes);
#endif
}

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
    if (!atlas_valid_span(b, e, sizeof(uint16_t), kMaxAllocatedNodes)) return false;
    const size_t cnt = b ? static_cast<size_t>(e - b) : 0;
    if (cnt > 0 && !ptr_readable(b, cnt * sizeof(uint16_t))) {
        return false;
    }
    out_begin = b;
    out_end   = e;
    return true;
}

void* get_main_psg() noexcept {
    void* psg = g_binding.snapshot().main_psg;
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
    void* atlas = g_binding.snapshot().active_atlas;
    if (!ptr_readable(atlas, kAtlasTotalPointsOffset + sizeof(int32_t))) {
        return nullptr;
    }
    const uint64_t expected_vt = g_vtable_atlas.load(std::memory_order_relaxed);
    if (expected_vt != 0 && *reinterpret_cast<const uint64_t*>(atlas) != expected_vt) {
        return nullptr;
    }
    return atlas;
}

// Returns atlas_renderer only if it is readable and still bound to `expected_atlas` (or any live Atlas graph if null).
// When `out_bound_graph` is non-null, writes the exact validated bound graph read from the renderer.
void* get_validated_atlas_renderer(void* expected_atlas, void** out_bound_graph = nullptr) noexcept {
    if (out_bound_graph) *out_bound_graph = nullptr;
    void* renderer = g_binding.snapshot().atlas_renderer;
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
    if (out_bound_graph) *out_bound_graph = bound_graph;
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

template <typename Visit>
bool visit_graph_neighbors(void* node, Visit visit) {
    if (!ptr_readable(node, kGraphNodeOutEndOffset + sizeof(void*))) return false;
    const auto* bytes = static_cast<const uint8_t*>(node);
    auto edges = [&](size_t first, size_t last, size_t endpoint) {
        auto begin = *reinterpret_cast<void* const* const*>(bytes + first);
        auto end = *reinterpret_cast<void* const* const*>(bytes + last);
        return atlas_visit_edges(begin, end, endpoint, visit);
    };
    return edges(kGraphNodeInBeginOffset, kGraphNodeInEndOffset, 0) &&
           edges(kGraphNodeOutBeginOffset, kGraphNodeOutEndOffset, 1);
}

bool collect_graph_node_neighbors(void* node, std::vector<AtlasClusterNeighbor>& out) {
    return visit_graph_neighbors(node, [&](void* nb) {
        if (out.size() >= out.capacity()) return false;
        AtlasClusterNeighbor item{};
        if (!read_graph_node_neighbor(nb, item)) return false;
        out.push_back(item);
        return true;
    });
}

bool collect_static_node_neighbors_and_root(
    const uint8_t* start_row, void* node, std::vector<uint16_t>& out, bool& root) {
    root = false;
    return visit_graph_neighbors(node, [&](void* nb) {
        if (!ptr_readable(nb, kGraphNodeClusterIndexOffset + sizeof(int32_t))) return false;
        const auto* bytes = static_cast<const uint8_t*>(nb);
        if (*reinterpret_cast<const int32_t*>(bytes + kGraphNodeClusterIndexOffset) != -1) return true;
        const auto* row = *reinterpret_cast<const uint8_t* const*>(bytes + kGraphNodeRowRefOffset);
        if (row && row != start_row && !ptr_readable(row, 0x55)) return false;
        const auto edge = atlas_static_edge(row, start_row);
        if (edge == AtlasStaticEdge::Root) root = true;
        if (edge == AtlasStaticEdge::Neighbor) {
            if (out.size() >= out.capacity()) return false;
            out.push_back(*reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset));
        }
        return true;
    });
}

int read_renderer_dirty_edges(void* renderer) noexcept {
    if (!ptr_readable(renderer, kGraphRendererDirtyEdgesOffset + sizeof(uint8_t))) {
        return -1;
    }
    return *reinterpret_cast<const uint8_t*>(
        static_cast<const uint8_t*>(renderer) + kGraphRendererDirtyEdgesOffset);
}

size_t read_renderer_edge_count(void* renderer) noexcept {
    if (!ptr_readable(renderer, kGraphRendererEdgesEndOffset + sizeof(void*))) {
        return 0;
    }
    const auto* rb = static_cast<const uint8_t*>(renderer);
    const uintptr_t begin = *reinterpret_cast<const uintptr_t*>(rb + kGraphRendererEdgesBeginOffset);
    const uintptr_t end   = *reinterpret_cast<const uintptr_t*>(rb + kGraphRendererEdgesEndOffset);
    return end >= begin ? (end - begin) / kGraphRendererEdgeStride : 0;
}

void add_cluster_graph_preserving_edges(
    void*                  renderer,
    void*                  atlas,
    void*                  cg,
    GraphAddClusterGraphFn add_fn,
    int&                   out_dirty_before,
    int&                   out_dirty_after,
    size_t&                out_edges_before,
    size_t&                out_edges_after_flush,
    size_t&                out_edges_after_add,
    uint8_t                animate = 0) {
    out_dirty_before = read_renderer_dirty_edges(renderer);
    out_edges_before = read_renderer_edge_count(renderer);
    // sub_140996790 clears renderer+0x1378 and rebuilds static-only edges when +0x15FC != 0.
    // Flush static edges first so Graph_AddClusterGraph's appended cluster edges survive refresh.
    if (out_dirty_before > 0) {
        if (auto rebuild_fn = g_fn_graph_rebuild_edges.load(std::memory_order_acquire)) {
            rebuild_fn(renderer, atlas);
        }
    }
    out_edges_after_flush = read_renderer_edge_count(renderer);
    add_fn(renderer, atlas, cg, animate);
    out_dirty_after = read_renderer_dirty_edges(renderer);
    out_edges_after_add = read_renderer_edge_count(renderer);
}

void log_add_cluster_graph(
    const char* source,
    void*       renderer,
    void*       atlas,
    void*       cg,
    uint32_t    slot_val,
    uint8_t     animate,
    int         dirty_before,
    int         dirty_after,
    size_t      edges_before,
    size_t      edges_after_flush,
    size_t      edges_after_add) noexcept {
    try {
        logger_logf(
            "INFO",
            "[ATLAS-CLUSTER] %s AddClusterGraph renderer=%p atlas=%p cg=%p slot=%u animate=%u dirty_15fc=%d->%d edges=%zu->%zu->%zu",
            source, renderer, atlas, cg, slot_val, static_cast<unsigned>(animate), dirty_before, dirty_after,
            edges_before, edges_after_flush, edges_after_add);
    } catch (...) {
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

void replay_pending_atlas_cluster_allocs(void* cg, uint64_t revision, void* view = nullptr, bool refresh_layout = true);

bool collect_atlas_cluster_graphs(void* atlas, void* (&matches)[1024], size_t& out_count) {
    out_count = 0;
    void* main_psg = get_main_psg();
    if (!atlas || !main_psg || !ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
        return false;
    }
    void* atlas_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(atlas) + kGraphPsgOffset);
    void** head     = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!atlas_psg || !ptr_readable(head, sizeof(void*))) {
        return false;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
            void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
            if (ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                if (atlas_cluster_filter_matches_view(owner_psg, atlas_psg)) {
                    matches[out_count++] = cg;
                }
            } else return false;
        } else return false;
        node = reinterpret_cast<void**>(*node);
    }
    return node == head;
}

bool renderer_has_cluster_graph(void* renderer, void* cg) noexcept {
    return atlas_renderer_has_cluster_graph(
        renderer,
        cg,
        [](void* graph_node, uint32_t& out_id) noexcept {
            if (!ptr_readable(graph_node, kGraphNodeClusterIndexOffset + sizeof(int32_t))) return false;
            if (*reinterpret_cast<const int32_t*>(
                    static_cast<const uint8_t*>(graph_node) + kGraphNodeClusterIndexOffset) == -1) {
                return false;
            }
            uint16_t id = 0;
            if (!read_cluster_node_id_checked(graph_node, id)) return false;
            out_id = id;
            return true;
        });
}

size_t prune_cluster_nodes_from_jewel_sockets(void* renderer, void* cg) noexcept {
    return atlas_prune_cluster_nodes_from_jewel_sockets(
        renderer,
        cg,
        [](void* graph_node, uint32_t& out_id) noexcept {
            if (!ptr_readable_cached(graph_node, kGraphNodeClusterIndexOffset + sizeof(int32_t))) return false;
            if (*reinterpret_cast<const int32_t*>(
                    static_cast<const uint8_t*>(graph_node) + kGraphNodeClusterIndexOffset) == -1) {
                return false;
            }
            uint16_t id = 0;
            if (!read_cluster_node_id_checked(graph_node, id)) return false;
            out_id = id;
            return true;
        },
        [](const void* ptr, size_t bytes) noexcept { return ptr_writable(ptr, bytes); });
}

size_t prune_cluster_nodes_from_hover_map(void* renderer, void* cg) noexcept {
    return atlas_prune_cluster_nodes_from_hover_map(
        renderer,
        cg,
        [](void* graph_node, uint32_t& out_id) noexcept {
            uint16_t id = 0;
            if (!read_cluster_node_id_checked(graph_node, id)) return false;
            out_id = id;
            return true;
        },
        [](const void* ptr, size_t bytes) noexcept { return ptr_writable(ptr, bytes); });
}

void log_pruned_hover_map_nodes(size_t pruned, void* renderer, void* atlas, void* cg) noexcept {
    if (pruned > 0) {
        try {
            logger_logf(
                "INFO",
                "[ATLAS-CLUSTER] Pruned %zu stale hover-map node(s) before RemoveClusterGraph renderer=%p atlas=%p cg=%p",
                pruned, renderer, atlas, cg);
        } catch (...) {
        }
    }
}

void log_pruned_jewel_sockets(size_t pruned, void* renderer, void* atlas, void* cg) noexcept {
    if (pruned > 0) {
        try {
            logger_logf(
                "INFO",
                "[ATLAS-CLUSTER] Pruned %zu jewel-socket entr%s before RemoveClusterGraph renderer=%p atlas=%p cg=%p",
                pruned, pruned == 1 ? "y" : "ies", renderer, atlas, cg);
        } catch (...) {
        }
    }
}

bool remove_cluster_graph_safely(
    GraphRemoveClusterGraphFn rem_fn,
    void*                     renderer,
    void*                     atlas,
    void*                     cg,
    size_t*                   out_pruned = nullptr) noexcept {
    if (out_pruned) *out_pruned = 0;
    if (!rem_fn || !renderer || !atlas || !cg) return false;
    size_t pruned = 0;
    size_t pruned_sockets = 0;
    const bool hover_ok = guarded_access([&] { pruned = prune_cluster_nodes_from_hover_map(renderer, cg); });
    const bool sock_ok  = guarded_access([&] { pruned_sockets = prune_cluster_nodes_from_jewel_sockets(renderer, cg); });
    if (!hover_ok || !sock_ok) {
        try {
            logger_logf(
                "WARN",
                "[ATLAS-CLUSTER] Skipping RemoveClusterGraph after guarded prune fault (hover_ok=%d sock_ok=%d renderer=%p atlas=%p cg=%p)",
                hover_ok ? 1 : 0, sock_ok ? 1 : 0, renderer, atlas, cg);
        } catch (...) {
        }
        return false;
    }
    rem_fn(renderer, atlas, cg);
    if (out_pruned) *out_pruned = pruned;
    log_pruned_hover_map_nodes(pruned, renderer, atlas, cg);
    log_pruned_jewel_sockets(pruned_sockets, renderer, atlas, cg);
    return true;
}

bool attach_existing_atlas_clusters_to_renderer(
    void*   renderer,
    void*   atlas,
    bool    remove = false,
    double* out_refresh_ms = nullptr) {
    if (out_refresh_ms) *out_refresh_ms = 0.0;
    // Call trampolines directly so internal attach/detach does not re-enter our own detours.
    auto add_fn = g_orig_graph_add_cg.load();
    auto rem_fn = g_orig_graph_remove_cg.load();
    if (!renderer || !atlas || (remove ? !rem_fn : !add_fn)) {
        return false;
    }
    void* matches[1024]{};
    size_t attached = 0;
    bool collected = false;
    if (!guarded_access([&] { collected = collect_atlas_cluster_graphs(atlas, matches, attached); }) || !collected) {
        return false;
    }
    if (remove) {
        size_t pruned_counts[1024]{};
        size_t pruned_sockets[1024]{};
        bool   removed_flags[1024]{};
        bool   ok = true;
        for (size_t i = 0; i < attached; ++i) {
            bool valid = false;
            const bool val_ok = guarded_access([&] {
                valid = get_active_atlas_graph() == atlas &&
                        get_validated_atlas_renderer(nullptr) == renderer &&
                        renderer_has_cluster_graph(renderer, matches[i]);
            });
            if (!val_ok || !valid) {
                ok = false;
                continue;
            }
            const bool hover_ok = guarded_access([&] {
                pruned_counts[i] = prune_cluster_nodes_from_hover_map(renderer, matches[i]);
            });
            const bool sock_ok = guarded_access([&] {
                pruned_sockets[i] = prune_cluster_nodes_from_jewel_sockets(renderer, matches[i]);
            });
            if (!hover_ok || !sock_ok) {
                ok = false;
                continue;
            }
            rem_fn(renderer, atlas, matches[i]);
            removed_flags[i] = true;
        }
        for (size_t i = 0; i < attached; ++i) {
            if (removed_flags[i]) {
                g_binding.mark_cg_detached(renderer, matches[i]);
            }
            try {
                log_pruned_hover_map_nodes(pruned_counts[i], renderer, atlas, matches[i]);
                log_pruned_jewel_sockets(pruned_sockets[i], renderer, atlas, matches[i]);
            } catch (...) {
            }
        }
        return ok;
    }
    // Keep g_pending_mutex and replay std::vector work outside outer guarded_access (VEH skips unwinding).
    uint64_t revision = 0;
    {
        std::lock_guard<std::mutex> lock(g_pending_mutex);
        revision = g_pending.revision(atlas);
    }
    for (size_t i = 0; i < attached; ++i) {
        if (revision) replay_pending_atlas_cluster_allocs(matches[i], revision, atlas, false);
        bool already_in_renderer = false;
        bool still_valid = false;
        if (!guarded_access([&] {
            still_valid = (get_active_atlas_graph() == atlas && get_validated_atlas_renderer(nullptr) == renderer);
            if (still_valid) {
                already_in_renderer = renderer_has_cluster_graph(renderer, matches[i]);
            }
        }) || !still_valid) {
            return false;
        }
        if (g_binding.is_cg_attached(renderer, matches[i]) || already_in_renderer) {
            if (already_in_renderer) {
                g_binding.mark_cg_attached(renderer, matches[i]);
            }
            continue;
        }
        bool ready = false;
        uint32_t cg_slot = UINT32_MAX;
        int dirty_before = -1, dirty_after_add = -1;
        size_t edges_before = 0, edges_after_flush = 0, edges_after_add = 0;
        if (!guarded_access([&] {
            if (get_active_atlas_graph() != atlas || get_validated_atlas_renderer(nullptr) != renderer) {
                return;
            }
            if (ptr_readable(matches[i], kClusterGraphSlotOffset + sizeof(uint32_t))) {
                cg_slot = *reinterpret_cast<const uint32_t*>(
                    static_cast<const uint8_t*>(matches[i]) + kClusterGraphSlotOffset);
            }
            ready = true;
        }) || !ready) {
            return false;
        }
        // Keep mutating game calls outside guarded_access so game locks/allocations unwind normally.
        add_cluster_graph_preserving_edges(
            renderer, atlas, matches[i], add_fn,
            dirty_before, dirty_after_add, edges_before, edges_after_flush, edges_after_add);
        try {
            log_add_cluster_graph(
                "Attach", renderer, atlas, matches[i], cg_slot, 0,
                dirty_before, dirty_after_add, edges_before, edges_after_flush, edges_after_add);
        } catch (...) {
        }
        g_binding.mark_cg_attached(renderer, matches[i]);
    }
    if (attached > 0) {
        bool valid = false;
        int dirty_after = -1;
        size_t edges_after = 0;
        const auto refresh_t0 = std::chrono::steady_clock::now();
        if (!guarded_access([&] {
            valid = (get_active_atlas_graph() == atlas && get_validated_atlas_renderer(nullptr) == renderer);
        }) || !valid) {
            if (out_refresh_ms) {
                *out_refresh_ms = std::chrono::duration<double, std::milli>(
                    std::chrono::steady_clock::now() - refresh_t0).count();
            }
            return false;
        }
        refresh_graph_renderer_layout(renderer);
        const bool ok = guarded_access([&] {
            dirty_after = read_renderer_dirty_edges(renderer);
            edges_after = read_renderer_edge_count(renderer);
        });
        if (ok) {
            try {
                logger_logf(
                    "INFO",
                    "[ATLAS-CLUSTER] Attach RefreshLayout renderer=%p atlas=%p dirty_15fc=%d edges=%zu",
                    renderer, atlas, dirty_after, edges_after);
            } catch (...) {
            }
        }
        if (out_refresh_ms) {
            *out_refresh_ms = std::chrono::duration<double, std::milli>(
                std::chrono::steady_clock::now() - refresh_t0).count();
        }
        return ok;
    }
    return true;
}

void* __fastcall detour_atlas_ctor(void* self, void* a2, void* a3, void* a4) {
    ActiveCallGuard guard;
    if (self) retire_atlas(self);
    auto orig = g_orig_atlas_ctor.load();
    void* ret = orig ? orig(self, a2, a3, a4) : self;
    if (self) {
        // Do NOT blindly clobber g_active_atlas or wipe g_atlas_renderer here:
        // Clone() and secondary Atlas presets invoke Atlas_Ctor for temporary/inactive instances.
        // Only seed g_active_atlas if we do not currently have a valid live Atlas instance;
        // Graph_SetGraph is authoritative for the displayed Atlas tree.
        bool needs_seed = false;
        void* prev_active = g_binding.snapshot().active_atlas;
        if (guarded_access([&] { needs_seed = (get_active_atlas_graph() == nullptr); }) && needs_seed) {
            if (g_binding.replace_active_atlas_if(prev_active, self)) {
                try {
                    logger_logf("INFO", "[ATLAS-CLUSTER] Seeded AtlasPassiveSkillGraph=%p", self);
                } catch (...) {
                }
            }
        }
    }
    return ret;
}

void* select_atlas_live_renderer(void* atlas, void* direct, uint32_t slot) noexcept {
    if (direct) return direct;
    if (!atlas_is_cluster_detach_clone_slot(slot) || !atlas) return nullptr;
    const AtlasBindingSnapshot snap = g_binding.snapshot();
    void* tracked = snap.atlas_renderer;
    void* bound   = nullptr;
    const bool bound_clone_valid = tracked && get_validated_atlas_renderer(nullptr, &bound) == tracked && bound;
    return atlas_select_live_renderer(
        nullptr, slot, atlas, tracked, bound, snap.control_bound, bound_clone_valid);
}

void unbind_atlas_renderer(
    bool  allow_clone_fallback,
    void* expected_atlas,
    void* expected_psg,
    void* expected_renderer) noexcept {
    static thread_local bool removing = false;
    if (removing) return;
    ScopedBoolFlag remove_guard(removing);
    bool owner_mismatch = false;
    void* atlas = nullptr;
    void* renderer = nullptr;
    guarded_access([&] {
        const AtlasBindingSnapshot snap = g_binding.snapshot();
        const bool rend_matches = !expected_renderer ||
            snap.atlas_renderer == expected_renderer ||
            snap.attached_rend == expected_renderer;
        if ((expected_atlas && snap.active_atlas != expected_atlas) ||
            (expected_psg && snap.main_psg != expected_psg) ||
            !rend_matches) {
            owner_mismatch = true;
            return;
        }
        atlas = get_active_atlas_graph();
        if (expected_atlas && atlas != expected_atlas) {
            owner_mismatch = true;
            return;
        }
        // Only detach cluster graphs from the current atlas_renderer; if expected_renderer only
        // matched a stale attached_rend, leave the new atlas_renderer untouched and let
        // clear_if_owner clear attached_rend/attached_graph below.
        if (!expected_renderer || snap.atlas_renderer == expected_renderer) {
            void* direct = atlas ? get_validated_atlas_renderer(atlas) : nullptr;
            renderer = allow_clone_fallback
                ? select_atlas_live_renderer(atlas, direct, kAtlasClusterDetachCloneSlot)
                : direct;
            if (!renderer && allow_clone_fallback && atlas) {
                void* tracked_bound = nullptr;
                void* tracked = get_validated_atlas_renderer(nullptr, &tracked_bound);
                renderer = atlas_select_detach_renderer_with_stale_control(
                    nullptr, kAtlasClusterDetachCloneSlot, tracked, tracked_bound, tracked_bound != nullptr);
            }
        }
    });
    if (owner_mismatch) return;
    bool node_map_ok = false;
    if (renderer) {
        guarded_access([&] {
            // Stack-local single-walk [lo, hi) region coalescer: avoids one VirtualQuery per
            // node-map entry while staying strictly uncached across unbind calls.
            uintptr_t cached_lo = 0;
            uintptr_t cached_hi = 0;
            auto is_readable = [&](const void* ptr, size_t bytes) noexcept {
                if (!ptr || bytes == 0) return false;
                const uintptr_t start = reinterpret_cast<uintptr_t>(ptr);
                const uintptr_t end = start + bytes;
                if (end < start) return false;
                if (start >= cached_lo && end <= cached_hi) return true;
                return ptr_readable_uncached(ptr, bytes, &cached_lo, &cached_hi);
            };
            node_map_ok = atlas_renderer_node_map_readable(renderer, is_readable);
        });
    }
    if (renderer && node_map_ok && !attach_existing_atlas_clusters_to_renderer(renderer, atlas, true)) {
        try {
            logger_logf("WARN", "[ATLAS-CLUSTER] Unbind remove failed renderer=%p atlas=%p; clearing binding",
                        renderer, atlas);
        } catch (...) {
        }
    }
    g_binding.clear_if_owner(expected_atlas, expected_psg, expected_renderer);
}

// Preserves renderer+0x1760 staggered OnNodeAllocated queue across Atlas preset swaps
// in detour_graph_set_graph so cluster node animations & jewel sounds are not wiped.
// Static disassembly verified 0x140982950 callers (0x140990d3a, 0x140995cb8, 0x1403cc82e)
// capture only PassiveTreeGraphRenderer* (not PassiveSkillGraph*).
thread_local bool g_preserving_staggered_anims = false;

void __fastcall detour_clear_staggered_anims(void* queue) {
    ActiveCallGuard guard;
    if (g_preserving_staggered_anims) {
        const AtlasBindingSnapshot snap = g_binding.snapshot();
        if (atlas_should_skip_clear_staggered_anims(true, snap.atlas_renderer, queue)) {
            return;
        }
    }
    auto orig = g_orig_clear_staggered_anims.load();
    if (orig) {
        orig(queue);
    }
}

// Returns true when `graph` is an AtlasPassiveSkillGraph and `renderer` is currently bound
// to a regular PassiveSkillGraph. Used by both detour_graph_set_graph_with_node (primary guard,
// so sub_1409956D0 never dirties the P renderer or pushes Atlas node refs) and detour_graph_set_graph.
bool is_cross_tree_atlas_on_psg(void* renderer, void* graph, void** out_bound_graph = nullptr) noexcept {
    if (!renderer || !graph) return false;
    const uint64_t atlas_vt = g_vtable_atlas.load(std::memory_order_relaxed);
    const uint64_t psg_vt   = g_vtable_psg.load(std::memory_order_relaxed);
    if (!atlas_vt || !psg_vt) return false;
    uint64_t vt = 0;
    uint64_t bound_vt = 0;
    void*    bound_graph = nullptr;
    bool     matched = false;
    guarded_access([&] {
        if (!ptr_readable(graph, sizeof(uint64_t))) return;
        vt = *reinterpret_cast<const uint64_t*>(graph);
        if (vt != atlas_vt) return;
        if (!ptr_readable(renderer, kGraphRendererGraphOffset + sizeof(void*))) return;
        bound_graph = *reinterpret_cast<void* const*>(
            static_cast<const uint8_t*>(renderer) + kGraphRendererGraphOffset);
        if (!bound_graph || !ptr_readable(bound_graph, sizeof(uint64_t))) return;
        bound_vt = *reinterpret_cast<const uint64_t*>(bound_graph);
        matched = (bound_vt == psg_vt);
    });
    if (matched && out_bound_graph) {
        *out_bound_graph = bound_graph;
    }
    return matched;
}

void __fastcall detour_graph_set_graph_with_node(
    void* renderer, void* graph, void* node_ref, uint8_t forward_flag, uint64_t arg5) {
    ActiveCallGuard guard;
    void* bound_psg = nullptr;
    if (is_cross_tree_atlas_on_psg(renderer, graph, &bound_psg)) {
        try {
            logger_logf("INFO",
                        "[ATLAS-CLUSTER] Blocked cross-tree SetGraphWithNode(atlas) on main passive tree renderer=%p bound_psg=%p atlas=%p",
                        renderer, bound_psg, graph);
        } catch (...) {
        }
        return;
    }
    auto orig = g_orig_graph_set_graph_with_node.load();
    if (orig) {
        orig(renderer, graph, node_ref, forward_flag, arg5);
    }
}

void __fastcall detour_graph_add_cluster_graph(void* renderer, void* graph, void* cg, uint8_t animate) {
    ActiveCallGuard guard;
    void* graph_psg = nullptr;
    void* owner_psg = nullptr;
    void* anim_ctrl = nullptr;
    bool  mismatch  = false;
    guarded_access([&] {
        if (graph && ptr_readable(graph, kGraphPsgOffset + sizeof(void*))) {
            graph_psg = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(graph) + kGraphPsgOffset);
        }
        if (cg && ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
            void* owner = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(cg) + kClusterGraphOwnerOffset);
            if (owner && ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                owner_psg = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(owner) + kGraphPsgOffset);
            }
        }
        if (graph_psg && owner_psg && owner_psg != graph_psg) {
            mismatch = true;
        }
        if (renderer && ptr_readable(renderer, 0x1750 + sizeof(void*))) {
            anim_ctrl = *reinterpret_cast<void* const*>(static_cast<const uint8_t*>(renderer) + 0x1750);
        }
    });
    if (mismatch) {
        try {
            logger_logf("INFO",
                        "[ATLAS-CLUSTER] Blocked cross-tree AddClusterGraph renderer=%p graph=%p(psg=%p) cg=%p(owner_psg=%p) animate=%u",
                        renderer, graph, graph_psg, cg, owner_psg, static_cast<unsigned>(animate));
        } catch (...) {
        }
        return;
    }
    if (animate != 0) {
        try {
            logger_logf("INFO",
                        "[ATLAS-CLUSTER] AddClusterGraph anim renderer=%p graph=%p cg=%p animate=%u anim_ctrl=%p",
                        renderer, graph, cg, static_cast<unsigned>(animate), anim_ctrl);
        } catch (...) {
        }
    }
    auto orig = g_orig_graph_add_cg.load();
    if (orig) {
        orig(renderer, graph, cg, animate);
    }
}

void __fastcall detour_graph_remove_cluster_graph(void* renderer, void* graph, void* cg) {
    ActiveCallGuard guard;
    size_t pruned = 0;
    size_t pruned_sockets = 0;
    if (renderer && cg) {
        guarded_access([&] { pruned = prune_cluster_nodes_from_hover_map(renderer, cg); });
        guarded_access([&] { pruned_sockets = prune_cluster_nodes_from_jewel_sockets(renderer, cg); });
        try {
            log_pruned_hover_map_nodes(pruned, renderer, graph, cg);
            log_pruned_jewel_sockets(pruned_sockets, renderer, graph, cg);
        } catch (...) {
        }
    }
    auto orig = g_orig_graph_remove_cg.load();
    if (orig) {
        orig(renderer, graph, cg);
    }
}

// Whether a control bound to the Atlas graph may become the Atlas renderer. An unreadable control may not.
bool tracks_atlas_renderer(const void* renderer) noexcept {
    bool tracked = false;
    guarded_access([&] {
        if (ptr_readable(renderer, sizeof(uint64_t))) {
            tracked = atlas_tracks_renderer(
                *static_cast<const uint64_t*>(renderer), g_renderer_skip_vtable.load(std::memory_order_acquire));
        }
    });
    return tracked;
}

void __fastcall detour_graph_set_graph(void* renderer, void* graph) {
    ActiveCallGuard guard;
    const auto total_t0 = std::chrono::steady_clock::now();
    bool same_active_atlas = false;
    uint64_t vt = 0;
    bool have_vt = false;
    if (graph) {
        guarded_access([&] {
            if (ptr_readable(graph, sizeof(uint64_t))) {
                vt = *reinterpret_cast<const uint64_t*>(graph);
                have_vt = true;
            }
        });
    }
    if (renderer) {
        void* bound_psg = nullptr;
        if (is_cross_tree_atlas_on_psg(renderer, graph, &bound_psg)) {
            try {
                logger_logf("INFO",
                            "[ATLAS-CLUSTER] Blocked cross-tree SetGraph(atlas) on main passive tree renderer=%p bound_psg=%p atlas=%p",
                            renderer, bound_psg, graph);
            } catch (...) {
            }
            return;
        }
        if (have_vt && vt == g_vtable_atlas.load(std::memory_order_relaxed) && !tracks_atlas_renderer(renderer)) {
            // An ascendancy wheel shares the Atlas graph with the tree: leave the tree's binding and clusters alone.
            if (auto orig = g_orig_graph_set_graph.load()) {
                orig(renderer, graph);
            }
            return;
        }
        void* bound_graph = nullptr;
        bool  have_bound  = false;
        guarded_access([&] {
            if (ptr_readable(renderer, kGraphRendererGraphOffset + sizeof(void*))) {
                bound_graph = *reinterpret_cast<void* const*>(
                    static_cast<const uint8_t*>(renderer) + kGraphRendererGraphOffset);
                have_bound = true;
            }
        });
        const AtlasBindingSnapshot snap = g_binding.snapshot();
        same_active_atlas = (graph != nullptr && renderer == snap.atlas_renderer && graph == snap.active_atlas);
        if (atlas_should_unbind_on_set_graph(renderer, graph, have_bound ? bound_graph : nullptr, snap)) {
            const bool is_atlas_swap = have_vt && vt == g_vtable_atlas.load(std::memory_order_relaxed);
            ScopedBoolFlag preserve_guard(g_preserving_staggered_anims, is_atlas_swap);
            unbind_atlas_renderer(true, nullptr, nullptr, renderer);
        }
    }
    auto orig = g_orig_graph_set_graph.load();
    double orig_ms = 0.0;
    if (orig) {
        const auto orig_t0 = std::chrono::steady_clock::now();
        // Suppress detour_atlas_dtor unbind when Graph_SetGraph replaces the old clone of the same active Atlas graph.
        if (same_active_atlas) {
            ScopedBoolFlag swap_guard(g_replacing_atlas_clone);
            orig(renderer, graph);
        } else {
            orig(renderer, graph);
        }
        orig_ms = std::chrono::duration<double, std::milli>(
            std::chrono::steady_clock::now() - orig_t0).count();
    }
    if (!renderer) {
        return;
    }
    if (!graph) {
        unbind_atlas_renderer(true, nullptr, nullptr, renderer);
        g_binding.clear_if_owner(nullptr, nullptr, renderer);
        return;
    }
    if (!have_vt) {
        guarded_access([&] {
            if (ptr_readable(graph, sizeof(uint64_t))) {
                vt = *reinterpret_cast<const uint64_t*>(graph);
                have_vt = true;
            }
        });
    }
    if (have_vt) {
        if (vt == g_vtable_atlas.load(std::memory_order_relaxed)) {
            if (!tracks_atlas_renderer(renderer)) {
                return;
            }
            const AtlasBindingSnapshot prev = g_binding.bind_renderer_atlas(renderer, graph);
            if (prev.active_atlas != graph || prev.atlas_renderer != renderer) {
                try {
                    logger_logf("INFO", "[ATLAS-CLUSTER] SetGraph Atlas renderer=%p atlas=%p", renderer, graph);
                } catch (...) {
                }
            }
            double attach_ms = 0.0;
            double refresh_ms = 0.0;
            // Re-attach on EITHER renderer change OR preset/graph change (switching Atlas presets reuses renderer).
            static thread_local bool attaching = false;
            if (!attaching) {
                ScopedBoolFlag attach_guard(attaching);
                bool needs_attach = false;
                if (!g_binding.begin_attach(renderer, graph, needs_attach)) {
                    return;
                }
                bool attached_ok = true;
                if (needs_attach) {
                    const auto attach_t0 = std::chrono::steady_clock::now();
                    attached_ok = attach_existing_atlas_clusters_to_renderer(renderer, graph, false, &refresh_ms);
                    attach_ms = std::chrono::duration<double, std::milli>(
                        std::chrono::steady_clock::now() - attach_t0).count();
                }
                if (attached_ok) {
                    void* bound_graph = nullptr;
                    bool validated = false;
                    guarded_access([&] {
                        void* latest = nullptr;
                        if (get_validated_atlas_renderer(nullptr, &latest) == renderer && latest) {
                            bound_graph = latest;
                            validated = true;
                        }
                    });
                    if (validated) {
                        g_binding.finish_attach_if_owner(renderer, graph, needs_attach, bound_graph);
                    }
                }
            }
            const double total_ms = std::chrono::duration<double, std::milli>(
                std::chrono::steady_clock::now() - total_t0).count();
            if (total_ms > 100.0 || orig_ms > 100.0 || attach_ms > 100.0 || refresh_ms > 100.0) {
                try {
                    logger_logf("INFO",
                                "[ATLAS-CLUSTER] SetGraph Atlas slow total=%.1fms orig=%.1fms attach_existing=%.1fms refresh_layout=%.1fms renderer=%p atlas=%p",
                                total_ms, orig_ms, attach_ms, refresh_ms, renderer, graph);
                } catch (...) {
                }
            }
        } else if (vt == g_vtable_psg.load(std::memory_order_relaxed)) {
            unbind_atlas_renderer(true, nullptr, nullptr, renderer);
            g_binding.set_main_psg(graph);
            g_binding.clear_if_owner(nullptr, nullptr, renderer);
        } else {
            // Renderer switched to another graph type (e.g. Chayula/league graph); release Atlas renderer binding.
            unbind_atlas_renderer(true, nullptr, nullptr, renderer);
            g_binding.clear_if_owner(nullptr, nullptr, renderer);
        }
    }
}

void __fastcall detour_psg_on_item_added(void* observer, void* inv, void* item, const uint32_t* slot) {
    ActiveCallGuard guard;
    if (observer) {
        g_binding.set_main_psg(static_cast<uint8_t*>(observer) - kPsgInventoryObserverOffset);
    }
    g_last_built_atlas_cg = nullptr;
    auto orig = g_orig_psg_item_added.load();
    if (orig) {
        orig(observer, inv, item, slot);
    }
    void* cg = g_last_built_atlas_cg;
    g_last_built_atlas_cg = nullptr;
    if (!cg) {
        return;
    }
    void*    renderer = nullptr;
    void*    atlas    = nullptr;
    uint32_t slot_val = UINT32_MAX;
    bool     have_ctx = false;
    guarded_access([&] {
        if (slot && ptr_readable(slot, sizeof(uint32_t))) {
            slot_val = *slot;
        } else if (ptr_readable(cg, kClusterGraphSlotOffset + sizeof(uint32_t))) {
            slot_val = *reinterpret_cast<const uint32_t*>(
                static_cast<const uint8_t*>(cg) + kClusterGraphSlotOffset);
        }
        atlas        = get_active_atlas_graph();
        void* direct = get_validated_atlas_renderer(atlas);
        renderer     = select_atlas_live_renderer(atlas, direct, slot_val);
        have_ctx     = (renderer && atlas);
    });
    if (!have_ctx) {
        try {
            logger_logf("WARN", "[ATLAS-CLUSTER] Live AddClusterGraph skipped (no validated renderer) atlas=%p cg=%p slot=%u",
                        atlas, cg, slot_val);
        } catch (...) {
        }
        return;
    }
    auto add_fn = g_orig_graph_add_cg.load();
    if (!add_fn) {
        return;
    }
    // If SetGraph Atlas fired synchronously during orig_psg_item_added and already attached cg
    // (or renderer+0x1438 already contains cg), detach cleanly first so Live AddClusterGraph
    // never double-adds edges (+18/+10 leak) or duplicates jewel-socket entries in renderer+0x6d0.
    bool already_in_renderer = false;
    guarded_access([&] {
        already_in_renderer = renderer_has_cluster_graph(renderer, cg);
    });
    if (g_binding.is_cg_attached(renderer, cg) || already_in_renderer) {
        auto   rem_fn         = g_orig_graph_remove_cg.load();
        bool   stale          = false;
        size_t pruned         = 0;
        size_t pruned_sockets = 0;
        if (!rem_fn) {
            try {
                logger_logf("INFO",
                            "[ATLAS-CLUSTER] Live AddClusterGraph skipped (already attached) renderer=%p atlas=%p cg=%p slot=%u",
                            renderer, atlas, cg, slot_val);
            } catch (...) {
            }
            return;
        }
        const bool val_ok = guarded_access([&] {
            if (get_active_atlas_graph() != atlas || get_validated_atlas_renderer(nullptr) != renderer) {
                stale = true;
            }
        });
        if (stale) {
            return;
        }
        if (!val_ok) {
            try {
                logger_logf("INFO",
                            "[ATLAS-CLUSTER] Live AddClusterGraph skipped (already attached) renderer=%p atlas=%p cg=%p slot=%u",
                            renderer, atlas, cg, slot_val);
            } catch (...) {
            }
            return;
        }
        bool node_map_ok = false;
        guarded_access([&] {
            uintptr_t cached_lo = 0;
            uintptr_t cached_hi = 0;
            auto is_readable = [&](const void* ptr, size_t bytes) noexcept {
                if (!ptr || bytes == 0) return false;
                const uintptr_t start = reinterpret_cast<uintptr_t>(ptr);
                const uintptr_t end = start + bytes;
                if (end < start) return false;
                if (start >= cached_lo && end <= cached_hi) return true;
                return ptr_readable_uncached(ptr, bytes, &cached_lo, &cached_hi);
            };
            node_map_ok = atlas_renderer_node_map_readable(renderer, is_readable);
        });
        if (!node_map_ok) {
            try {
                logger_logf("WARN",
                            "[ATLAS-CLUSTER] Live AddClusterGraph skipped (node map unreadable) renderer=%p atlas=%p cg=%p slot=%u",
                            renderer, atlas, cg, slot_val);
            } catch (...) {
            }
            return;
        }
        const bool hover_ok = guarded_access([&] { pruned = prune_cluster_nodes_from_hover_map(renderer, cg); });
        const bool sock_ok  = guarded_access([&] { pruned_sockets = prune_cluster_nodes_from_jewel_sockets(renderer, cg); });
        if (!hover_ok || !sock_ok) {
            try {
                logger_logf("WARN",
                            "[ATLAS-CLUSTER] Live AddClusterGraph aborted remove after prune fault renderer=%p atlas=%p cg=%p slot=%u hover_ok=%d sock_ok=%d",
                            renderer, atlas, cg, slot_val, hover_ok ? 1 : 0, sock_ok ? 1 : 0);
            } catch (...) {
            }
            return;
        }
        rem_fn(renderer, atlas, cg);
        try {
            log_pruned_hover_map_nodes(pruned, renderer, atlas, cg);
            log_pruned_jewel_sockets(pruned_sockets, renderer, atlas, cg);
        } catch (...) {
        }
        g_binding.mark_cg_detached(renderer, cg);
    }
    bool valid = false;
    guarded_access([&] {
        valid = (get_active_atlas_graph() == atlas && get_validated_atlas_renderer(nullptr) == renderer);
    });
    if (!valid) {
        return;
    }
    int dirty_before = -1, dirty_after_add = -1, dirty_after_refresh = -1;
    size_t edges_before = 0, edges_after_flush = 0, edges_after_add = 0, edges_after_refresh = 0;
    add_cluster_graph_preserving_edges(
        renderer, atlas, cg, add_fn,
        dirty_before, dirty_after_add, edges_before, edges_after_flush, edges_after_add, 1);
    g_binding.mark_cg_attached(renderer, cg);
    refresh_graph_renderer_layout(renderer);
    guarded_access([&] {
        dirty_after_refresh = read_renderer_dirty_edges(renderer);
        edges_after_refresh = read_renderer_edge_count(renderer);
    });
    try {
        log_add_cluster_graph(
            "Live", renderer, atlas, cg, slot_val, 1,
            dirty_before, dirty_after_add, edges_before, edges_after_flush, edges_after_add);
        logger_logf(
            "INFO",
            "[ATLAS-CLUSTER] Live RefreshLayout renderer=%p atlas=%p slot=%u dirty_15fc=%d edges=%zu",
            renderer, atlas, slot_val, dirty_after_refresh, edges_after_refresh);
    } catch (...) {
    }
}

bool find_atlas_cluster_to_detach(
    void*           inv,
    const uint32_t* slot,
    void*&          out_renderer,
    void*&          out_atlas,
    void*&          out_cg,
    uint32_t&       out_slot_val,
    bool&           out_is_passive_jewels_inv) noexcept {
    out_renderer = nullptr;
    out_atlas    = nullptr;
    out_cg       = nullptr;
    out_slot_val = UINT32_MAX;
    const bool is_passive_jewels_inv =
        inv && ptr_readable(inv, kInventoryTypeOffset + sizeof(uint32_t)) &&
        *reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(inv) + kInventoryTypeOffset) ==
            kInventoryTypePassiveJewels;
    out_is_passive_jewels_inv = is_passive_jewels_inv;
    if (!is_passive_jewels_inv) return false;
    const uint32_t slot_val = slot && ptr_readable(slot, sizeof(uint32_t)) ? *slot : UINT32_MAX;
    out_slot_val = slot_val;
    void* atlas       = get_active_atlas_graph();
    void* bound_graph = nullptr;
    void* direct      = get_validated_atlas_renderer(atlas, &bound_graph);
    void* renderer    = direct;
    if (!renderer && atlas_is_cluster_detach_clone_slot(slot_val)) {
        void* tracked_bound = nullptr;
        void* tracked = get_validated_atlas_renderer(nullptr, &tracked_bound);
        renderer = atlas_select_detach_renderer_with_stale_control(
            nullptr, slot_val, tracked, tracked_bound, tracked_bound != nullptr);
        if (renderer) {
            bound_graph = tracked_bound;
        }
    }
    if (!renderer) {
        renderer = select_atlas_live_renderer(atlas, direct, slot_val);
    }
    void* main_psg = get_main_psg();
    if (!renderer || (!atlas && !bound_graph) || !main_psg || slot_val == UINT32_MAX) {
        return false;
    }
    void* target_psg = nullptr;
    if (bound_graph && ptr_readable(bound_graph, kGraphPsgOffset + sizeof(void*))) {
        target_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(bound_graph) + kGraphPsgOffset);
    }
    if (!target_psg && atlas && ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
        target_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(atlas) + kGraphPsgOffset);
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!target_psg || !ptr_readable(head, sizeof(void*))) return false;
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
            const uint32_t cg_slot = *reinterpret_cast<const uint32_t*>(
                static_cast<const uint8_t*>(cg) + kClusterGraphSlotOffset);
            void* owner = *reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
            if (cg_slot == slot_val && ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) {
                void* owner_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
                if (atlas_cluster_filter_matches_view(owner_psg, target_psg)) {
                    out_renderer = renderer;
                    out_atlas    = atlas ? atlas : bound_graph;
                    out_cg       = cg;
                    out_slot_val = slot_val;
                    return true;
                }
            }
        }
        node = reinterpret_cast<void**>(*node);
    }
    return false;
}

void detach_atlas_cluster(void* inv, const uint32_t* slot) {
    auto rem_fn = g_orig_graph_remove_cg.load();
    if (!rem_fn) return;
    void*    renderer              = nullptr;
    void*    atlas                 = nullptr;
    void*    cg                    = nullptr;
    uint32_t slot_val              = UINT32_MAX;
    bool     is_passive_jewels_inv = false;
    bool     found                 = false;
    if (!guarded_access([&] {
            found = find_atlas_cluster_to_detach(
                inv, slot, renderer, atlas, cg, slot_val, is_passive_jewels_inv);
        }) ||
        !found) {
        if (is_passive_jewels_inv && atlas_is_cluster_detach_clone_slot(slot_val)) {
            try {
                logger_logf(
                    "WARN",
                    "[ATLAS-CLUSTER] Missed detach for passive jewels slot %u (found=%d renderer=%p atlas=%p cg=%p)",
                    slot_val, found ? 1 : 0, renderer, atlas, cg);
            } catch (...) {
            }
        }
        return;
    }
    try {
        logger_logf("INFO", "[ATLAS-CLUSTER] Live RemoveClusterGraph renderer=%p atlas=%p cg=%p slot=%u",
                    renderer, atlas, cg, slot_val);
    } catch (...) {
    }
    if (remove_cluster_graph_safely(rem_fn, renderer, atlas, cg)) {
        g_binding.mark_cg_detached(renderer, cg);
        refresh_graph_renderer_layout(renderer);
    }
}

void __fastcall detour_psg_on_item_removed(void* observer, void* inv, void* item, const uint32_t* slot) {
    ActiveCallGuard guard;
    if (observer) {
        g_binding.set_main_psg(static_cast<uint8_t*>(observer) - kPsgInventoryObserverOffset);
    }
    detach_atlas_cluster(inv, slot);
    if (auto orig = g_orig_psg_item_removed.load()) {
        orig(observer, inv, item, slot);
    }
}

void notify_unspent_points(void* atlas) {
    atlas_notify_unspent_points(atlas, g_notify_unspent_points.load(std::memory_order_acquire));
}

void* __fastcall detour_psg_find_parent_cluster_graph(void* psg, const void* jewel_slot_ref) {
    ActiveCallGuard guard;
    auto orig = g_orig_psg_find_parent_cg.load();
    if (!orig) {
        return nullptr;
    }
    void* lookup_owner = psg;
    guarded_access([&] {
        if (psg && ptr_readable(psg, sizeof(uint64_t)) &&
            *reinterpret_cast<const uint64_t*>(psg) == g_vtable_atlas.load(std::memory_order_relaxed)) {
            if (void* main_psg = get_main_psg()) {
                lookup_owner = main_psg;
            }
        }
    });
    return orig(lookup_owner, jewel_slot_ref);
}

void __fastcall detour_atlas_get_node_stats(void* atlas_psg, void* node_key, void* out_stats) {
    ActiveCallGuard guard;
    auto orig = g_orig_atlas_get_node_stats.load();
    if (!orig) {
        return;
    }
    auto psg_get_stats = g_fn_psg_get_node_stats.load(std::memory_order_acquire);
    auto map_find      = g_fn_node_mods_map_find.load(std::memory_order_acquire);
    if (psg_get_stats && map_find && node_key && out_stats) {
        void* main_psg = nullptr;
        bool  found    = false;
        guarded_access([&] {
            void* candidate = get_main_psg();
            if (!candidate || candidate == atlas_psg) return;
            auto* map_ptr = static_cast<uint8_t*>(candidate) + kPsgNodeModsMapOffset;
            if (!ptr_readable(map_ptr, 0x10)) return;
            void* map_end = *reinterpret_cast<void**>(map_ptr + 0x08);
            void* iter    = nullptr;
            map_find(map_ptr, &iter, node_key);
            if (iter && iter != map_end) {
                main_psg = candidate;
                found    = true;
            }
        });
        if (found) {
            psg_get_stats(main_psg, node_key, out_stats);
            return;
        }
    }
    orig(atlas_psg, node_key, out_stats);
}

void __fastcall detour_cluster_graph_apply_small_passive_mods(void* cg, uint8_t notify) {
    ActiveCallGuard guard;
    auto orig = g_orig_cg_apply_small_mods.load();
    if (!orig) {
        return;
    }
    // ApplySmallPassiveMods and cg->owner walkers run on the main game thread; swap and
    // unconditionally restore cg->owner around orig() without wrapping orig() in guarded_access
    // so C++ exceptions and destructors unwind normally.
    void* orig_owner       = nullptr;
    void* swapped_main_psg = nullptr;
    bool  swapped          = false;
    auto restore_owner = [&] {
        if (!swapped) return;
        void* saved    = orig_owner;
        void* expected = swapped_main_psg;
        swapped = false;
        guarded_access([&] {
            if (cg && ptr_writable(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset, sizeof(void*))) {
                auto** owner_slot = reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
                if (*owner_slot == expected) {
                    *owner_slot = saved;
                }
            }
        });
    };
    guarded_access([&] {
        if (!cg || !ptr_writable(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset, sizeof(void*))) {
            return;
        }
        auto** owner_slot = reinterpret_cast<void**>(static_cast<uint8_t*>(cg) + kClusterGraphOwnerOffset);
        void* owner = *owner_slot;
        if (owner && ptr_readable(owner, sizeof(uint64_t)) &&
            *reinterpret_cast<const uint64_t*>(owner) == g_vtable_atlas.load(std::memory_order_relaxed)) {
            if (void* main_psg = get_main_psg(); main_psg && main_psg != owner) {
                orig_owner       = owner;
                swapped_main_psg = main_psg;
                swapped          = true;
                *owner_slot      = main_psg;
            }
        }
    });
    // Note: under MinGW-w64 GCC, ScopedRestore/try-catch run on C++ exceptions but not raw Win64 SEH faults.
    ScopedRestore owner_guard([&] { restore_owner(); });
    orig(cg, notify);
}

void __fastcall detour_cluster_graph_collect_also_grant(void* cg, void* out_stats, void* local_stats) {
    ActiveCallGuard guard;
    auto orig = g_orig_cg_collect_also_grant.load();
    if (!orig) {
        return;
    }
    orig(cg, out_stats, local_stats);

    auto add_stat = g_fn_stat_container_add.load(std::memory_order_acquire);
    if (!cg || !add_stat || !out_stats || !local_stats) {
        return;
    }

    // Fast-path non-Atlas main-tree cluster jewels before taking g_reg_mutex or allocating.
    bool is_atlas_slot = false;
    guarded_access([&] {
        is_atlas_slot = atlas_cg_is_atlas_slot(cg, kClusterGraphSlotOffset, ptr_readable);
    });
    if (!is_atlas_slot) {
        return;
    }

    const auto pairs = atlas_cluster_snapshot_also_grant_pairs();
    if (!pairs || pairs->empty()) {
        return;
    }
    const size_t pair_count = pairs->size();

    try {
        // Cross-repo contract (LocalExile#2579 aligned): matches 3.29.3d sub_141F18A00, which reads
        // local_stats+0x18 and forwards raw `val` to StatContainer_Add(out_stats, target, val) with no scaling.
        std::vector<int32_t> pending_vals(pair_count, 0);
        bool                 have_vals = false;
        guarded_access([&] {
            auto* stats_iface = static_cast<uint8_t*>(local_stats) + kStatsIfaceOffset;
            if (!ptr_readable(stats_iface, sizeof(void*))) {
                return;
            }
            void* vtable = *reinterpret_cast<void**>(stats_iface);
            if (!vtable || !ptr_readable(vtable, sizeof(void*))) {
                return;
            }
            auto get_stat = *reinterpret_cast<ModsGetStatFn*>(vtable);
            if (!get_stat) {
                return;
            }
            for (size_t i = 0; i < pair_count; ++i) {
                pending_vals[i] = get_stat(stats_iface, (*pairs)[i].reused_stat_id);
            }
            have_vals = true;
        });
        if (have_vals) {
            for (size_t i = 0; i < pair_count; ++i) {
                if (pending_vals[i] != 0) {
                    add_stat(out_stats, (*pairs)[i].target_stat_id, pending_vals[i]);
                }
            }
        }
    } catch (...) {
    }
}

static void rewrite_atlas_empty_nodes(void* cg) noexcept {
    auto find_by_id = g_fn_passive_skills_find_by_id.load(std::memory_order_acquire);
    if (!cg || !find_by_id) return;
    std::vector<AtlasEmptyNodeRewriteRule> rules;
    if (atlas_cluster_copy_empty_node_rewrites(rules) == 0) return;
    if (rules.size() > kMaxAtlasEmptyNodeRewrites) {
        rules.resize(kMaxAtlasEmptyNodeRewrites);
    }
    size_t max_prefix_len = 0;
    for (const auto& rule : rules) {
        max_prefix_len = std::max(max_prefix_len, rule.source_prefix.size());
    }
    if (max_prefix_len == 0) return;
    void* resolved_rows[kMaxAtlasEmptyNodeRewrites]{};
    bool  lookup_attempted[kMaxAtlasEmptyNodeRewrites]{};
    size_t missing_targets = 0;
    size_t replaced = 0;

    guarded_access([&] {
        if (!ptr_readable(cg, 0x28)) return;
        auto* nb = *reinterpret_cast<uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
        auto* ne = *reinterpret_cast<uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
        if (!nb || !atlas_valid_span(nb, ne, 0x18, kMaxClusterGraphNodes)) return;
        const size_t n = static_cast<size_t>(ne - nb) / 0x18;
        for (size_t i = 0; i < n; ++i) {
            if (!ptr_readable(nb + i * 0x18, 0x18)) break;
            auto* ni = *reinterpret_cast<uint8_t**>(nb + i * 0x18 + 8);
            if (!ni || !ptr_writable(ni + kGraphNodeRowRefOffset, 0x10)) continue;
            auto* row = *reinterpret_cast<uint8_t**>(ni + kGraphNodeRowRefOffset);
            auto* dat_file = *reinterpret_cast<uint8_t**>(ni + kGraphNodeRowRefOffset + 8);
            if (!row || !dat_file || !ptr_readable(row, sizeof(void*))) continue;
            const auto* id_ptr = *reinterpret_cast<const wchar_t* const*>(row);
            if (!id_ptr) continue;

            // Measure available readable chars without over-reading past a short string near a page boundary.
            size_t avail = 0;
            while (avail < max_prefix_len && ptr_readable(id_ptr + avail, sizeof(wchar_t))) {
                if (id_ptr[avail] == L'\0') break;
                ++avail;
            }
            size_t best_idx = rules.size();
            if (!match_empty_node_rewrite_unlocked(rules, id_ptr, avail, best_idx)) continue;

            if (!lookup_attempted[best_idx]) {
                if (!ptr_readable(dat_file + kDatTableRowsVecOffset, sizeof(void*))) continue;
                auto* table = *reinterpret_cast<uint8_t**>(dat_file + kDatTableRowsVecOffset);
                if (!table || !ptr_readable(table + 0x20, 0x10)) continue;
                lookup_attempted[best_idx] = true;
                void* map_end = *reinterpret_cast<void**>(table + 0x28);
                struct Wsv { const wchar_t* data; size_t size; } key{
                    rules[best_idx].target_id.c_str(),
                    rules[best_idx].target_id.size(),
                };
                void* iter = nullptr;
                find_by_id(table + 0x20, &iter, &key);
                if (!iter || iter == map_end || !ptr_readable(static_cast<uint8_t*>(iter) + 0x10, sizeof(void*))) {
                    ++missing_targets;
                    continue;
                }
                resolved_rows[best_idx] = *reinterpret_cast<void**>(static_cast<uint8_t*>(iter) + 0x10);
            }
            if (!resolved_rows[best_idx]) continue;
            *reinterpret_cast<void**>(ni + kGraphNodeRowRefOffset) = resolved_rows[best_idx];
            ++replaced;
        }
    });
    try {
        if (missing_targets > 0) {
            logger_logf("WARN", "[ATLAS-CLUSTER] %zu empty-node rewrite target(s) not found in PassiveSkills table",
                        missing_targets);
        }
        if (replaced > 0) {
            logger_logf("INFO", "[ATLAS-CLUSTER] Rewrote %zu empty node(s) via registered rewrite rules",
                        replaced);
        }
    } catch (...) {
    }
}

static bool resolve_atlas_retry_target(
    void*     cg,
    void*&    out_atlas,
    uint32_t* out_slot_val,
    bool*     out_owner_is_atlas = nullptr) noexcept {
    out_atlas = nullptr;
    if (out_slot_val) *out_slot_val = UINT32_MAX;
    if (out_owner_is_atlas) *out_owner_is_atlas = false;
    void* observed_main_psg = nullptr;
    bool should_try = false;
    guarded_access([&] {
        if (!ptr_writable(cg, kClusterGraphFailedOffset + 1)) return;
        auto*      cg_bytes      = static_cast<uint8_t*>(cg);
        void*      orig_owner    = *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset);
        void*      active_atlas  = get_active_atlas_graph();
        if (out_slot_val) {
            *out_slot_val = *reinterpret_cast<const uint32_t*>(cg_bytes + kClusterGraphSlotOffset);
        }
        const uint64_t owner_vtbl =
            (orig_owner && ptr_readable(orig_owner, sizeof(uint64_t)))
                ? *reinterpret_cast<const uint64_t*>(orig_owner)
                : 0;
        const bool is_main_owner =
            orig_owner && owner_vtbl == g_vtable_psg.load(std::memory_order_relaxed);
        const uint64_t atlas_vtbl = g_vtable_atlas.load(std::memory_order_relaxed);
        const bool is_atlas_owner =
            orig_owner &&
            ((active_atlas && orig_owner == active_atlas) ||
             (atlas_vtbl != 0 && owner_vtbl == atlas_vtbl));
        if (out_owner_is_atlas) {
            *out_owner_is_atlas = is_atlas_owner;
        }
        if (is_main_owner) {
            observed_main_psg = orig_owner;
        }
        if (active_atlas && is_main_owner && active_atlas != orig_owner) {
            out_atlas = active_atlas;
            should_try = true;
        }
    });
    if (observed_main_psg) {
        g_binding.set_main_psg(observed_main_psg);
    }
    return should_try;
}

static uint8_t retry_cluster_graph_build_for_atlas(
    void*                  cg,
    void*                  atlas,
    ClusterGraphBuildFn    orig) {
    uint64_t revision = 0;
    {
        std::lock_guard<std::mutex> lock(g_pending_mutex);
        revision = g_pending.revision(atlas);
    }
    auto* cg_bytes = static_cast<uint8_t*>(cg);
    void* saved_owner = nullptr;
    uint8_t saved_failed = 0;
    bool swapped = false;
    guarded_access([&] {
        if (!ptr_writable(cg_bytes, kClusterGraphFailedOffset + 1)) return;
        saved_owner = *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset);
        saved_failed = cg_bytes[kClusterGraphFailedOffset];
        *reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset) = atlas;
        cg_bytes[kClusterGraphFailedOffset] = 0;
        swapped = true;
    });
    if (!swapped) return 0;

    // Note: under MinGW-w64 GCC, ScopedRestore runs on C++ exceptions but not raw Win64 SEH faults.
    auto restore_on_fail = [&] {
        guarded_access([&] {
            if (!ptr_writable(cg_bytes, kClusterGraphFailedOffset + 1)) return;
            auto** owner_slot = reinterpret_cast<void**>(cg_bytes + kClusterGraphOwnerOffset);
            if (*owner_slot == atlas) {
                *owner_slot = saved_owner;
                cg_bytes[kClusterGraphFailedOffset] = saved_failed;
            }
        });
    };
    ScopedRestore fail_guard([&] { restore_on_fail(); });
    const uint8_t atlas_ok = orig(cg);
    if (atlas_ok == 0) {
        return 0;
    }
    fail_guard.dismiss();

    rewrite_atlas_empty_nodes(cg);
    g_last_built_atlas_cg = cg;
    if (revision) replay_pending_atlas_cluster_allocs(cg, revision);
    return atlas_ok;
}

uint8_t __fastcall detour_cluster_graph_build(void* cg) {
    ActiveCallGuard guard;
    auto orig = g_orig_cg_build.load();
    if (!orig) {
        return 0;
    }

    void*    atlas        = nullptr;
    bool     should_retry = false;
    try {
        uint32_t slot_val = UINT32_MAX;
        bool owner_is_atlas = false;
        // For Atlas slots (>= 60), try active AtlasPassiveSkillGraph FIRST: stock ClusterGraph_Build
        // null-derefs a missing nested proxy slot when run against main_psg.
        // If cg->owner is already Atlas, call orig directly; otherwise fail closed when active_atlas is unavailable.
        should_retry = resolve_atlas_retry_target(cg, atlas, &slot_val, &owner_is_atlas);
        const AtlasClusterBuildAction action =
            atlas_cluster_build_action(slot_val, owner_is_atlas, should_retry, atlas != nullptr);
        if (action == AtlasClusterBuildAction::FailClosed) {
            return 0;
        }
        if (action == AtlasClusterBuildAction::RetryWithAtlas) {
            return retry_cluster_graph_build_for_atlas(cg, atlas, orig);
        }
    } catch (...) {
        return 0;
    }

    const uint8_t ok = orig(cg);
    if (ok != 0) {
        return ok;
    }

    if (should_retry && atlas) {
        try {
            void* retry_atlas = nullptr;
            if (resolve_atlas_retry_target(cg, retry_atlas, nullptr) && retry_atlas) {
                return retry_cluster_graph_build_for_atlas(cg, retry_atlas, orig);
            }
        } catch (...) {
            return 0;
        }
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
    ActiveCallGuard guard;
    auto orig = g_orig_for_each_cg.load();
    void* view_psg = nullptr;
    guarded_access([&] {
        if (!ptr_readable(psg, kPsgClusterGraphsHeadOffset + sizeof(void*)) ||
            !ptr_readable(std_fn, 0x40)) {
            return;
        }
        // MSVC std::function layout: [fn + 0x38] is _Impl*.
        void* impl = *reinterpret_cast<void**>(static_cast<uint8_t*>(std_fn) + 0x38);
        view_psg   = resolve_for_each_view_psg(impl);
    });
    if (!view_psg) {
        // Fail open to stock ForEachClusterGraph for unrecognized callers or unreadable layouts.
        if (orig) {
            orig(psg, std_fn);
        }
        return;
    }

    using InvokeFn  = void(__fastcall*)(void* impl_ptr, void* cg_ptr_slot);
    using DestroyFn = void(__fastcall*)(void* impl_ptr, uint8_t deallocate);

    atlas_visit_owned([&] {
        void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(psg) + kPsgClusterGraphsHeadOffset);
        if (ptr_readable(head, sizeof(void*))) {
            void** node  = reinterpret_cast<void**>(*head);
            size_t guard = 0;
            while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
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

    }, [&] {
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
    });
}

bool cluster_graph_matches_atlas(const void* cg, const void* atlas) noexcept {
    if (!cg || !atlas || !ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) {
        return false;
    }
    const void* owner = *reinterpret_cast<const void* const*>(
        static_cast<const uint8_t*>(cg) + kClusterGraphOwnerOffset);
    if (owner == atlas) {
        return true;
    }
    if (!owner || !ptr_readable(owner, kGraphPsgOffset + sizeof(void*)) ||
        !ptr_readable(atlas, kGraphPsgOffset + sizeof(void*))) {
        return false;
    }
    const void* owner_psg = *reinterpret_cast<const void* const*>(
        static_cast<const uint8_t*>(owner) + kGraphPsgOffset);
    const void* atlas_psg = *reinterpret_cast<const void* const*>(
        static_cast<const uint8_t*>(atlas) + kGraphPsgOffset);
    return atlas_cluster_owner_matches_atlas(owner, atlas, owner_psg, atlas_psg);
}

void* find_cluster_node_in_psg_graphs(void* main_psg, void* atlas, uint16_t id) noexcept {
    if (!main_psg || !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return nullptr;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cluster_graph_matches_atlas(cg, atlas)) {
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
            if (nb && atlas_valid_span(nb, ne, 0x18, kMaxClusterGraphNodes)) {
                const size_t n = static_cast<size_t>(ne - nb) / 0x18;
                for (size_t i = 0; i < n; ++i) {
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

bool cluster_graph_contains_node(void* cg, void* target_node) noexcept {
    if (!cg || !target_node || !ptr_readable_cached(cg, 0x28)) return false;
    const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
    const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
    if (!nb || !atlas_valid_span(nb, ne, 0x18, kMaxClusterGraphNodes)) return false;
    const size_t n = static_cast<size_t>(ne - nb) / 0x18;
    for (size_t i = 0; i < n; ++i) {
        if (!ptr_readable_cached(nb + i * 0x18, 0x18)) return false;
        void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
        if (ni == target_node) return true;
    }
    return false;
}

void* find_cluster_node_owner_cg(void* main_psg, void* atlas, void* target_node) noexcept {
    if (!main_psg || !atlas || !target_node ||
        !ptr_readable_cached(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable_cached(head, sizeof(void*))) return nullptr;
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable_cached(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cluster_graph_matches_atlas(cg, atlas) &&
            cluster_graph_contains_node(cg, target_node)) {
            return cg;
        }
        node = reinterpret_cast<void**>(*node);
    }
    return nullptr;
}

void* find_atlas_cluster_node_unlocked(void* atlas, uint16_t id, uint8_t is_cluster, const NodeRef* ref) {
    // Verified 3.29.3d PSG_FindNode (0x141efe330): when is_cluster != 0 it jumps to sub_141EFE7D0(psg, id)
    // and ignores r9 (ref->row), so passing ref through is safe for cluster node lookups.
    void* main_psg = get_main_psg();
    auto  fn       = g_fn_psg_find_node.load(std::memory_order_acquire);
    if (main_psg && fn) {
        void* found = fn(main_psg, id, is_cluster, ref);
        if (found) {
            return found;
        }
    }
    return find_cluster_node_in_psg_graphs(main_psg, atlas, id);
}

void* __fastcall detour_atlas_find_node(void* atlas, uint16_t id, uint8_t is_cluster, const NodeRef* ref) {
    ActiveCallGuard guard;
    if (is_cluster != 0) {
        void* found = nullptr;
        guarded_access([&] { found = find_atlas_cluster_node_unlocked(atlas, id, is_cluster, ref); });
        return found;
    }
    auto orig = g_orig_atlas_find_node.load();
    return orig ? orig(atlas, id, is_cluster, ref) : nullptr;
}

uint8_t __fastcall detour_atlas_can_allocate(void* atlas, const NodeRef* ref, uint8_t ignore_alloc) {
    ActiveCallGuard guard;
    auto orig = g_orig_atlas_can_alloc.load();
    if (!orig) {
        return 0;
    }
    const uint8_t stock = orig(atlas, ref, ignore_alloc);
    if (stock != 0) {
        return stock;
    }

    uint8_t allowed = 0;
    try {
        std::vector<AtlasClusterNeighbor> neighbors;
        std::vector<uint16_t>             nb_ids;
        const uint16_t*                   alloc_begin = nullptr;
        const uint16_t*                   alloc_end   = nullptr;
        std::vector<uint16_t>             alloc_copy;
        int32_t                           unspent = 0;
        uint16_t                          target_id = 0;
        bool                              ready = false;
        // Pre-reserve outside guarded_access so VEH recovery never skips heap allocator unwinding.
        neighbors.reserve(64);
        nb_ids.reserve(64);
        alloc_copy.reserve(kMaxAllocatedNodes);

        guarded_access([&] {
            if (!ref || !ptr_readable(ref, sizeof(NodeRef)) || ref->is_cluster == 0 || !ref->row) {
                return;
            }
            if (!ptr_readable(atlas, kAtlasTotalPointsOffset + sizeof(int32_t))) {
                return;
            }

            if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) {
                return;
            }

            const auto*   atlas_bytes = static_cast<const uint8_t*>(atlas);
            const int32_t alloc_count = alloc_begin ? static_cast<int32_t>(alloc_end - alloc_begin) : 0;
            const int32_t total_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasTotalPointsOffset);
            const int32_t bonus_pts   = *reinterpret_cast<const int32_t*>(atlas_bytes + kAtlasBonusPointsOffset);
            unspent = atlas_unspent_points(total_pts, alloc_count, bonus_pts);

            if (unspent <= 0) {
                return;
            }
            target_id = ref->graph_id;
            if (!ignore_alloc && atlas_allocated_contains(alloc_begin, alloc_end, target_id)) {
                return;
            }

            void* node = find_atlas_cluster_node_unlocked(atlas, target_id, 1, ref);
            if (!node) {
                return;
            }

            if (!collect_graph_node_neighbors(node, neighbors)) return;
            if (neighbors.size() > nb_ids.capacity()) return;
            for (const auto& nb : neighbors) {
                nb_ids.push_back(nb.id);
            }
            if (alloc_begin && alloc_end > alloc_begin) {
                if (static_cast<size_t>(alloc_end - alloc_begin) > alloc_copy.capacity()) return;
                alloc_copy.assign(alloc_begin, alloc_end);
            }
            ready = true;
        });

        if (ready) {
            const uint16_t* ab = alloc_copy.empty() ? nullptr : alloc_copy.data();
            const uint16_t* ae = alloc_copy.empty() ? nullptr : alloc_copy.data() + alloc_copy.size();
            const bool ok = atlas_can_allocate_cluster_node(
                ab, ae, unspent, target_id, nb_ids.data(), nb_ids.size(), ignore_alloc != 0);
            allowed = ok ? 1 : 0;
        }
    } catch (...) {
        allowed = 0;
    }
    return allowed;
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

void replay_pending_atlas_cluster_allocs(void* cg, uint64_t revision, void* view, bool refresh_layout) {
    auto alloc = g_fn_atlas_alloc_internal.load();
    if (!alloc) return;
    void* atlas = nullptr;
    std::vector<std::pair<uint16_t, NodeRef>> candidates;
    bool span_ok = false;
    guarded_access([&] {
        if (!ptr_readable(cg, kClusterGraphOwnerOffset + sizeof(void*))) return;
        auto* bytes = static_cast<uint8_t*>(cg);
        void* owner = *reinterpret_cast<void**>(bytes + kClusterGraphOwnerOffset);
        // Cold build can precede preset selection; only an attached view can borrow matching .psg geometry.
        if (!ptr_readable(owner, kGraphPsgOffset + sizeof(void*))) return;
        void* active = get_active_atlas_graph();
        if (!active || !ptr_readable(active, kGraphPsgOffset + sizeof(void*))) return;
        void* owner_psg  = *reinterpret_cast<void**>(static_cast<uint8_t*>(owner) + kGraphPsgOffset);
        void* active_psg = *reinterpret_cast<void**>(static_cast<uint8_t*>(active) + kGraphPsgOffset);
        if (!atlas_replay_matches(owner, view, active, owner_psg, active_psg)) return;
        const auto* begin = *reinterpret_cast<const uint8_t**>(bytes + 0x18);
        const auto* end   = *reinterpret_cast<const uint8_t**>(bytes + 0x20);
        if (!begin ||
            !atlas_valid_span(begin, end, 0x18, kMaxClusterGraphNodes) ||
            !ptr_readable(begin, end - begin)) {
            return;
        }
        atlas = active;
        const size_t count = static_cast<size_t>(end - begin) / 0x18;
        candidates.reserve(count);
        for (size_t i = 0; i < count; ++i) {
            void*    node = *reinterpret_cast<void* const*>(begin + i * 0x18 + 8);
            uint16_t id   = 0;
            NodeRef  ref{};
            if (ptr_readable(node, 0x94) && read_cluster_node_id_checked(node, id) &&
                build_cluster_node_ref(node, id, ref)) {
                candidates.emplace_back(id, ref);
            }
        }
        span_ok = true;
    });
    if (!span_ok || !atlas) return;
    {
        std::lock_guard<std::mutex> lock(g_pending_mutex);
        if (g_pending.revision(atlas) != revision) return;
    }

    bool changed = false;
    for (const auto& [id, ref] : candidates) {
        bool already_allocated = false;
        bool range_ok = false;
        guarded_access([&] {
            const uint16_t *b = nullptr, *e = nullptr;
            if (!read_atlas_allocated_range(atlas, b, e)) return;
            already_allocated = atlas_allocated_contains(b, e, id);
            range_ok = true;
        });
        if (!range_ok) return;
        {
            std::lock_guard<std::mutex> lock(g_pending_mutex);
            if (g_binding.snapshot().active_atlas != atlas) return;
            if (!g_pending.take(atlas, revision, id)) continue;
        }
        if (!already_allocated) {
            alloc(atlas, nullptr, &ref);
            changed = true;
        }
    }
    if (changed) {
        {
            std::lock_guard<std::mutex> lock(g_pending_mutex);
            if (g_pending.revision(atlas) != revision || g_binding.snapshot().active_atlas != atlas) return;
        }
        notify_unspent_points(atlas);
        if (refresh_layout) {
            void* renderer = nullptr;
            if (guarded_access([&] { renderer = get_validated_atlas_renderer(atlas); }) && renderer) {
                refresh_graph_renderer_layout(renderer);
            }
        }
    }
}

void __fastcall detour_atlas_sync_from_server(void* atlas, const void* nodes_vec, uint32_t respec, uint32_t total) {
    ActiveCallGuard guard;
    auto orig = g_orig_atlas_sync.load();
    if (!orig) {
        return;
    }
    auto alloc_fn   = g_fn_atlas_alloc_internal.load(std::memory_order_acquire);
    auto dealloc_fn = g_fn_atlas_dealloc_internal.load(std::memory_order_acquire);
    if (!alloc_fn || !dealloc_fn) {
        orig(atlas, nodes_vec, respec, total);
        return;
    }

    try {
        size_t srv_cnt = 0;
        size_t cur_cnt = 0;
        bool spans_ok = false;
        guarded_access([&] {
            if (!atlas || !nodes_vec ||
                !ptr_readable_cached(atlas, kAtlasAllocatedEndOffset + sizeof(void*)) ||
                !ptr_readable_cached(nodes_vec, 2 * sizeof(void*))) {
                return;
            }
            const uint16_t* srv_begin = *reinterpret_cast<const uint16_t* const*>(nodes_vec);
            const uint16_t* srv_end   = *reinterpret_cast<const uint16_t* const*>(static_cast<const uint8_t*>(nodes_vec) + sizeof(void*));
            if (!atlas_valid_span(srv_begin, srv_end, sizeof(uint16_t), kMaxAllocatedNodes)) return;
            const size_t sc = srv_begin ? static_cast<size_t>(srv_end - srv_begin) : 0;
            if (sc && !ptr_readable_cached(srv_begin, sc * sizeof(uint16_t))) return;

            const uint16_t *cur_b = nullptr, *cur_e = nullptr;
            if (!read_atlas_allocated_range(atlas, cur_b, cur_e)) return;
            auto* end_field = static_cast<uint8_t*>(atlas) + kAtlasAllocatedEndOffset;
            const size_t cc = cur_b ? static_cast<size_t>(cur_e - cur_b) : 0;
            if (!ptr_writable(end_field, sizeof(void*)) ||
                (cc && !ptr_writable(cur_b, cc * sizeof(uint16_t)))) return;

            srv_cnt = sc;
            cur_cnt = cc;
            spans_ok = true;
        });
        if (!spans_ok) return;

        std::vector<uint16_t> static_nodes, cluster_nodes, old_clusters;
        static_nodes.reserve(srv_cnt);
        cluster_nodes.reserve(srv_cnt);
        old_clusters.reserve(cur_cnt);
        bool pre_ok = false;
        guarded_access([&] {
            const uint16_t* srv_begin = *reinterpret_cast<const uint16_t* const*>(nodes_vec);
            const uint16_t* srv_end   = *reinterpret_cast<const uint16_t* const*>(static_cast<const uint8_t*>(nodes_vec) + sizeof(void*));
            if (!atlas_valid_span(srv_begin, srv_end, sizeof(uint16_t), kMaxAllocatedNodes)) return;
            const size_t sc = srv_begin ? static_cast<size_t>(srv_end - srv_begin) : 0;
            if (sc > srv_cnt || (sc && !ptr_readable_cached(srv_begin, sc * sizeof(uint16_t)))) return;

            const uint16_t *cur_b = nullptr, *cur_e = nullptr;
            if (!read_atlas_allocated_range(atlas, cur_b, cur_e)) return;
            const size_t cc = cur_b ? static_cast<size_t>(cur_e - cur_b) : 0;
            if (cc > cur_cnt || (cc && !ptr_writable(cur_b, cc * sizeof(uint16_t)))) return;

            atlas_partition_ids(srv_begin, sc, [&](uint16_t id) { return find_static_atlas_node(atlas, id); },
                                static_nodes, cluster_nodes);
            for (size_t i = 0; i < cc; ++i) {
                if (!find_static_atlas_node(atlas, cur_b[i])) old_clusters.push_back(cur_b[i]);
            }
            pre_ok = true;
        });
        if (!pre_ok) return;

        uint64_t revision = 0;
        {
            std::lock_guard<std::mutex> lock(g_pending_mutex);
            revision = g_pending.replace(atlas);
        }

        // Stock sync cannot remove a non-static ID. Give built nodes their normal refund first.
        bool stripped_ok = true;
        if (!old_clusters.empty()) {
            std::vector<NodeRef> dealloc_refs;
            dealloc_refs.reserve(old_clusters.size());
            bool prep_ok = guarded_access([&] {
                void* main_psg = get_main_psg();
                for (auto id : old_clusters) {
                    NodeRef ref{};
                    if (build_cluster_node_ref(find_cluster_node_in_psg_graphs(main_psg, atlas, id), id, ref)) {
                        dealloc_refs.push_back(ref);
                    }
                }
            });
            if (!prep_ok) return;
            for (auto& ref : dealloc_refs) {
                dealloc_fn(atlas, &ref);
            }
            stripped_ok = false;
            guarded_access([&] {
                const uint16_t *cur_b = nullptr, *cur_e = nullptr;
                if (!read_atlas_allocated_range(atlas, cur_b, cur_e)) return;
                auto* end_field = static_cast<uint8_t*>(atlas) + kAtlasAllocatedEndOffset;
                const size_t left = cur_b ? static_cast<size_t>(cur_e - cur_b) : 0;
                if (left && !ptr_writable(cur_b, left * sizeof(uint16_t))) return;
                auto* data = const_cast<uint16_t*>(cur_b);
                size_t write = 0;
                for (size_t i = 0; i < left; ++i) {
                    if (!find_static_atlas_node(atlas, data[i])) continue;
                    if (write != i) data[write] = data[i];
                    ++write;
                }
                if (write != left) *reinterpret_cast<uint16_t**>(end_field) = data + write;
                stripped_ok = true;
            });
        }
        if (!stripped_ok) return;

        // Run stock SyncFromServer outside guarded_access so stock C++ exceptions unwind cleanly.
        const uint16_t*   s_first = static_nodes.empty() ? nullptr : static_nodes.data();
        const uint16_t*   s_last  = static_nodes.empty() ? nullptr : (static_nodes.data() + static_nodes.size());
        MsvcU16VectorView static_vec_view{s_first, s_last, s_last};
        orig(atlas, &static_vec_view, respec, total);
        {
            std::lock_guard<std::mutex> lock(g_pending_mutex);
            if (g_pending.revision(atlas) != revision) return;
        }

        bool added_any_cluster = false;
        std::vector<uint16_t> remaining_clusters;
        if (!cluster_nodes.empty()) {
            remaining_clusters.reserve(cluster_nodes.size());
            std::vector<NodeRef> alloc_refs;
            alloc_refs.reserve(cluster_nodes.size());
            bool apply_ok = false;
            guarded_access([&] {
                void* main_psg = get_main_psg();
                for (uint16_t cid : cluster_nodes) {
                    void*   cnode = find_cluster_node_in_psg_graphs(main_psg, atlas, cid);
                    NodeRef ref{};
                    if (build_cluster_node_ref(cnode, cid, ref)) {
                        alloc_refs.push_back(ref);
                    } else {
                        remaining_clusters.push_back(cid);
                    }
                }
                apply_ok = true;
            });
            if (!apply_ok) return;
            for (auto& ref : alloc_refs) {
                alloc_fn(atlas, nullptr, &ref);
                added_any_cluster = true;
            }
        }
        {
            std::lock_guard<std::mutex> lock(g_pending_mutex);
            if (!g_pending.publish(atlas, revision, remaining_clusters)) return;
        }

        if (!old_clusters.empty() || added_any_cluster) {
            notify_unspent_points(atlas);
            void* renderer = nullptr;
            if (guarded_access([&] { renderer = get_validated_atlas_renderer(atlas); }) && renderer) {
                refresh_graph_renderer_layout(renderer);
            }
        }
    } catch (...) {
        // Swallow allocation failures across native detour boundary.
    }
}

uint32_t __fastcall detour_atlas_get_gold_respec_cost(void* atlas) {
    ActiveCallGuard guard;
    auto orig = g_orig_atlas_gold_respec.load();
    if (!orig) {
        return 0;
    }

    enum class RespecPath { Fail, DelegateStock, ComputeCustom };
    RespecPath path = RespecPath::Fail;
    uint32_t custom_cost = 0;

    guarded_access([&] {
        const uint16_t* alloc_begin = nullptr;
        const uint16_t* alloc_end   = nullptr;
        if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) return;
        if (alloc_begin == alloc_end) {
            path = RespecPath::DelegateStock;
            return;
        }

        // Fast path: if all allocated IDs are static Atlas nodes, delegate directly to stock.
        const size_t count = static_cast<size_t>(alloc_end - alloc_begin);
        bool has_cluster = false;
        for (size_t i = 0; i < count; ++i) {
            if (find_static_atlas_node(atlas, alloc_begin[i]) == nullptr) {
                has_cluster = true;
                break;
            }
        }
        if (!has_cluster) {
            path = RespecPath::DelegateStock;
            return;
        }

        // Non-mutating exact computation matching 3.29.3d Atlas_GetGoldRespecCost (0x141ef5b10):
        // never swaps atlas+0x178/+0x180 pointers, handles cluster IDs safely, and guards uint32 overflow.
        auto get_cfg = g_fn_get_gold_respec_config.load(std::memory_order_acquire);
        if (!get_cfg) return;
        const uint8_t* cfg = get_cfg();
        if (!cfg || !ptr_readable(cfg, kGoldRespecUnitCostOffset + sizeof(uint32_t))) return;
        const uint64_t unit_cost = *reinterpret_cast<const uint32_t*>(cfg + kGoldRespecUnitCostOffset);
        void*          main_psg  = get_main_psg();
        uint64_t       total     = 0;

        for (size_t i = 0; i < count; ++i) {
            void* node = find_static_atlas_node(atlas, alloc_begin[i]);
            const bool is_cluster_node = (node == nullptr);
            if (!node && main_psg) {
                node = find_cluster_node_in_psg_graphs(main_psg, atlas, alloc_begin[i]);
            }
            uint64_t mult = is_cluster_node ? 0 : 1;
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
                custom_cost = std::numeric_limits<uint32_t>::max();
                path = RespecPath::ComputeCustom;
                return;
            }
            total += add;
        }

        custom_cost = static_cast<uint32_t>(total);
        path = RespecPath::ComputeCustom;
    });

    if (path == RespecPath::DelegateStock) return orig(atlas);
    return path == RespecPath::ComputeCustom ? custom_cost : 0;
}

bool has_atlas_cluster_attached_to_socket(
    void*    main_psg,
    void*    atlas,
    uint16_t socket_id,
    bool     socket_is_cluster,
    void*    exclude_cg = nullptr) noexcept {
    if (!main_psg || !atlas || !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return false;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return false;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cg && cg != exclude_cg && cluster_graph_matches_atlas(cg, atlas)) {
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
            if (nb && atlas_valid_span(nb, ne, 0x18, kMaxClusterGraphNodes)) {
                const size_t n = static_cast<size_t>(ne - nb) / 0x18;
                for (size_t i = 0; i < n; ++i) {
                    if (!ptr_readable(nb + i * 0x18, 0x18)) {
                        break;
                    }
                    void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
                    if (!ni) continue;
                    bool attached = false;
                    visit_graph_neighbors(ni, [&](void* adj) {
                        if (!adj || !ptr_readable(adj, kGraphNodeClusterIndexOffset + sizeof(int32_t))) {
                            return true;
                        }
                        const int32_t cidx = *reinterpret_cast<const int32_t*>(
                            static_cast<const uint8_t*>(adj) + kGraphNodeClusterIndexOffset);
                        if (!socket_is_cluster) {
                            if (cidx == -1 && ptr_readable(adj, kGraphNodeRowRefOffset + sizeof(void*))) {
                                const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(
                                    static_cast<const uint8_t*>(adj) + kGraphNodeRowRefOffset);
                                if (row && ptr_readable(row, kPassiveRowGraphIdOffset + sizeof(uint16_t)) &&
                                    *reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset) == socket_id) {
                                    attached = true;
                                    return false;
                                }
                            }
                        } else if (cidx != -1) {
                            uint16_t cid = 0;
                            if (read_cluster_node_id_checked(adj, cid) && cid == socket_id) {
                                attached = true;
                                return false;
                            }
                        }
                        return true;
                    });
                    if (attached) return true;
                }
            }
        }
        node = reinterpret_cast<void**>(*node);
    }
    return false;
}

uint8_t __fastcall detour_atlas_can_refund(void* atlas, const NodeRef* ref) {
    ActiveCallGuard guard;
    auto orig = g_orig_atlas_can_refund.load();
    if (!orig) {
        return 0;
    }

    enum class RefundPath { Deny, Allow, DelegateStock, EvalStatic, EvalCluster };
    RefundPath path = RefundPath::Deny;

    try {
        struct StaticAdjEntry {
            uint16_t id       = 0;
            uint32_t offset   = 0;
            uint32_t count    = 0;
            bool     adj_root = false;
        };
        struct ClusterAdjEntry {
            uint16_t id     = 0;
            uint32_t offset = 0;
            uint32_t count  = 0;
        };

        std::vector<AtlasClusterNeighbor>     neighbors;
        std::vector<uint16_t>                 alloc_copy;
        std::vector<uint16_t>                 static_alloc;
        std::vector<uint16_t>                 static_adj_nbs;
        std::vector<StaticAdjEntry>           static_adj;
        std::vector<uint16_t>                 tmp_static_nbs;
        std::vector<AtlasClusterNodeNeighbor> nb_owners;
        std::vector<AtlasClusterNeighbor>     cluster_adj_nbs;
        std::vector<ClusterAdjEntry>          cluster_adj;
        uint16_t                              target_id = 0;

        // Pre-reserve outside guarded_access so VEH recovery never skips heap allocator unwinding.
        neighbors.reserve(256);
        alloc_copy.reserve(kMaxAllocatedNodes);
        static_alloc.reserve(kMaxAllocatedNodes);
        static_adj_nbs.reserve(32768);
        static_adj.reserve(kMaxAllocatedNodes);
        tmp_static_nbs.reserve(256);
        nb_owners.reserve(256);
        cluster_adj_nbs.reserve(32768);
        cluster_adj.reserve(kMaxAllocatedNodes);

        const bool guard_ok = guarded_access([&] {
            if (!ref || !ptr_readable(ref, sizeof(NodeRef)) || !ref->row) {
                return;
            }

            const uint16_t* alloc_begin = nullptr;
            const uint16_t* alloc_end   = nullptr;
            if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) {
                return;
            }
            target_id = ref->graph_id;

            // Case 1: Normal static Atlas node.
            if (ref->is_cluster == 0) {
                // 1a. Jewel socket -> refuse refund if an expanded cluster jewel is attached.
                if (!ptr_readable(ref->row, kPassiveRowIsJewelSocketOff + 1)) return;
                if (*(ref->row + kPassiveRowIsJewelSocketOff) != 0) {
                    if (has_atlas_cluster_attached_to_socket(get_main_psg(), atlas, target_id, false)) {
                        return;
                    }
                    void* socket_node = find_static_atlas_node(atlas, target_id);
                    neighbors.clear();
                    if (!collect_graph_node_neighbors(socket_node, neighbors)) return;
                    const bool has_cluster = std::any_of(
                        neighbors.begin(), neighbors.end(), [](const AtlasClusterNeighbor& n) { return n.is_cluster; });
                    if (atlas_should_block_socket_refund(true, has_cluster)) return;
                }

                // 1b. Partition allocated IDs into static vs cluster.
                //     If no cluster nodes are allocated, stock Atlas_CanRefund works natively.
                //     If cluster nodes ARE allocated, stock Atlas_CanRefund fails on 0x141f14c20(static_psg, cluster_id),
                //     so snapshot static adjacency inside guarded_access and run BFS outside it.
                const size_t count = alloc_begin ? static_cast<size_t>(alloc_end - alloc_begin) : 0;
                if (count > static_alloc.capacity()) return;
                bool has_cluster = false;
                for (size_t i = 0; i < count; ++i) {
                    if (find_static_atlas_node(atlas, alloc_begin[i]) != nullptr) {
                        static_alloc.push_back(alloc_begin[i]);
                    } else {
                        has_cluster = true;
                    }
                }
                if (!has_cluster) {
                    path = RefundPath::DelegateStock;
                    return;
                }

                if (!ptr_readable(atlas, kAtlasStartRowOffset + sizeof(void*))) return;
                const auto* start_row = *reinterpret_cast<const uint8_t* const*>(
                    static_cast<const uint8_t*>(atlas) + kAtlasStartRowOffset);
                if (static_alloc.size() > static_adj.capacity()) return;
                for (uint16_t nid : static_alloc) {
                    void* n = find_static_atlas_node(atlas, nid);
                    tmp_static_nbs.clear();
                    bool adj_root = false;
                    if (!n || !collect_static_node_neighbors_and_root(start_row, n, tmp_static_nbs, adj_root)) {
                        return;
                    }
                    const size_t off_sz = static_adj_nbs.size();
                    if (off_sz > std::numeric_limits<uint32_t>::max() ||
                        tmp_static_nbs.size() > std::numeric_limits<uint32_t>::max() ||
                        off_sz + tmp_static_nbs.size() > static_adj_nbs.capacity()) {
                        return;
                    }
                    const uint32_t off = static_cast<uint32_t>(off_sz);
                    static_adj_nbs.insert(static_adj_nbs.end(), tmp_static_nbs.begin(), tmp_static_nbs.end());
                    static_adj.push_back({nid, off, static_cast<uint32_t>(tmp_static_nbs.size()), adj_root});
                }
                path = RefundPath::EvalStatic;
                return;
            }

            // Case 2: Atlas cluster node -> validate nested socket guard, then snapshot cluster adjacency.
            if (!atlas_allocated_contains(alloc_begin, alloc_end, target_id)) {
                return;
            }

            if (!ptr_readable(ref->row, kPassiveRowIsJewelSocketOff + 1)) return;
            if (*(ref->row + kPassiveRowIsJewelSocketOff) != 0) {
                void* socket_node = find_atlas_cluster_node_unlocked(atlas, target_id, 1, ref);
                void* socket_cg   = find_cluster_node_owner_cg(get_main_psg(), atlas, socket_node);
                if (!socket_node || !socket_cg) return;
                nb_owners.clear();
                const bool ok = visit_graph_neighbors(socket_node, [&](void* nb) {
                    if (!ptr_readable(nb, kGraphNodeClusterIndexOffset + sizeof(int32_t))) return false;
                    if (nb_owners.size() >= nb_owners.capacity()) return false;
                    const bool is_cluster =
                        *reinterpret_cast<const int32_t*>(
                            static_cast<const uint8_t*>(nb) + kGraphNodeClusterIndexOffset) != -1;
                    void* owner_cg = nullptr;
                    if (is_cluster) {
                        owner_cg = cluster_graph_contains_node(socket_cg, nb) ? socket_cg : nullptr;
                    }
                    nb_owners.push_back({is_cluster, owner_cg});
                    return true;
                });
                if (!ok) return;
                if (atlas_should_block_nested_socket_refund(true, socket_cg, nb_owners)) return;
                if (has_atlas_cluster_attached_to_socket(get_main_psg(), atlas, target_id, true, socket_cg)) return;
            }

            if (alloc_begin && alloc_end > alloc_begin) {
                if (static_cast<size_t>(alloc_end - alloc_begin) > alloc_copy.capacity()) return;
                alloc_copy.assign(alloc_begin, alloc_end);
            }
            if (alloc_copy.size() > cluster_adj.capacity()) return;
            for (uint16_t nid : alloc_copy) {
                if (find_static_atlas_node(atlas, nid) != nullptr) continue;
                void* n = find_cluster_node_in_psg_graphs(get_main_psg(), atlas, nid);
                if (!n) continue;
                neighbors.clear();
                if (!collect_graph_node_neighbors(n, neighbors)) return;
                const size_t off_sz = cluster_adj_nbs.size();
                if (off_sz > std::numeric_limits<uint32_t>::max() ||
                    neighbors.size() > std::numeric_limits<uint32_t>::max() ||
                    off_sz + neighbors.size() > cluster_adj_nbs.capacity()) {
                    return;
                }
                const uint32_t off = static_cast<uint32_t>(off_sz);
                cluster_adj_nbs.insert(cluster_adj_nbs.end(), neighbors.begin(), neighbors.end());
                cluster_adj.push_back({nid, off, static_cast<uint32_t>(neighbors.size())});
            }
            path = RefundPath::EvalCluster;
        });

        if (!guard_ok) {
            return 0;
        }
        if (path == RefundPath::EvalStatic) {
            auto get_static_neighbors = [&](uint16_t nid, std::vector<uint16_t>& out, bool& adj_root) {
                for (const auto& entry : static_adj) {
                    if (entry.id == nid) {
                        adj_root = entry.adj_root;
                        out.assign(static_adj_nbs.begin() + entry.offset,
                                   static_adj_nbs.begin() + entry.offset + entry.count);
                        return true;
                    }
                }
                return false;
            };
            path = atlas_can_refund_static_node(static_alloc, target_id, get_static_neighbors)
                       ? RefundPath::Allow
                       : RefundPath::Deny;
        } else if (path == RefundPath::EvalCluster) {
            auto get_neighbors = [&](uint16_t nid, std::vector<AtlasClusterNeighbor>& out) {
                for (const auto& entry : cluster_adj) {
                    if (entry.id == nid) {
                        out.assign(cluster_adj_nbs.begin() + entry.offset,
                                   cluster_adj_nbs.begin() + entry.offset + entry.count);
                        return true;
                    }
                }
                return false;
            };
            const uint16_t* ab = alloc_copy.empty() ? nullptr : alloc_copy.data();
            const uint16_t* ae = alloc_copy.empty() ? nullptr : alloc_copy.data() + alloc_copy.size();
            path = atlas_can_refund_cluster_node(ab, ae, target_id, get_neighbors)
                       ? RefundPath::Allow
                       : RefundPath::Deny;
        }
    } catch (...) {
        path = RefundPath::Deny;
    }

    if (path == RefundPath::DelegateStock) return orig(atlas, ref);
    return path == RefundPath::Allow ? 1 : 0;
}

bool is_atlas_jewel_socket_node(void* ui_node) noexcept {
    if (!ui_node || !ptr_readable(ui_node, kUiNodeRowSlotOffset + sizeof(void*))) {
        return false;
    }
    void* holder = *reinterpret_cast<void* const*>(
        static_cast<const uint8_t*>(ui_node) + kUiNodeRowSlotOffset);
    if (!holder || !ptr_readable(holder, sizeof(void*) * 2)) {
        return false;
    }
    const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(
        static_cast<const uint8_t*>(holder) + 0x08);
    if (!row || !ptr_readable(row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
        return false;
    }
    const int32_t skill_type = *reinterpret_cast<const int32_t*>(row + kPassiveRowSkillTypeOffset);
    const uint8_t is_jewel   = *(row + kPassiveRowIsJewelSocketOff);
    return atlas_should_redirect_jewel_socket_feedback(skill_type, is_jewel);
}

void* __fastcall detour_get_node_alloc_video(void* ui_node, void* out_video) {
    ActiveCallGuard guard;
    auto orig = g_orig_get_node_alloc_video.load();
    if (!orig) return out_video;

    bool redirect = false;
    guarded_access([&] {
        redirect = is_atlas_jewel_socket_node(ui_node);
    });

    if (redirect && out_video && ptr_writable(out_video, sizeof(NodeAllocVideoResult))) {
        static constexpr wchar_t kAtlasJewelClickVideo[] = L"Art/Videos/PassiveClick_JewelCluster.bk2";
        auto* res     = static_cast<NodeAllocVideoResult*>(out_video);
        res->enabled  = 1;
        res->pad[0] = res->pad[1] = res->pad[2] = 0;
        res->width    = 512.0f; // 0x44000000
        res->height   = 512.0f; // 0x44000000
        res->pad2     = 0;
        res->path     = kAtlasJewelClickVideo;
        res->path_len = (sizeof(kAtlasJewelClickVideo) / sizeof(wchar_t)) - 1; // 40
        return out_video;
    }
    return orig(ui_node, out_video);
}

void* __fastcall detour_get_node_alloc_sounds(void* ui_node, void* out_sounds) {
    ActiveCallGuard guard;
    auto orig = g_orig_get_node_alloc_sounds.load();
    if (!orig) return out_sounds;

    void* ret = orig(ui_node, out_sounds);

    bool redirect = false;
    guarded_access([&] {
        redirect = is_atlas_jewel_socket_node(ui_node);
    });

    if (redirect && out_sounds) {
        static constexpr std::wstring_view kAtlasTravelSound =
            L"Audio/Sound Effects/UI/Atlas/AtlasPassiveTree/AtlasPassiveTravel.ogg";
        static constexpr std::wstring_view kJewelSocketSound =
            L"Audio/Sound Effects/UI/PassiveTree/PassiveTreeJewel.ogg";
        guarded_access([&] {
            atlas_rewrite_msvc_wstring_if_shorter(
                static_cast<AtlasMsvcWstring*>(out_sounds),
                kAtlasTravelSound,
                kJewelSocketSound,
                [](const void* p, size_t n) noexcept { return ptr_writable(p, n); });
        });
    }
    return ret;
}

void* find_atlas_cluster_graph_by_slot(void* main_psg, void* atlas, uint32_t slot_index) noexcept {
    if (!main_psg || !atlas || !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return nullptr;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return nullptr;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cg && cluster_graph_matches_atlas(cg, atlas) &&
            ptr_readable(cg, kClusterGraphSlotOffset + sizeof(uint32_t)) &&
            *reinterpret_cast<const uint32_t*>(static_cast<const uint8_t*>(cg) + kClusterGraphSlotOffset) == slot_index) {
            return cg;
        }
        node = reinterpret_cast<void**>(*node);
    }
    return nullptr;
}

bool cluster_graph_has_nested_child(void* main_psg, void* atlas, void* root_cg) noexcept {
    if (!main_psg || !atlas || !root_cg) {
        return false;
    }
    return atlas_cluster_has_nested_child(
        root_cg,
        [main_psg, atlas](void* cur_cg, void** out_children, size_t max_children, size_t& out_count) noexcept {
            out_count = 0;
            if (!cur_cg || !ptr_readable(cur_cg, kClusterGraphNodesEndOffset + sizeof(void*))) {
                return false;
            }
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(
                static_cast<const uint8_t*>(cur_cg) + kClusterGraphNodesBeginOffset);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(
                static_cast<const uint8_t*>(cur_cg) + kClusterGraphNodesEndOffset);
            if (!nb || !atlas_valid_span(nb, ne, kClusterGraphNodeEntryStride, kMaxClusterGraphNodes)) {
                return true;
            }
            const size_t n = static_cast<size_t>(ne - nb) / kClusterGraphNodeEntryStride;
            for (size_t i = 0; i < n; ++i) {
                if (!ptr_readable(nb + i * kClusterGraphNodeEntryStride, kClusterGraphNodeEntryStride)) {
                    break;
                }
                void* ni = *reinterpret_cast<void* const*>(
                    nb + i * kClusterGraphNodeEntryStride + kClusterGraphNodePtrOffset);
                if (!ni || !ptr_readable(ni, kGraphNodeRowRefOffset + sizeof(void*))) {
                    continue;
                }
                const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(
                    static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset);
                if (!row || !ptr_readable(row, kPassiveRowIsJewelSocketOff + 1) ||
                    *(row + kPassiveRowIsJewelSocketOff) == 0) {
                    continue;
                }
                uint16_t socket_id = 0;
                if (!read_cluster_node_id_checked(ni, socket_id)) {
                    continue;
                }
                if (has_atlas_cluster_attached_to_socket(main_psg, atlas, socket_id, true, cur_cg)) {
                    if (out_count < max_children) {
                        // Sentinel distinct from cur_cg: direct child exists at this nested socket.
                        out_children[out_count++] = reinterpret_cast<void*>(static_cast<uintptr_t>(socket_id) + 1);
                    }
                    return true;
                }
            }
            return true;
        });
}

AtlasRefundSubtreeResult* __fastcall detour_psg_get_refund_subtree(
    void*                     main_psg,
    AtlasRefundSubtreeResult* out,
    uint32_t                  slot_index) {
    ActiveCallGuard guard;
    if (!out) {
        return nullptr;
    }
    if (!atlas_is_cluster_detach_clone_slot(slot_index)) {
        auto orig = g_orig_psg_get_refund_subtree.load();
        return orig ? orig(main_psg, out, slot_index) : out;
    }

    AtlasRefundSubtreeResult computed{};
    guarded_access([&] {
        void* atlas = get_active_atlas_graph();
        void* psg   = main_psg ? main_psg : get_main_psg();
        if (!atlas || !psg) {
            return;
        }
        void* cg = find_atlas_cluster_graph_by_slot(psg, atlas, slot_index);
        if (!cg) {
            return;
        }
        if (cluster_graph_has_nested_child(psg, atlas, cg)) {
            return;
        }
        const uint16_t* alloc_begin = nullptr;
        const uint16_t* alloc_end   = nullptr;
        if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end)) {
            return;
        }
        const auto* nb = *reinterpret_cast<const uint8_t* const*>(
            static_cast<const uint8_t*>(cg) + kClusterGraphNodesBeginOffset);
        const auto* ne = *reinterpret_cast<const uint8_t* const*>(
            static_cast<const uint8_t*>(cg) + kClusterGraphNodesEndOffset);
        if (!nb || !atlas_valid_span(nb, ne, kClusterGraphNodeEntryStride, kMaxClusterGraphNodes)) {
            return;
        }
        AtlasClusterSubtreeNode nodes[kMaxClusterGraphNodes]{};
        size_t node_count = 0;
        const size_t n = static_cast<size_t>(ne - nb) / kClusterGraphNodeEntryStride;
        for (size_t i = 0; i < n && node_count < kMaxClusterGraphNodes; ++i) {
            if (!ptr_readable(nb + i * kClusterGraphNodeEntryStride, kClusterGraphNodeEntryStride)) {
                break;
            }
            void* ni = *reinterpret_cast<void* const*>(
                nb + i * kClusterGraphNodeEntryStride + kClusterGraphNodePtrOffset);
            uint16_t cid = 0;
            if (!ni || !read_cluster_node_id_checked(ni, cid)) {
                continue;
            }
            AtlasClusterSubtreeNode entry{};
            entry.id           = cid;
            entry.is_allocated = atlas_allocated_contains(alloc_begin, alloc_end, cid);
            if (ptr_readable(ni, kGraphNodeRowRefOffset + sizeof(void*))) {
                const uint8_t* row = *reinterpret_cast<const uint8_t* const*>(
                    static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset);
                if (row && ptr_readable(row, kPassiveRowIsJewelSocketOff + 1)) {
                    entry.is_just_icon = *(row + 0x54) != 0;
                    // Match Core LE#2579 Items.cs atlasCost predicate: charge 1 for Kind.Socket or Kind.Keystone, 0 for small/notable.
                    const bool is_socket_or_keystone =
                        *(row + kPassiveRowIsJewelSocketOff) != 0 || *(row + kPassiveRowIsKeystoneOff) != 0;
                    entry.has_respec_mult = is_socket_or_keystone;
                    entry.respec_mult     = is_socket_or_keystone ? 1 : 0;
                }
            }
            nodes[node_count++] = entry;
        }
        computed = atlas_compute_cluster_subtree_refund(nodes, node_count, false);
    });
    if (ptr_writable(out, sizeof(AtlasRefundSubtreeResult))) {
        *out = computed;
    }
    return out;
}

template <typename CallOrig>
void dispatch_atlas_refund_ui(void* ui_self, CallOrig&& call_orig) {
    uint32_t slot_index  = UINT32_MAX;
    void*    ui_main_psg = nullptr;
    bool     read_ok     = false;
    guarded_access([&] {
        if (!ui_self || !ptr_readable(ui_self, kUiRefundSlotHolderOffset + sizeof(void*))) {
            return;
        }
        void* holder = *reinterpret_cast<void* const*>(
            static_cast<const uint8_t*>(ui_self) + kUiRefundSlotHolderOffset);
        if (!holder || !ptr_readable(holder, kUiRefundSlotIndexOffset + sizeof(uint32_t))) {
            return;
        }
        slot_index = *reinterpret_cast<const uint32_t*>(
            static_cast<const uint8_t*>(holder) + kUiRefundSlotIndexOffset);
        if (ptr_readable(ui_self, kUiRefundIgsOffset + sizeof(void*))) {
            void* igs = *reinterpret_cast<void* const*>(
                static_cast<const uint8_t*>(ui_self) + kUiRefundIgsOffset);
            if (igs && ptr_readable(igs, kInGameStateMainPsgOffset + sizeof(void*))) {
                ui_main_psg = *reinterpret_cast<void* const*>(
                    static_cast<const uint8_t*>(igs) + kInGameStateMainPsgOffset);
            }
        }
        read_ok = true;
    });
    if (!read_ok || !atlas_is_cluster_detach_clone_slot(slot_index)) {
        call_orig();
        return;
    }

    bool blocked_nested = false;
    uint32_t* respec_ptr = nullptr;
    uint32_t  atlas_respec = 0;
    guarded_access([&] {
        void* atlas = get_active_atlas_graph();
        void* psg   = ui_main_psg ? ui_main_psg : get_main_psg();
        if (!atlas || !psg) {
            return;
        }
        if (void* cg = find_atlas_cluster_graph_by_slot(psg, atlas, slot_index)) {
            if (cluster_graph_has_nested_child(psg, atlas, cg)) {
                blocked_nested = true;
                return;
            }
        }
        auto* char_respec_addr = reinterpret_cast<uint32_t*>(
            static_cast<uint8_t*>(psg) + kPsgRefundPointsOffset);
        const auto* atlas_respec_addr = reinterpret_cast<const uint32_t*>(
            static_cast<const uint8_t*>(atlas) + kAtlasRespecPointsOffset);
        if (ptr_writable(char_respec_addr, sizeof(uint32_t)) &&
            ptr_readable(atlas_respec_addr, sizeof(uint32_t))) {
            respec_ptr   = char_respec_addr;
            atlas_respec = *atlas_respec_addr;
        }
    });
    if (blocked_nested) {
        try {
            logger_logf(
                "INFO",
                "[ATLAS-CLUSTER] Blocked right-click pickup on slot %u: nested child cluster jewel attached",
                slot_index);
        } catch (...) {
        }
        return;
    }
    if (respec_ptr) {
        ScopedUint32Swap swap(respec_ptr, atlas_respec);
        if (!swap.swapped()) {
            return;
        }
        call_orig();
        swap.restore();
        return;
    }
    // Fail closed when atlas/psg/respec_ptr is unavailable for an Atlas cluster slot.
    try {
        logger_logf("WARN",
                    "[ATLAS-CLUSTER] Blocked right-click refund on slot %u: atlas/psg/respec_ptr unavailable",
                    slot_index);
    } catch (...) {
    }
    return;
}

void __fastcall detour_ui_refund_subtree_pc(void* ui_self, uint32_t a2, uint16_t a3) {
    ActiveCallGuard guard;
    auto orig = g_orig_ui_refund_subtree_pc.load();
    if (!orig) return;
    dispatch_atlas_refund_ui(ui_self, [&] { orig(ui_self, a2, a3); });
}

void __fastcall detour_ui_refund_subtree_console(void* ui_self, uint32_t a2) {
    ActiveCallGuard guard;
    auto orig = g_orig_ui_refund_subtree_console.load();
    if (!orig) return;
    dispatch_atlas_refund_ui(ui_self, [&] { orig(ui_self, a2); });
}

void reset_atlas_cluster_state() noexcept {
    g_fn_stat_container_add.store(nullptr, std::memory_order_release);
    g_orig_atlas_get_node_stats.reset();
    g_fn_psg_get_node_stats.store(nullptr, std::memory_order_release);
    g_fn_node_mods_map_find.store(nullptr, std::memory_order_release);
    g_orig_cg_apply_small_mods.reset();
    g_orig_cg_collect_also_grant.reset();
    g_notify_unspent_points.store(nullptr, std::memory_order_release);
    g_orig_graph_set_graph.reset();
    g_orig_graph_set_graph_with_node.reset();
    g_orig_graph_add_cg.reset();
    g_orig_graph_remove_cg.reset();
    g_orig_atlas_ctor.reset();
    g_orig_atlas_dtor.reset();
    g_orig_psg_dtor.reset();
    g_orig_for_each_cg.reset();
    g_orig_psg_item_added.reset();
    g_orig_psg_item_removed.reset();
    g_orig_cg_build.reset();
    g_orig_atlas_can_alloc.reset();
    g_orig_atlas_can_refund.reset();
    g_orig_atlas_find_node.reset();
    g_orig_atlas_sync.reset();
    g_orig_atlas_gold_respec.reset();
    g_orig_get_group_bg_art.reset();
    g_orig_get_node_alloc_video.reset();
    g_orig_get_node_alloc_sounds.reset();
    g_orig_clear_staggered_anims.reset();
    g_orig_psg_get_refund_subtree.reset();
    g_orig_ui_refund_subtree_pc.reset();
    g_orig_ui_refund_subtree_console.reset();
    g_orig_can_place_item.reset();
    g_orig_psg_find_parent_cg.reset();
    g_orig_graph_draw_edge.reset();
    g_fn_inv_lookup_by_id.store(nullptr, std::memory_order_release);
    g_fn_renderer_find_node_ui.store(nullptr, std::memory_order_release);
    g_fn_assign_passive_jewel_slots.store(nullptr, std::memory_order_release);
    g_fn_lookup_passive_jewel_slot.store(nullptr, std::memory_order_release);
    g_fn_get_base_component.store(nullptr, std::memory_order_release);
    g_fn_get_mods_component.store(nullptr, std::memory_order_release);
    g_fn_get_local_stats.store(nullptr, std::memory_order_release);
    g_fn_mods_ensure_deserialised.store(nullptr, std::memory_order_release);
    g_fn_mods_refresh_stats.store(nullptr, std::memory_order_release);
    g_fn_base_get_item_class.store(nullptr, std::memory_order_release);
    g_fn_entity_get_object_type.store(nullptr, std::memory_order_release);
    g_fn_resource_mgr_instance.store(nullptr, std::memory_order_release);
    g_fn_get_expansion_jewels_table.store(nullptr, std::memory_order_release);
    g_fn_get_expansion_skills_table.store(nullptr, std::memory_order_release);
    g_fn_expansion_jewels_find.store(nullptr, std::memory_order_release);
    g_fn_graph_rebuild_edges.store(nullptr, std::memory_order_release);
    g_fn_psg_find_node.store(nullptr, std::memory_order_release);
    g_can_place_diag_key.store(0, std::memory_order_relaxed);
    g_can_place_diag_count.store(0, std::memory_order_relaxed);
    g_can_place_reject_count.store(0, std::memory_order_relaxed);
    g_draw_edge_skip_key.store(0, std::memory_order_relaxed);
    g_draw_edge_skip_count.store(0, std::memory_order_relaxed);
    g_fn_atlas_is_alloc.store(nullptr, std::memory_order_release);
    g_fn_atlas_alloc_internal.store(nullptr, std::memory_order_release);
    g_fn_atlas_dealloc_internal.store(nullptr, std::memory_order_release);
    g_fn_get_cluster_node_id.store(nullptr, std::memory_order_release);
    g_fn_passive_skills_find_by_id.store(nullptr, std::memory_order_release);
    g_fn_get_gold_respec_config.store(nullptr, std::memory_order_release);
    atlas_cluster_reset_registrations();
    g_vtable_atlas.store(0, std::memory_order_release);
    g_vtable_psg.store(0, std::memory_order_release);
    g_vt_pc_rem.store(0, std::memory_order_release);
    g_vt_pc_add.store(0, std::memory_order_release);
    g_vt_console_rem.store(0, std::memory_order_release);
    g_vt_console_add.store(0, std::memory_order_release);
    g_binding.reset();
    g_last_built_atlas_cg = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_pending_mutex);
        g_pending.retire(nullptr);
    }
}

} // namespace
#endif // _WIN32

#if defined(_WIN32)
// Intrusive +0x3C ref-count used by cached DAT table/row objects (AssignPassiveJewelSlots / LookupPassiveJewelSlot).
// Verified in 3.29.3d binary (e.g. 0x140995c44: `lock dec dword ptr [rax+0x3c]` with no zero check):
// these cached DAT objects are non-self-destructing globals and do not destroy at zero.
static void release_intrusive_ctrl(void* ctrl) noexcept {
    if (!ctrl) return;
    auto* count_ptr = reinterpret_cast<volatile LONG*>(static_cast<uint8_t*>(ctrl) + kIntrusiveRefCountOffset);
    if (!ptr_writable(const_cast<LONG*>(count_ptr), sizeof(LONG))) return;
    InterlockedDecrement(count_ptr);
}

// MSVC std::shared_ptr _Ref_count_base release for InventorySet::Lookup (0x141d65830):
// strong count at +0x08, weak count at +0x0C, vtable[0]=_Destroy, vtable[1]=_Delete_this.
static void release_shared_ptr_ctrl(void* ctrl) noexcept {
    if (!ctrl) return;
    auto* base = static_cast<uint8_t*>(ctrl);
    auto* strong = reinterpret_cast<volatile LONG*>(base + kSharedPtrStrongCountOffset);
    auto* weak = reinterpret_cast<volatile LONG*>(base + kSharedPtrWeakCountOffset);
    if (!ptr_writable(const_cast<LONG*>(strong), sizeof(LONG)) ||
        !ptr_writable(const_cast<LONG*>(weak), sizeof(LONG))) {
        return;
    }
    if (InterlockedDecrement(strong) == 0) {
        using CtrlVoidFn = void(__fastcall*)(void*);
        void** vt = nullptr;
        if (ptr_readable(base, sizeof(void*))) {
            vt = *reinterpret_cast<void***>(base);
        }
        const bool vt_ok = vt && ptr_readable(vt, 2 * sizeof(void*));
        if (!vt_ok) {
            try {
                logger_logf("WARN",
                            "[ATLAS-CLUSTER] release_shared_ptr_ctrl: unreadable vtable on ctrl=%p; skipping _Destroy/_Delete_this",
                            ctrl);
            } catch (...) {
            }
            return;
        }
        auto destroy_fn = reinterpret_cast<CtrlVoidFn>(vt[0]);
        if (destroy_fn) destroy_fn(base);
        if (InterlockedDecrement(weak) == 0) {
            auto delete_fn = reinterpret_cast<CtrlVoidFn>(vt[1]);
            if (delete_fn) delete_fn(base);
        }
    }
}

// Residual game calls inside guarded_access below (fn_assign, fn_lookup, fn_resmgr, fn_exp_jwl,
// fn_exp_skl, fn_find, fn_get_stat, map_find) are read-only DAT/map lookups on the game thread.
// They are wrapped for read-fault safety; mutating/refcount-releasing calls (release_intrusive_ctrl,
// release_shared_ptr_ctrl, fn_ensure, fn_refresh) execute outside guarded_access.
static bool try_read_socket_skill_type(uint32_t slot_index, int32_t& out_skill_type) noexcept {
    auto fn_assign = g_fn_assign_passive_jewel_slots.load(std::memory_order_acquire);
    auto fn_lookup = g_fn_lookup_passive_jewel_slot.load(std::memory_order_acquire);
    if (!fn_assign || !fn_lookup) return false;
    bool ok = false;
    void* table_ptr = nullptr;
    IntrusiveRefPair row_ref{};
    guarded_access([&] {
        fn_assign(&table_ptr);
        if (!table_ptr) return;
        fn_lookup(reinterpret_cast<void**>(&row_ref), slot_index, &table_ptr);
        const auto* slot_row = static_cast<const uint8_t*>(row_ref.ptr);
        if (slot_row && ptr_readable(slot_row, sizeof(void*))) {
            const auto* ps_row = *reinterpret_cast<const uint8_t* const*>(slot_row);
            if (ps_row && ptr_readable(ps_row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
                out_skill_type = *reinterpret_cast<const int32_t*>(ps_row + kPassiveRowSkillTypeOffset);
                ok = true;
            }
        }
    });
    // Release outside guarded_access so a read fault cannot leak either refcount.
    release_intrusive_ctrl(row_ref.ctrl);
    release_intrusive_ctrl(table_ptr);
    return ok;
}

static bool try_classify_jewel(void* item, bool& out_is_cluster, bool& out_is_atlas) noexcept {
    out_is_cluster = false;
    out_is_atlas   = false;
    auto fn_base     = g_fn_get_base_component.load(std::memory_order_acquire);
    auto fn_mods     = g_fn_get_mods_component.load(std::memory_order_acquire);
    auto fn_lstats   = g_fn_get_local_stats.load(std::memory_order_acquire);
    auto fn_ensure   = g_fn_mods_ensure_deserialised.load(std::memory_order_acquire);
    auto fn_refresh  = g_fn_mods_refresh_stats.load(std::memory_order_acquire);
    auto fn_class    = g_fn_base_get_item_class.load(std::memory_order_acquire);
    auto fn_objtype  = g_fn_entity_get_object_type.load(std::memory_order_acquire);
    auto fn_resmgr   = g_fn_resource_mgr_instance.load(std::memory_order_acquire);
    auto fn_exp_jwl  = g_fn_get_expansion_jewels_table.load(std::memory_order_acquire);
    auto fn_exp_skl  = g_fn_get_expansion_skills_table.load(std::memory_order_acquire);
    auto fn_find     = g_fn_expansion_jewels_find.load(std::memory_order_acquire);
    if (!item || !fn_base || !fn_mods || !fn_lstats || !fn_ensure || !fn_refresh || !fn_class ||
        !fn_objtype || !fn_resmgr || !fn_exp_jwl || !fn_exp_skl || !fn_find) {
        return false;
    }
    bool ok = false;
    bool is_cluster_jewel = false;
    void* res_mgr = nullptr;
    IntrusiveRefPair row_ref{};
    uint32_t item_class = 0xFFFFFFFFu;
    void* class_ctrl = nullptr;
    guarded_access([&] {
        void* base = fn_base(item);
        if (!base || !ptr_readable(base, 0x18)) return;
        const auto* base_static = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(base) + 0x10);
        if (!base_static || !ptr_readable(base_static, 0x70)) return;
        // 0x1400f1350: base_static+0x68 is BaseItemTypes*; its ItemClasses IntrusiveRefPair is at +0x08.
        const auto* base_item_type = *reinterpret_cast<const uint8_t* const*>(base_static + kBaseStaticBaseItemTypeOffset);
        if (!base_item_type || !ptr_readable(base_item_type, 0x18)) return;
        const auto* src_ref = reinterpret_cast<const IntrusiveRefPair*>(base_item_type + 0x08);
        row_ref = IntrusiveRefPair{src_ref->ptr, src_ref->ctrl};
        if (row_ref.ctrl) {
            auto* count_ptr = reinterpret_cast<volatile LONG*>(
                static_cast<uint8_t*>(row_ref.ctrl) + kIntrusiveRefCountOffset);
            if (!ptr_writable(const_cast<LONG*>(count_ptr), sizeof(LONG))) {
                row_ref.ctrl = nullptr;
                return;
            }
            InterlockedIncrement(count_ptr);
            class_ctrl = row_ref.ctrl;
        }
        item_class = fn_class(&row_ref);
        if (item_class != kItemClassJewel) {
            ok = true;
            return;
        }
        res_mgr = fn_resmgr();
        if (!res_mgr) return;
        static constexpr wchar_t kExpJewelsPath[] = L"Data/PassiveTreeExpansionJewels.dat";
        DatStringView jv1{kExpJewelsPath, (sizeof(kExpJewelsPath) / sizeof(wchar_t)) - 1};
        DatStringView jv2{kExpJewelsPath, (sizeof(kExpJewelsPath) / sizeof(wchar_t)) - 1};
        void* exp_jewels_tbl = fn_exp_jwl(res_mgr, &jv1, &jv2);
        if (!exp_jewels_tbl) return;
        void* tbl_holder = exp_jewels_tbl;
        auto* obj_type = static_cast<uint8_t*>(fn_objtype(&tbl_holder));
        if (!obj_type || !ptr_readable(obj_type, 0x30)) return;
        void* found_iter = nullptr;
        void** find_res = fn_find(obj_type + 0x20, &found_iter, const_cast<uint8_t*>(base_static + 0x68));
        const void* end_sentinel = *reinterpret_cast<void* const*>(obj_type + 0x28);
        if (!find_res || *find_res == end_sentinel) {
            ok = true; // Normal (non-cluster) jewel
            return;
        }
        is_cluster_jewel = true;
    });
    // Release outside guarded_access so a read fault cannot leak the refcount.
    release_intrusive_ctrl(class_ctrl);
    if (!is_cluster_jewel) {
        return ok;
    }
    out_is_cluster = true;

    // Keep mutating mods deserialization/refresh outside guarded_access so game locks unwind normally.
    void* mods = nullptr;
    bool  need_ensure = false;
    bool  can_refresh = false;
    guarded_access([&] {
        mods = fn_mods(item);
        if (mods && ptr_writable(mods, kModsDeserialisedFlagOffset + 1)) {
            auto* mods_bytes = static_cast<uint8_t*>(mods);
            need_ensure = (mods_bytes[kModsDeserialisedFlagOffset] == 0);
            can_refresh = ptr_writable(mods_bytes + kModsStatsBlockOffset, sizeof(void*));
        }
    });
    if (mods && need_ensure) {
        fn_ensure(mods);
        if (can_refresh) {
            fn_refresh(static_cast<uint8_t*>(mods) + kModsStatsBlockOffset);
        }
    }

    std::vector<uint32_t> marker_stats;
    atlas_cluster_copy_marker_stat_ids(marker_stats);
    ok = false;
    guarded_access([&] {
        // Stock ClusterGraph_Build (sub_141F16A00 @ 0x141f16d8c) reads jewel stats via
        // Entity::GetLocalStats(item) + 0x18 with 1-based Stats.dat IDs.
        void* local_stats = fn_lstats(item);
        if (!local_stats || !ptr_readable(local_stats, kStatsIfaceOffset + sizeof(void*))) return;
        void* stats_iface = static_cast<uint8_t*>(local_stats) + kStatsIfaceOffset;
        void** vtbl = *reinterpret_cast<void***>(stats_iface);
        if (!vtbl || !ptr_readable(vtbl, sizeof(void*))) return;
        auto fn_get_stat = reinterpret_cast<ModsGetStatFn>(vtbl[0]);
        if (!fn_get_stat) return;
        bool has_atlas_marker = false;
        for (uint32_t mid : marker_stats) {
            if (mid != 0u && fn_get_stat(stats_iface, mid) != 0) {
                has_atlas_marker = true;
                break;
            }
        }
        const int32_t theme_id = fn_get_stat(stats_iface, kClusterJewelThemeStatId);
        if (theme_id <= 0) {
            out_is_atlas = atlas_is_atlas_cluster_jewel(false, 0, nullptr, has_atlas_marker);
            ok = true;
            return;
        }
        static constexpr wchar_t kExpSkillsPath[] = L"Data/PassiveTreeExpansionSkills.dat";
        DatStringView sv1{kExpSkillsPath, (sizeof(kExpSkillsPath) / sizeof(wchar_t)) - 1};
        DatStringView sv2{kExpSkillsPath, (sizeof(kExpSkillsPath) / sizeof(wchar_t)) - 1};
        auto* exp_skills_tbl = static_cast<uint8_t*>(fn_exp_skl(res_mgr, &sv1, &sv2));
        if (!exp_skills_tbl || !ptr_readable(exp_skills_tbl, kDatTableRowsVecOffset + sizeof(void*))) return;
        const auto* rows_vec = *reinterpret_cast<const uint8_t* const*>(exp_skills_tbl + kDatTableRowsVecOffset);
        if (!rows_vec || !ptr_readable(rows_vec, 0x10)) return;
        const auto* begin = *reinterpret_cast<const uint8_t* const*>(rows_vec + 0x00);
        const auto* end   = *reinterpret_cast<const uint8_t* const*>(rows_vec + 0x08);
        const size_t idx  = static_cast<size_t>(theme_id - 1);
        if (!begin || end <= begin || idx >= static_cast<size_t>(end - begin) / kExpansionSkillsRowStride) {
            return;
        }
        const auto* exp_row = begin + idx * kExpansionSkillsRowStride;
        if (!ptr_readable(exp_row, sizeof(void*))) {
            return;
        }
        const auto* ps_row = *reinterpret_cast<const uint8_t* const*>(exp_row);
        if (!ps_row || !ptr_readable(ps_row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
            return;
        }
        const int32_t theme_skill_type = *reinterpret_cast<const int32_t*>(ps_row + kPassiveRowSkillTypeOffset);
        const auto* theme_id_str = *reinterpret_cast<const wchar_t* const*>(ps_row);
        if (theme_id_str && !ptr_readable(theme_id_str, 6 * sizeof(wchar_t))) {
            theme_id_str = nullptr;
        }
        out_is_atlas = atlas_is_atlas_cluster_jewel(true, theme_skill_type, theme_id_str, has_atlas_marker);
        ok = true;
    });
    return ok;
}

static uint8_t __fastcall detour_can_place_item(
    void*     inv_set,
    void*     item,
    uint32_t  inv_id,
    uint32_t  x,
    uint32_t  y,
    uint32_t* out_replace_id,
    uint32_t* out_flags,
    uint8_t   flag_a,
    uint32_t  flag_b,
    uint8_t   flag_c) noexcept {
    ActiveCallGuard guard;
    auto orig = g_orig_can_place_item.load();
    auto fn_lookup = g_fn_inv_lookup_by_id.load(std::memory_order_acquire);
    if (inv_set && item && fn_lookup) {
        bool is_passive_jewels = false;
        uint32_t slot_type = 0xFFFFFFFFu;
        uint32_t inv_type  = 0xFFFFFFFFu;
        IntrusiveRefPair inv_sp{};
        guarded_access([&] {
            fn_lookup(inv_set, &inv_sp, inv_id);
            const auto* inv = static_cast<const uint8_t*>(inv_sp.ptr);
            if (inv && ptr_readable(inv, kInventoryTypeOffset + sizeof(uint32_t))) {
                slot_type = *reinterpret_cast<const uint32_t*>(inv + kInvSlotTypeOffset);
                inv_type  = *reinterpret_cast<const uint32_t*>(inv + kInventoryTypeOffset);
                is_passive_jewels = (slot_type == kInvSlotTypePassiveJewels);
            }
        });
        // InventorySet::Lookup (0x141d65830) returns std::shared_ptr<Inventory>, not an intrusive +0x3C ref.
        // Release outside guarded_access so a read fault cannot leak the refcount.
        release_shared_ptr_ctrl(inv_sp.ctrl);
        if (is_passive_jewels) {
            int32_t socket_skill_type = kPassiveSkillTypeRegular;
            const bool sock_ok = try_read_socket_skill_type(x, socket_skill_type);
            bool is_cluster = false;
            bool is_atlas   = false;
            const bool cls_ok = try_classify_jewel(item, is_cluster, is_atlas);
            if (is_cluster || !cls_ok || !sock_ok) {
                const uint64_t diag_key =
                    (static_cast<uint64_t>(inv_id) << 40) |
                    (static_cast<uint64_t>(x & 0xFFFFu) << 24) |
                    (static_cast<uint64_t>(slot_type & 0xFFu) << 16) |
                    (static_cast<uint64_t>(inv_type & 0xFFu) << 8) |
                    (static_cast<uint64_t>(socket_skill_type & 0x0Fu) << 4) |
                    (is_atlas ? 4u : 0u) | (sock_ok ? 2u : 0u) | (cls_ok ? 1u : 0u);
                if (g_can_place_diag_key.exchange(diag_key, std::memory_order_relaxed) != diag_key &&
                    g_can_place_diag_count.fetch_add(1, std::memory_order_relaxed) < 64u) {
                    try {
                        logger_logf(
                            "INFO",
                            "[ATLAS-CLUSTER] CanPlaceItem check: inv_id=%u slot_type=0x%x inv_type=0x%x x=%u socket_type=%d is_cluster=%d is_atlas=%d sock_ok=%d cls_ok=%d",
                            inv_id, slot_type, inv_type, x, socket_skill_type,
                            is_cluster ? 1 : 0, is_atlas ? 1 : 0, sock_ok ? 1 : 0, cls_ok ? 1 : 0);
                    } catch (...) {
                    }
                }
            }
            // Fail closed on non-Genesis sockets whenever jewel classification fails, or when
            // any cluster jewel (regular or atlas) is placed into an unreadable socket.
            const bool cross_tree_reject = atlas_should_reject_can_place_jewel(
                sock_ok, socket_skill_type, cls_ok, is_cluster, is_atlas);
            if (cross_tree_reject) {
                guarded_access([&] {
                    if (out_replace_id && ptr_writable(out_replace_id, sizeof(uint32_t))) {
                        *out_replace_id = 0xFFFFFFFFu;
                    }
                    if (out_flags && ptr_writable(out_flags, sizeof(uint32_t))) {
                        *out_flags = 0u;
                    }
                });
                if (g_can_place_reject_count.fetch_add(1, std::memory_order_relaxed) < 64u) {
                    try {
                        logger_logf("INFO", "[ATLAS-CLUSTER] CanPlaceItem REJECT cross-tree: slot=%u socket_type=%d is_atlas_jewel=%d sock_ok=%d cls_ok=%d",
                                    x, socket_skill_type, is_atlas ? 1 : 0, sock_ok ? 1 : 0, cls_ok ? 1 : 0);
                    } catch (...) {
                    }
                }
                return 0u;
            }
        }
    }
    return orig ? orig(inv_set, item, inv_id, x, y, out_replace_id, out_flags, flag_a, flag_b, flag_c) : 0u;
}

static bool build_edge_node_ref(const void* node, NodeRef& out_ref) noexcept {
    out_ref = {};
    if (!node || !ptr_readable(node, kGraphNodeClusterIndexOffset + sizeof(int32_t))) {
        return false;
    }
    const auto* nb = static_cast<const uint8_t*>(node);
    const auto* row = *reinterpret_cast<const uint8_t* const*>(nb + kGraphNodeRowRefOffset);
    void* ctrl = *reinterpret_cast<void* const*>(nb + 0x10);
    if (!row || !ptr_readable(row, kPassiveRowGraphIdOffset + sizeof(uint16_t))) {
        return false;
    }
    const int32_t cidx = *reinterpret_cast<const int32_t*>(nb + kGraphNodeClusterIndexOffset);
    uint16_t graph_id = 0;
    if (cidx != -1) {
        if (!read_cluster_node_id_checked(const_cast<void*>(node), graph_id)) {
            return false;
        }
    } else {
        graph_id = *reinterpret_cast<const uint16_t*>(row + kPassiveRowGraphIdOffset);
    }
    out_ref.row = row;
    out_ref.dat_ref = ctrl;
    out_ref.graph_id = graph_id;
    out_ref.is_cluster = (cidx != -1) ? 1 : 0;
    return true;
}

static void __fastcall detour_graph_draw_edge(void* renderer, void* draw_ctx, const void* edge) noexcept {
    ActiveCallGuard guard;
    auto orig = g_orig_graph_draw_edge.load();
    auto fn_find = g_fn_renderer_find_node_ui.load(std::memory_order_acquire);
    if (renderer && edge && fn_find) {
        bool skip_edge = false;
        uint16_t id_a = 0;
        uint16_t id_b = 0;
        uint8_t  has_a = 0;
        uint8_t  has_b = 0;
        const bool guard_ok = guarded_access([&] {
            if (!ptr_readable(edge, 0x18)) {
                skip_edge = true;
                return;
            }
            const void* node_a = *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(edge) + 0x08);
            const void* node_b = *reinterpret_cast<const void* const*>(static_cast<const uint8_t*>(edge) + 0x10);
            NodeRef ref_a{};
            NodeRef ref_b{};
            const bool ok_a = build_edge_node_ref(node_a, ref_a);
            const bool ok_b = build_edge_node_ref(node_b, ref_b);
            if (!ok_a || !ok_b) {
                skip_edge = true;
                return;
            }
            id_a = ref_a.graph_id;
            id_b = ref_b.graph_id;
            void* ui_a = fn_find(renderer, &ref_a, 1, 0);
            const bool same_ref =
                ref_a.row == ref_b.row &&
                ref_a.dat_ref == ref_b.dat_ref &&
                ref_a.graph_id == ref_b.graph_id &&
                ref_a.is_cluster == ref_b.is_cluster;
            void* ui_b = same_ref ? ui_a : fn_find(renderer, &ref_b, 1, 0);
            has_a = ui_a ? 1 : 0;
            has_b = ui_b ? 1 : 0;
            // DrawEdge (0x14099b971 / 0x14099b97b) reads [r13+0x621] and [r15+0x621] with no null check.
            if (!ui_a || !ui_b) {
                skip_edge = true;
            }
        });
        if (!guard_ok || skip_edge) {
            const uint16_t lo = id_a < id_b ? id_a : id_b;
            const uint16_t hi = id_a < id_b ? id_b : id_a;
            const uint64_t key = (reinterpret_cast<uintptr_t>(renderer) & 0xFFFFFFFFull) ^
                                 (static_cast<uint64_t>(lo) << 32) ^
                                 (static_cast<uint64_t>(hi) << 48);
            if (g_draw_edge_skip_key.exchange(key, std::memory_order_relaxed) != key &&
                g_draw_edge_skip_count.fetch_add(1, std::memory_order_relaxed) < 64u) {
                try {
                    logger_logf("WARN",
                                "[ATLAS-CLUSTER] DrawEdge skip missing node UI: renderer=%p node_a=%u(ui=%u) node_b=%u(ui=%u) guard_ok=%d",
                                renderer, id_a, has_a, id_b, has_b, guard_ok ? 1 : 0);
                } catch (...) {
                }
            }
            return;
        }
    }
    if (orig) {
        orig(renderer, draw_ctx, edge);
    }
}

template <typename Add>
static bool arm_atlas_cluster_hooks(uint64_t image_base, HookEngine& hooks, Add add) noexcept {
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
        {"Atlas_Dtor",               kRvaAtlasDtor,                "48895C240848896C2410488974241857"},
        {"PSG_Dtor",                 kRvaPsgDtor,                  "48895C2408574883EC20488BD98BFA48"},
        {"Graph_RebuildEdges",       kRvaGraphRebuildEdges,        "48895C241048896C2418565741564883"},
        {"GetGroupBgArt",            kRvaGetGroupBgArt,            "4C8BD14183F80877774C8D1D309161FF"},
        {"GetNodeAllocVideo",        kRvaGetNodeAllocVideo,        "48895C241048896C2418488974242057"},
        {"GetNodeAllocSounds",       kRvaGetNodeAllocSounds,       "488BC448895808488970104889781855"},
        {"ClearStaggeredAnims",      kRvaClearStaggeredAnims,      "40534883EC20488B5108488BD9488B49"},
        {"PSG_FindParentClusterGraph", kRvaPsgFindParentClusterGraph, "48895C240848896C2418565741544156"},
        {"PSG_GetRefundSubtree",     kRvaPsgGetRefundSubtree,      "48895C24084489442418555657415441"},
        {"UI_RefundSubtreePC",       kRvaUiRefundSubtreePc,        "4055535657415441564157488DAC2490"},
        {"UI_RefundSubtreeConsole",  kRvaUiRefundSubtreeConsole,   "488BC448895808488970105557415441"},
        {"Graph_SetGraphWithNode",   kRvaGraphSetGraphWithNode,    "48895C24184889542410555657415441"},
        {"Inventory_CanPlaceItem",   kRvaCanPlaceItem,             "48895C240844894C2420448944241855"},
        {"InventorySet_Lookup",      kRvaInvLookupById,            "48895C241048896C2418565741564883"},
        {"AssignPassiveJewelSlots",  kRvaAssignPassiveJewelSlots,  "40534883EC60488D05937AD6020F2974"},
        {"LookupPassiveJewelSlot",   kRvaLookupPassiveJewelSlot,   "48895C240848896C2410488974241857"},
        {"Entity_GetBase",           kRvaGetBaseComponent,         "48895C2418574883EC20488BF94883C1"},
        {"Entity_GetMods",           kRvaGetModsComponent,         "48895C2418574883EC20488BF94883C1"},
        {"Entity_GetLocalStats",     kRvaGetLocalStats,            "48895C2418574883EC20488BF94883C1"},
        {"Mods_EnsureDeserialised",  kRvaModsEnsureDeserialised,   "40534883EC4080B9E202000000488BD9"},
        {"Mods_RefreshStats",        kRvaModsRefreshStats,         "48895C2408574883EC60488BD94883B9"},
        {"Base_GetItemClass",        kRvaBaseGetItemClass,         "40574883EC2048833900488BF9750BB8"},
        {"Entity_GetObjectType",     kRvaEntityGetObjectType,      "48895C2408574883EC20488B39488BD9"},
        {"ResourceMgr_Instance",     kRvaResourceMgrInstance,      "4883EC2865488B042558000000B91000"},
        {"GetExpansionJewelsTable",  kRvaGetExpansionJewelsTable,  "48895C24184C894C2420555657415441"},
        {"GetExpansionSkillsTable",  kRvaGetExpansionSkillsTable,  "48895C24184C894C2420555657415441"},
        {"ExpansionJewels_Find",     kRvaExpansionJewelsFind,      "48895C24184889742420574883EC2048"},
        {"Graph_DrawEdge",           kRvaGraphDrawEdge,            "488BC448895820488950105556574154"},
        {"Renderer_FindNodeUI",      kRvaRendererFindNodeUI,       "48895C240848896C2410488974241848"},
        {"CG_CollectAlsoGrant",      kRvaClusterGraphCollectAlsoGrant, "48895C2408574883EC20498B4018498D"},
        {"CG_ApplySmallMods",        kRvaClusterGraphApplySmallPassiveMods, "88542410555356574154415541564157"},
        {"Atlas_GetNodeStats",       kRvaAtlasGetNodeStats,        "4C8BDC49895B08555657415441554156"},
        {"PassiveSkills_FindById",   kRvaPassiveSkillsFindById,    "48895C2420554883EC20488B4108498B"},
        {"PSG_GetNodeStats",         kRvaPsgGetNodeStats,          "488BC448895810488970185557415441"},
        {"NodeModsMap_Find",         kRvaNodeModsMapFind,          "48895C2420564C8B09498BD8488B4108"},
        {"StatContainer_Add",        kRvaStatContainerAdd,         "40534883EC204C8B59104C8D5108498B"},
    };

    // Fail-closed: verify ALL signatures before mutating a single byte.
    for (const auto& c : kChecks) {
        const uint64_t addr = image_base + c.rva;
        bool matches = false;
        if (!ptr_readable(reinterpret_cast<const void*>(static_cast<uintptr_t>(addr)), 16) ||
            !guarded_access([&] { matches = verify_memory_bytes(addr, c.bytes_hex) == NM_OK; }) || !matches) {
            try {
                logger_logf("WARN", "[ATLAS-CLUSTER] SKIP: signature mismatch at %s (RVA 0x%llx)",
                            c.name, static_cast<unsigned long long>(c.rva));
            } catch (...) {
            }
            return false;
        }
    }

    // Verify the inline small-cluster mastery skip bytes (44 39 65 C0 74 38) before mutating any hook.
    static constexpr uint8_t kMasterySkipPrefix[4] = {0x44, 0x39, 0x65, 0xC0};
    static constexpr uint8_t kMasterySkipJump[2]   = {0x74, 0x38};
    static constexpr uint8_t kNopByte              = 0x90;
    const uint64_t mastery_skip_addr = image_base + kRvaClusterGraphBuildSmallMasterySkip;
    {
        auto* target = reinterpret_cast<const uint8_t*>(static_cast<uintptr_t>(mastery_skip_addr));
        bool ok = false;
        if (!ptr_readable(target - 4, 6) ||
            !guarded_access([&] {
                ok = std::memcmp(target - 4, kMasterySkipPrefix, sizeof(kMasterySkipPrefix)) == 0 &&
                     std::memcmp(target, kMasterySkipJump, sizeof(kMasterySkipJump)) == 0;
            }) || !ok) {
            try {
                logger_logf("WARN", "[ATLAS-CLUSTER] SKIP: small cluster mastery skip signature mismatch at RVA 0x%llx",
                            static_cast<unsigned long long>(kRvaClusterGraphBuildSmallMasterySkip));
            } catch (...) {
            }
            return false;
        }
    }

    g_fn_stat_container_add.store(
        reinterpret_cast<StatContainerAddFn>(static_cast<uintptr_t>(image_base + kRvaStatContainerAdd)),
        std::memory_order_release);
    g_fn_passive_skills_find_by_id.store(
        reinterpret_cast<PassiveSkillsFindByIdFn>(static_cast<uintptr_t>(image_base + kRvaPassiveSkillsFindById)),
        std::memory_order_release);
    g_fn_psg_get_node_stats.store(
        reinterpret_cast<PsgGetNodeStatsFn>(static_cast<uintptr_t>(image_base + kRvaPsgGetNodeStats)),
        std::memory_order_release);
    g_fn_node_mods_map_find.store(
        reinterpret_cast<NodeModsMapFindFn>(static_cast<uintptr_t>(image_base + kRvaNodeModsMapFind)),
        std::memory_order_release);
    g_notify_unspent_points.store(
        reinterpret_cast<NotifyUnspentPointsFn>(static_cast<uintptr_t>(image_base + kRvaNotifyUnspentPoints)),
        std::memory_order_release);
    g_vtable_atlas.store(image_base + kRvaVtableAtlas, std::memory_order_release);
    g_vtable_psg.store(image_base + kRvaVtablePsg, std::memory_order_release);
    g_vt_pc_rem.store(image_base + kRvaVtForEachPcRemove, std::memory_order_release);
    g_vt_pc_add.store(image_base + kRvaVtForEachPcAdd, std::memory_order_release);
    g_vt_console_rem.store(image_base + kRvaVtForEachConsoleRemove, std::memory_order_release);
    g_vt_console_add.store(image_base + kRvaVtForEachConsoleAdd, std::memory_order_release);
    g_fn_graph_rebuild_edges.store(
        reinterpret_cast<GraphRebuildEdgesFn>(static_cast<uintptr_t>(image_base + kRvaGraphRebuildEdges)),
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
    g_fn_inv_lookup_by_id.store(
        reinterpret_cast<InvLookupByIdFn>(static_cast<uintptr_t>(image_base + kRvaInvLookupById)),
        std::memory_order_release);
    g_fn_assign_passive_jewel_slots.store(
        reinterpret_cast<AssignDatTableFn>(static_cast<uintptr_t>(image_base + kRvaAssignPassiveJewelSlots)),
        std::memory_order_release);
    g_fn_lookup_passive_jewel_slot.store(
        reinterpret_cast<LookupDatRowByU32Fn>(static_cast<uintptr_t>(image_base + kRvaLookupPassiveJewelSlot)),
        std::memory_order_release);
    g_fn_get_base_component.store(
        reinterpret_cast<EntityGetComponentFn>(static_cast<uintptr_t>(image_base + kRvaGetBaseComponent)),
        std::memory_order_release);
    g_fn_get_mods_component.store(
        reinterpret_cast<EntityGetComponentFn>(static_cast<uintptr_t>(image_base + kRvaGetModsComponent)),
        std::memory_order_release);
    g_fn_get_local_stats.store(
        reinterpret_cast<EntityGetComponentFn>(static_cast<uintptr_t>(image_base + kRvaGetLocalStats)),
        std::memory_order_release);
    g_fn_mods_ensure_deserialised.store(
        reinterpret_cast<ModsEnsureDeserialisedFn>(static_cast<uintptr_t>(image_base + kRvaModsEnsureDeserialised)),
        std::memory_order_release);
    g_fn_mods_refresh_stats.store(
        reinterpret_cast<ModsRefreshStatsFn>(static_cast<uintptr_t>(image_base + kRvaModsRefreshStats)),
        std::memory_order_release);
    g_fn_base_get_item_class.store(
        reinterpret_cast<BaseGetItemClassFn>(static_cast<uintptr_t>(image_base + kRvaBaseGetItemClass)),
        std::memory_order_release);
    g_fn_entity_get_object_type.store(
        reinterpret_cast<EntityGetObjectTypeFn>(static_cast<uintptr_t>(image_base + kRvaEntityGetObjectType)),
        std::memory_order_release);
    g_fn_resource_mgr_instance.store(
        reinterpret_cast<ResourceMgrInstanceFn>(static_cast<uintptr_t>(image_base + kRvaResourceMgrInstance)),
        std::memory_order_release);
    g_fn_get_expansion_jewels_table.store(
        reinterpret_cast<GetDatTableByViewFn>(static_cast<uintptr_t>(image_base + kRvaGetExpansionJewelsTable)),
        std::memory_order_release);
    g_fn_get_expansion_skills_table.store(
        reinterpret_cast<GetDatTableByViewFn>(static_cast<uintptr_t>(image_base + kRvaGetExpansionSkillsTable)),
        std::memory_order_release);
    g_fn_expansion_jewels_find.store(
        reinterpret_cast<HashMapFindFn>(static_cast<uintptr_t>(image_base + kRvaExpansionJewelsFind)),
        std::memory_order_release);
    g_fn_renderer_find_node_ui.store(
        reinterpret_cast<RendererFindNodeUIFn>(static_cast<uintptr_t>(image_base + kRvaRendererFindNodeUI)),
        std::memory_order_release);

    const HookEngine::InlineBody entry{{}, {}, &g_hooks.active};
    const HookEngine::InlineBody cg_build_body{
        {mastery_skip_addr, &kNopByte, 1},
        {mastery_skip_addr + 1, &kNopByte, 1},
        &g_hooks.active,
    };
    auto arm = [&](uint64_t rva, const char* sig, void* detour, void** orig_slot,
                   const HookEngine::InlineBody* body = nullptr) -> bool {
        nm_hook_handle_t h = NM_HOOK_INVALID;
        if (hooks.install_inline(image_base + rva, sig, detour, orig_slot, &h, body ? body : &entry) != NM_OK ||
            h == NM_HOOK_INVALID) {
            return false;
        }
        return add(h);
    };

    return
        // Arm ClusterGraph_Build first so an active detour on another hook sharing g_hooks.active
        // cannot cause patch_prologue to reject its body_active check during install.
        arm(kRvaClusterGraphBuild,        kChecks[8].bytes_hex,  reinterpret_cast<void*>(&detour_cluster_graph_build),        g_orig_cg_build.slot(), &cg_build_body) &&
        arm(kRvaAtlasDtor,                kChecks[20].bytes_hex, reinterpret_cast<void*>(&detour_atlas_dtor),                 g_orig_atlas_dtor.slot()) &&
        arm(kRvaPsgDtor,                  kChecks[21].bytes_hex, reinterpret_cast<void*>(&detour_psg_dtor),                   g_orig_psg_dtor.slot()) &&
        arm(kRvaGraphSetGraph,            kChecks[0].bytes_hex,  reinterpret_cast<void*>(&detour_graph_set_graph),            g_orig_graph_set_graph.slot()) &&
        arm(kRvaGraphSetGraphWithNode,    kChecks[31].bytes_hex, reinterpret_cast<void*>(&detour_graph_set_graph_with_node),  g_orig_graph_set_graph_with_node.slot()) &&
        arm(kRvaGraphAddClusterGraph,     kChecks[1].bytes_hex,  reinterpret_cast<void*>(&detour_graph_add_cluster_graph),    g_orig_graph_add_cg.slot()) &&
        arm(kRvaGraphRemoveClusterGraph,  kChecks[2].bytes_hex,  reinterpret_cast<void*>(&detour_graph_remove_cluster_graph), g_orig_graph_remove_cg.slot()) &&
        arm(kRvaAtlasCtor,                kChecks[3].bytes_hex,  reinterpret_cast<void*>(&detour_atlas_ctor),                 g_orig_atlas_ctor.slot()) &&
        arm(kRvaPsgForEachClusterGraph,   kChecks[4].bytes_hex,  reinterpret_cast<void*>(&detour_psg_for_each_cluster_graph), g_orig_for_each_cg.slot()) &&
        arm(kRvaPsgOnItemAdded,           kChecks[6].bytes_hex,  reinterpret_cast<void*>(&detour_psg_on_item_added),          g_orig_psg_item_added.slot()) &&
        arm(kRvaPsgOnItemRemoved,         kChecks[7].bytes_hex,  reinterpret_cast<void*>(&detour_psg_on_item_removed),        g_orig_psg_item_removed.slot()) &&
        arm(kRvaAtlasGetNodeStats,          kChecks[51].bytes_hex, reinterpret_cast<void*>(&detour_atlas_get_node_stats),          g_orig_atlas_get_node_stats.slot()) &&
        arm(kRvaClusterGraphApplySmallPassiveMods, kChecks[50].bytes_hex, reinterpret_cast<void*>(&detour_cluster_graph_apply_small_passive_mods), g_orig_cg_apply_small_mods.slot()) &&
        arm(kRvaClusterGraphCollectAlsoGrant, kChecks[49].bytes_hex, reinterpret_cast<void*>(&detour_cluster_graph_collect_also_grant), g_orig_cg_collect_also_grant.slot()) &&
        arm(kRvaAtlasCanAllocate,         kChecks[10].bytes_hex, reinterpret_cast<void*>(&detour_atlas_can_allocate),         g_orig_atlas_can_alloc.slot()) &&
        arm(kRvaAtlasCanRefund,           kChecks[11].bytes_hex, reinterpret_cast<void*>(&detour_atlas_can_refund),           g_orig_atlas_can_refund.slot()) &&
        arm(kRvaAtlasFindNode,            kChecks[12].bytes_hex, reinterpret_cast<void*>(&detour_atlas_find_node),            g_orig_atlas_find_node.slot()) &&
        arm(kRvaAtlasSyncFromServer,      kChecks[13].bytes_hex, reinterpret_cast<void*>(&detour_atlas_sync_from_server),     g_orig_atlas_sync.slot()) &&
        arm(kRvaAtlasGetGoldRespecCost,   kChecks[14].bytes_hex, reinterpret_cast<void*>(&detour_atlas_get_gold_respec_cost), g_orig_atlas_gold_respec.slot()) &&
        arm(kRvaGetGroupBgArt,            kChecks[23].bytes_hex, reinterpret_cast<void*>(&detour_get_group_bg_art),            g_orig_get_group_bg_art.slot()) &&
        arm(kRvaGetNodeAllocVideo,        kChecks[24].bytes_hex, reinterpret_cast<void*>(&detour_get_node_alloc_video),        g_orig_get_node_alloc_video.slot()) &&
        arm(kRvaGetNodeAllocSounds,       kChecks[25].bytes_hex, reinterpret_cast<void*>(&detour_get_node_alloc_sounds),       g_orig_get_node_alloc_sounds.slot()) &&
        arm(kRvaClearStaggeredAnims,      kChecks[26].bytes_hex, reinterpret_cast<void*>(&detour_clear_staggered_anims),      g_orig_clear_staggered_anims.slot()) &&
        arm(kRvaPsgFindParentClusterGraph, kChecks[27].bytes_hex, reinterpret_cast<void*>(&detour_psg_find_parent_cluster_graph), g_orig_psg_find_parent_cg.slot()) &&
        arm(kRvaPsgGetRefundSubtree,      kChecks[28].bytes_hex, reinterpret_cast<void*>(&detour_psg_get_refund_subtree),      g_orig_psg_get_refund_subtree.slot()) &&
        arm(kRvaUiRefundSubtreePc,        kChecks[29].bytes_hex, reinterpret_cast<void*>(&detour_ui_refund_subtree_pc),        g_orig_ui_refund_subtree_pc.slot()) &&
        arm(kRvaUiRefundSubtreeConsole,   kChecks[30].bytes_hex, reinterpret_cast<void*>(&detour_ui_refund_subtree_console),   g_orig_ui_refund_subtree_console.slot()) &&
        arm(kRvaCanPlaceItem,             kChecks[32].bytes_hex, reinterpret_cast<void*>(&detour_can_place_item),             g_orig_can_place_item.slot()) &&
        arm(kRvaGraphDrawEdge,            kChecks[47].bytes_hex, reinterpret_cast<void*>(&detour_graph_draw_edge),            g_orig_graph_draw_edge.slot());
}
#endif

bool install_atlas_cluster_hooks(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) noexcept {
#if defined(_WIN32)
    if (build_id != NM_BUILD_3_29_3D_328228 || image_base == 0) return false;
    auto install = [&](auto add) { return arm_atlas_cluster_hooks(image_base, hooks, add); };
    if (!g_hooks.install(install, [&](auto h) { return hooks.remove(h) == NM_OK; }, reset_atlas_cluster_state)) {
        return false;
    }
    try {
        logger_logf("INFO", "[ATLAS-CLUSTER] Armed Atlas Cluster Jewel hooks (29 inline hooks + inline mastery skip patch; IsAllocated shared with passive_tree_patch)");
    } catch (...) {
    }
    return true;
#else
    (void)build_id;
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

bool uninstall_atlas_cluster_hooks(HookEngine* hooks) noexcept {
#if defined(_WIN32)
    const bool ok = g_hooks.uninstall([&](auto h) { return hooks && hooks->remove(h) == NM_OK; }, reset_atlas_cluster_state);
    // g_hooks.uninstall skips reset when hooks were never armed (e.g. synthetic build tests).
    if (ok) atlas_cluster_reset_registrations();
    return ok;
#else
    (void)hooks;
    atlas_cluster_reset_registrations();
    return true;
#endif
}

void atlas_set_renderer_skip_vtable(uint64_t vtable) noexcept {
#if defined(_WIN32)
    g_renderer_skip_vtable.store(vtable, std::memory_order_release);
#else
    (void)vtable;
#endif
}

void atlas_cluster_on_area_loading_enter() noexcept {
#if defined(_WIN32)
    if (!g_hooks.ready()) return;
    ActiveCallGuard guard;
    if (!g_hooks.ready()) return;
    const AtlasBindingSnapshot snap = g_binding.snapshot();
    if (!snap.atlas_renderer) return;
    unbind_atlas_renderer(true, snap.active_atlas, nullptr, snap.atlas_renderer);
#endif
}

void atlas_cluster_observe_main_psg(void* psg) noexcept {
#if defined(_WIN32)
    if (!g_hooks.ready() || !psg || g_binding.snapshot().main_psg == psg) return;
    ActiveCallGuard guard;
    if (!g_hooks.ready() || !psg || g_binding.snapshot().main_psg == psg) return;
    bool matches = false;
    guarded_access([&] {
        matches = ptr_readable(psg, sizeof(uint64_t)) && *static_cast<const uint64_t*>(psg) == g_vtable_psg.load();
    });
    if (matches) {
        g_binding.set_main_psg(psg);
    }
#else
    (void)psg;
#endif
}

#if defined(_WIN32)
bool is_atlas_nested_socket_allocated(
    void*          main_psg,
    void*          atlas,
    const uint8_t* socket_row,
    uint16_t       preferred_graph_id) noexcept {
    if (!main_psg || !atlas || !socket_row ||
        !ptr_readable(socket_row, kPassiveRowIsJewelSocketOff + 1) ||
        *(socket_row + kPassiveRowIsJewelSocketOff) == 0 ||
        !ptr_readable(main_psg, kPsgClusterGraphsHeadOffset + sizeof(void*))) {
        return false;
    }
    const uint16_t* alloc_begin = nullptr;
    const uint16_t* alloc_end   = nullptr;
    if (!read_atlas_allocated_range(atlas, alloc_begin, alloc_end) || !alloc_begin || alloc_begin >= alloc_end) {
        return false;
    }
    void** head = *reinterpret_cast<void***>(static_cast<uint8_t*>(main_psg) + kPsgClusterGraphsHeadOffset);
    if (!ptr_readable(head, sizeof(void*))) {
        return false;
    }
    void** node  = reinterpret_cast<void**>(*head);
    size_t guard = 0;
    size_t row_matches = 0;
    bool   single_match_allocated = false;
    while (node != head && guard++ < 1024 && ptr_readable(node, 0x20)) {
        void* cg = *reinterpret_cast<void**>(reinterpret_cast<uint8_t*>(node) + 0x18);
        if (cg && cluster_graph_matches_atlas(cg, atlas)) {
            const auto* nb = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x18);
            const auto* ne = *reinterpret_cast<const uint8_t* const*>(static_cast<const uint8_t*>(cg) + 0x20);
            if (nb && atlas_valid_span(nb, ne, 0x18, kMaxClusterGraphNodes)) {
                const size_t n = static_cast<size_t>(ne - nb) / 0x18;
                for (size_t i = 0; i < n; ++i) {
                    if (!ptr_readable(nb + i * 0x18, 0x18)) {
                        break;
                    }
                    void* ni = *reinterpret_cast<void* const*>(nb + i * 0x18 + 8);
                    if (!ni || !ptr_readable(ni, kGraphNodeRowRefOffset + sizeof(void*))) {
                        continue;
                    }
                    const auto* row = *reinterpret_cast<const uint8_t* const*>(
                        static_cast<const uint8_t*>(ni) + kGraphNodeRowRefOffset);
                    if (row != socket_row) {
                        continue;
                    }
                    uint16_t cid = 0;
                    if (!read_cluster_node_id_checked(ni, cid)) {
                        continue;
                    }
                    const bool is_alloc = atlas_allocated_contains(alloc_begin, alloc_end, cid);
                    if (preferred_graph_id != 0 && cid == preferred_graph_id) {
                        return is_alloc;
                    }
                    ++row_matches;
                    if (row_matches == 1) {
                        single_match_allocated = is_alloc;
                    }
                }
            }
        }
        node = reinterpret_cast<void**>(*node);
    }
    // Fail closed if multiple distinct nested sockets share the same PassiveSkills.dat row
    // and the caller did not supply a matching graph_id.
    return row_matches == 1 && single_match_allocated;
}
#endif

bool atlas_cluster_try_redirect_is_allocated(const void* node_ref, uint8_t& out_allocated) noexcept {
    out_allocated = 0;
#if defined(_WIN32)
    if (!g_hooks.ready() || !node_ref) return false;
    ActiveCallGuard guard;
    if (!g_hooks.ready() || !node_ref) return false;
    bool handled = false;
    return guarded_access([&] {
        const auto* ref = static_cast<const NodeRef*>(node_ref);
        if (!ptr_readable(ref, sizeof(NodeRef)) ||
            !ref->row || !ptr_readable(ref->row, kPassiveRowSkillTypeOffset + sizeof(int32_t))) {
            return;
        }
        const int32_t skill_type = *reinterpret_cast<const int32_t*>(ref->row + kPassiveRowSkillTypeOffset);
        if (skill_type != kPassiveSkillTypeAtlasVal) {
            return;
        }
        void* atlas = get_active_atlas_graph();
        auto  fn    = g_fn_atlas_is_alloc.load(std::memory_order_acquire);
        out_allocated = atlas && fn ? fn(atlas, ref) : 0;
        if (!out_allocated && atlas && ref->is_cluster == 0 &&
            is_atlas_nested_socket_allocated(get_main_psg(), atlas, ref->row, ref->graph_id)) {
            out_allocated = 1;
        }
        handled = true;
    }) && handled;
#else
    (void)node_ref;
    return false;
#endif
}

} // namespace nativemods
