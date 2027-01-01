#include "fast_label_layout.hpp"

#include "address_table.hpp"
#include "exception_wall.hpp"
#include "hook_engine.hpp"
#include "host_work.hpp"
#include "readable_cache.hpp"
#include "shim_logger.hpp"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <mutex>

#if defined(_WIN32)
#  define WIN32_LEAN_AND_MEAN
#  include <windows.h>
#  ifdef exception_code
#    undef exception_code
#  endif
#endif

namespace nativemods {

// ============================================================================
// FastLabelLayoutSolver (host-testable O(N) spatial-hash solver)
// ============================================================================

FastLabelLayoutSolver::FastLabelLayoutSolver() {
    cell_head_.fill(kInvalidIdx);
    grid_nodes_.reserve(2048);
    to_place_.reserve(512);
    placed_indices_.reserve(512);
}

int32_t FastLabelLayoutSolver::to_cell_x(float x) noexcept {
    const double f = std::floor(
        (static_cast<double>(x) - static_cast<double>(kGridMinX)) * (1.0 / static_cast<double>(kCellW)));
    if (!(f >= static_cast<double>(std::numeric_limits<int32_t>::min()))) {
        return std::numeric_limits<int32_t>::min();
    }
    if (f >= static_cast<double>(std::numeric_limits<int32_t>::max())) {
        return std::numeric_limits<int32_t>::max();
    }
    return static_cast<int32_t>(f);
}

int32_t FastLabelLayoutSolver::to_cell_y(float y) noexcept {
    const double f = std::floor(
        (static_cast<double>(y) - static_cast<double>(kGridMinY)) * (1.0 / static_cast<double>(kCellH)));
    if (!(f >= static_cast<double>(std::numeric_limits<int32_t>::min()))) {
        return std::numeric_limits<int32_t>::min();
    }
    if (f >= static_cast<double>(std::numeric_limits<int32_t>::max())) {
        return std::numeric_limits<int32_t>::max();
    }
    return static_cast<int32_t>(f);
}

uint64_t FastLabelLayoutSolver::pack_cell_key(int32_t cx, int32_t cy) noexcept {
    return (static_cast<uint64_t>(static_cast<uint32_t>(cx)) << 32u) |
           static_cast<uint64_t>(static_cast<uint32_t>(cy));
}

size_t FastLabelLayoutSolver::hash_cell(int32_t cx, int32_t cy) noexcept {
    uint64_t k = pack_cell_key(cx, cy);
    k ^= k >> 33u;
    k *= 0xff51afd7ed558ccduLL;
    k ^= k >> 33u;
    return static_cast<size_t>(k) & kHashMask;
}

void FastLabelLayoutSolver::ring_candidate(int ring, int slot, int& out_ix, int& out_iy) noexcept {
    // Vertical-first perimeter order around anchor:
    //   0..1:              (0, -ring), (0, +ring)
    //   2..(4*ring + 1):   (±ix, ±ring) for ix = 1..ring
    //   4*ring + 2..3:     (-ring, 0), (+ring, 0)
    //   4*ring + 4..8r-1:  (±ring, ±iy) for iy = 1..ring-1
    if (slot == 0) {
        out_ix = 0;
        out_iy = -ring;
        return;
    }
    if (slot == 1) {
        out_ix = 0;
        out_iy = ring;
        return;
    }
    const int top_bot_end = 2 + 4 * ring;
    if (slot < top_bot_end) {
        const int k = slot - 2;
        const int ix = (k / 4) + 1;
        const int q = k & 3;
        out_ix = (q & 1) ? ix : -ix;
        out_iy = (q & 2) ? ring : -ring;
        return;
    }
    if (slot == top_bot_end) {
        out_ix = -ring;
        out_iy = 0;
        return;
    }
    if (slot == top_bot_end + 1) {
        out_ix = ring;
        out_iy = 0;
        return;
    }
    const int k = slot - (top_bot_end + 2);
    const int iy = (k / 4) + 1;
    const int q = k & 3;
    out_ix = (q & 1) ? ring : -ring;
    out_iy = (q & 2) ? iy : -iy;
}

void FastLabelLayoutSolver::add_or_update(
    uint32_t entity_id,
    void*    control,
    float    anchor_x,
    float    anchor_y,
    float    width,
    float    height) {
    if (!control || !std::isfinite(anchor_x) || !std::isfinite(anchor_y) ||
        std::abs(anchor_x) > kMaxCoord || std::abs(anchor_y) > kMaxCoord) {
        remove(entity_id);
        return;
    }
    const float safe_w = (std::isfinite(width) && width > 0.0f) ? std::min(width, kMaxDim) : 0.0f;
    const float safe_h = (std::isfinite(height) && height > 0.0f) ? std::min(height, kMaxDim) : 0.0f;

    auto it = id_to_index_.find(entity_id);
    if (it != id_to_index_.end()) {
        FastLabelEntry& e = labels_[it->second];
        const bool same_control = (e.control == control);
        const bool feedback_pos = same_control && e.has_last_written &&
            anchor_x == e.last_written_x && anchor_y == e.last_written_y;
        e.control = control;
        e.width = safe_w;
        e.height = safe_h;
        e.last_seen_gen = gen_;
        if (feedback_pos) {
            // Caller did not reset +0x150/+0x154 back to the projected world anchor; keep prior anchor.
            if (!e.placed) {
                e.placed_x = e.anchor_x;
                e.placed_y = e.anchor_y;
            }
            return;
        }
        e.has_last_written = false;
        if (e.placed) {
            const float next_x = anchor_x + e.offset_x;
            const float next_y = anchor_y + e.offset_y;
            if (std::isfinite(next_x) && std::isfinite(next_y)) {
                e.placed_x = next_x;
                e.placed_y = next_y;
            } else {
                e.placed = false;
                e.placed_x = anchor_x;
                e.placed_y = anchor_y;
                e.offset_x = 0.0f;
                e.offset_y = 0.0f;
            }
        } else {
            e.placed_x = anchor_x;
            e.placed_y = anchor_y;
        }
        e.anchor_x = anchor_x;
        e.anchor_y = anchor_y;
        return;
    }

    const uint32_t idx = static_cast<uint32_t>(labels_.size());
    FastLabelEntry entry{};
    entry.control = control;
    entry.entity_id = entity_id;
    entry.anchor_x = anchor_x;
    entry.anchor_y = anchor_y;
    entry.placed_x = anchor_x;
    entry.placed_y = anchor_y;
    entry.width = safe_w;
    entry.height = safe_h;
    entry.offset_x = 0.0f;
    entry.offset_y = 0.0f;
    entry.last_seen_gen = gen_;
    entry.placed = false;
    entry.has_last_written = false;
    labels_.push_back(entry);
    try {
        id_to_index_.emplace(entity_id, idx);
    } catch (...) {
        labels_.pop_back();
        throw;
    }
}

void FastLabelLayoutSolver::mark_written_back(uint32_t entity_id, float x, float y) noexcept {
    auto it = id_to_index_.find(entity_id);
    if (it == id_to_index_.end()) return;
    FastLabelEntry& e = labels_[it->second];
    e.last_written_x = x;
    e.last_written_y = y;
    e.has_last_written = true;
}

void FastLabelLayoutSolver::remove(uint32_t entity_id) {
    auto it = id_to_index_.find(entity_id);
    if (it == id_to_index_.end()) {
        return;
    }
    const uint32_t idx = it->second;
    const uint32_t last_idx = static_cast<uint32_t>(labels_.size() - 1u);
    if (idx != last_idx) {
        labels_[idx] = labels_[last_idx];
        id_to_index_[labels_[idx].entity_id] = idx;
    }
    labels_.pop_back();
    id_to_index_.erase(it);
}

void FastLabelLayoutSolver::clear() {
    labels_.clear();
    id_to_index_.clear();
    to_place_.clear();
    placed_indices_.clear();
    oversized_labels_.clear();
    grid_nodes_.clear();
    anchor_hints_.clear();
}

void FastLabelLayoutSolver::prune_stale() {
    uint32_t write = 0;
    const uint32_t n = static_cast<uint32_t>(labels_.size());
    for (uint32_t read = 0; read < n; ++read) {
        if (labels_[read].last_seen_gen != gen_) {
            id_to_index_.erase(labels_[read].entity_id);
            continue;
        }
        if (write != read) {
            labels_[write] = labels_[read];
            id_to_index_[labels_[write].entity_id] = write;
        }
        ++write;
    }
    labels_.resize(write);
}

bool FastLabelLayoutSolver::overlaps_grid(float x, float y, float w, float h) const noexcept {
    if (w <= 0.0f || h <= 0.0f) return false;
    for (const uint32_t oidx : oversized_labels_) {
        const FastLabelEntry& other = labels_[oidx];
        if (aabb_overlaps(x, y, w, h, other.placed_x, other.placed_y, other.width, other.height)) {
            return true;
        }
    }
    const int32_t cx0 = to_cell_x(x);
    const int32_t cx1 = to_cell_x(x + w);
    const int32_t cy0 = to_cell_y(y);
    const int32_t cy1 = to_cell_y(y + h);
    const int64_t span_x = static_cast<int64_t>(cx1) - static_cast<int64_t>(cx0) + 1;
    const int64_t span_y = static_cast<int64_t>(cy1) - static_cast<int64_t>(cy0) + 1;
    if (span_x <= 0 || span_y <= 0 ||
        span_x > kMaxLabelGridCells || span_y > kMaxLabelGridCells ||
        span_x * span_y > kMaxLabelGridCells) {
        for (const uint32_t pidx : placed_indices_) {
            const FastLabelEntry& other = labels_[pidx];
            if (aabb_overlaps(x, y, w, h, other.placed_x, other.placed_y, other.width, other.height)) {
                return true;
            }
        }
        return false;
    }
    for (int64_t cy = cy0; cy <= cy1; ++cy) {
        for (int64_t cx = cx0; cx <= cx1; ++cx) {
            uint32_t node = cell_head_[hash_cell(static_cast<int32_t>(cx), static_cast<int32_t>(cy))];
            while (node != kInvalidIdx) {
                const GridNode& gn = grid_nodes_[node];
                const FastLabelEntry& other = labels_[gn.label_idx];
                if (aabb_overlaps(x, y, w, h, other.placed_x, other.placed_y, other.width, other.height)) {
                    return true;
                }
                node = gn.next;
            }
        }
    }
    return false;
}

void FastLabelLayoutSolver::insert_grid(uint32_t label_idx) {
    const FastLabelEntry& e = labels_[label_idx];
    if (e.width <= 0.0f || e.height <= 0.0f) return;
    const double bottom = static_cast<double>(e.placed_y) + static_cast<double>(e.height);
    if (std::isfinite(bottom) && bottom > max_placed_y_) {
        max_placed_y_ = bottom;
    }
    placed_indices_.push_back(label_idx);
    const int32_t cx0 = to_cell_x(e.placed_x);
    const int32_t cx1 = to_cell_x(e.placed_x + e.width);
    const int32_t cy0 = to_cell_y(e.placed_y);
    const int32_t cy1 = to_cell_y(e.placed_y + e.height);
    const int64_t span_x = static_cast<int64_t>(cx1) - static_cast<int64_t>(cx0) + 1;
    const int64_t span_y = static_cast<int64_t>(cy1) - static_cast<int64_t>(cy0) + 1;
    if (span_x <= 0 || span_y <= 0 ||
        span_x > kMaxLabelGridCells || span_y > kMaxLabelGridCells ||
        span_x * span_y > kMaxLabelGridCells) {
        oversized_labels_.push_back(label_idx);
        return;
    }
    for (int64_t cy = cy0; cy <= cy1; ++cy) {
        for (int64_t cx = cx0; cx <= cx1; ++cx) {
            const size_t bucket = hash_cell(static_cast<int32_t>(cx), static_cast<int32_t>(cy));
            const uint32_t node_idx = static_cast<uint32_t>(grid_nodes_.size());
            grid_nodes_.push_back(GridNode{label_idx, cell_head_[bucket]});
            cell_head_[bucket] = node_idx;
        }
    }
}

void FastLabelLayoutSolver::solve() {
    prune_stale();
    if (labels_.empty()) {
        if (++gen_ == 0u) gen_ = 1u;
        return;
    }

    cell_head_.fill(kInvalidIdx);
    grid_nodes_.clear();
    to_place_.clear();
    placed_indices_.clear();
    oversized_labels_.clear();
    anchor_hints_.clear();
    max_placed_y_ = -std::numeric_limits<double>::infinity();

    const uint32_t n = static_cast<uint32_t>(labels_.size());
    // Step 1: Keep already-placed labels at their anchor-shifted positions if non-overlapping.
    for (uint32_t i = 0; i < n; ++i) {
        FastLabelEntry& lbl = labels_[i];
        if (lbl.width <= 0.0f || lbl.height <= 0.0f) {
            lbl.placed_x = lbl.anchor_x;
            lbl.placed_y = lbl.anchor_y;
            lbl.offset_x = 0.0f;
            lbl.offset_y = 0.0f;
            lbl.placed = true;
            continue;
        }
        if (lbl.placed && !overlaps_grid(lbl.placed_x, lbl.placed_y, lbl.width, lbl.height)) {
            insert_grid(i);
        } else {
            lbl.placed = false;
            to_place_.push_back(i);
        }
    }

    // Step 2: Place new or displaced labels via vertical-first local ring search.
    for (const uint32_t idx : to_place_) {
        FastLabelEntry& lbl = labels_[idx];
        const float ax = lbl.anchor_x;
        const float ay = lbl.anchor_y;
        const float w = lbl.width;
        const float h = lbl.height;

        if (!overlaps_grid(ax, ay, w, h)) {
            lbl.placed_x = ax;
            lbl.placed_y = ay;
            lbl.offset_x = 0.0f;
            lbl.offset_y = 0.0f;
            lbl.placed = true;
            insert_grid(idx);
            continue;
        }

        const float eff_w = std::min(w, 1.0e6f);
        const float eff_h = std::min(h, 1.0e6f);
        const float step_x = std::max(std::max(eff_w * 0.5f, 64.0f) + 0.25f, eff_w * 0.5001f);
        const float step_y = std::max(std::max(eff_h, 18.0f) + 0.25f, eff_h * 1.0001f);

        const uint64_t anchor_key = pack_cell_key(to_cell_x(ax), to_cell_y(ay));
        AnchorHint& hint = anchor_hints_[anchor_key];
        int start_ring = 1;
        int start_slot = 0;
        if (hint.valid && w >= hint.min_w && h >= hint.min_h) {
            start_ring = static_cast<int>(hint.ring);
            start_slot = static_cast<int>(hint.slot);
        }

        bool found = false;
        float best_x = ax;
        float best_y = ay;
        int found_ring = kMaxRings;
        int found_slot = 0;

        for (int ring = start_ring; ring <= kMaxRings && !found; ++ring) {
            const int total_slots = 8 * ring;
            const int first_slot = (ring == start_ring) ? start_slot : 0;
            for (int slot = first_slot; slot < total_slots; ++slot) {
                int ix = 0;
                int iy = 0;
                ring_candidate(ring, slot, ix, iy);
                const float cx = ax + static_cast<float>(ix) * step_x;
                const float cy = ay + static_cast<float>(iy) * step_y;
                if (!std::isfinite(cx) || !std::isfinite(cy)) {
                    continue;
                }
                if (!overlaps_grid(cx, cy, w, h)) {
                    best_x = cx;
                    best_y = cy;
                    found_ring = ring;
                    found_slot = slot;
                    found = true;
                    break;
                }
            }
        }

        if (found) {
            hint.valid = true;
            hint.min_w = w;
            hint.min_h = h;
            hint.ring = static_cast<uint16_t>(found_ring);
            hint.slot = static_cast<uint16_t>(found_slot + 1);
            if (hint.slot >= static_cast<uint16_t>(8 * found_ring)) {
                hint.ring = static_cast<uint16_t>(std::min(found_ring + 1, kMaxRings + 1));
                hint.slot = 0;
            }
        } else {
            // Bounded O(1) guaranteed non-overlapping fallback below all placed labels.
            const double step_pad = std::max(1.0, std::abs(max_placed_y_) * 1.0e-5);
            const double fy_d = std::isfinite(max_placed_y_)
                ? std::max(static_cast<double>(ay), max_placed_y_ + step_pad)
                : static_cast<double>(ay);
            float fy = static_cast<float>(fy_d);
            if (!std::isfinite(fy)) {
                fy = ay;
            }
            best_x = ax;
            best_y = fy;
            hint.valid = true;
            hint.ring = static_cast<uint16_t>(kMaxRings + 1);
            hint.slot = 0;
            hint.min_w = w;
            hint.min_h = h;
        }

        lbl.placed_x = best_x;
        lbl.placed_y = best_y;
        lbl.offset_x = best_x - ax;
        lbl.offset_y = best_y - ay;
        lbl.placed = true;
        insert_grid(idx);
    }

    if (++gen_ == 0u) {
        gen_ = 1u;
        for (auto& lbl : labels_) {
            lbl.last_seen_gen = 0u;
        }
    }
}

// ============================================================================
// FastLabelLayoutRegistry
// ============================================================================

FastLabelLayoutSolver& FastLabelLayoutRegistry::get_or_create(void* manager) {
    auto it = managers_.find(manager);
    if (it != managers_.end()) {
        return *it->second.solver;
    }
    ManagerSlot slot{};
    slot.solver = std::make_unique<FastLabelLayoutSolver>();
    FastLabelLayoutSolver& ref = *slot.solver;
    managers_.emplace(manager, std::move(slot));
    return ref;
}

FastLabelLayoutSolver* FastLabelLayoutRegistry::find(void* manager) {
    auto it = managers_.find(manager);
    return it == managers_.end() ? nullptr : it->second.solver.get();
}

bool FastLabelLayoutRegistry::has_seen(void* manager) const {
    return managers_.find(manager) != managers_.end();
}

bool FastLabelLayoutRegistry::is_vanilla_drained(void* manager) const {
    auto it = managers_.find(manager);
    return it != managers_.end() && it->second.vanilla_drained;
}

void FastLabelLayoutRegistry::mark_vanilla_drained(void* manager) {
    auto it = managers_.find(manager);
    if (it != managers_.end()) {
        it->second.vanilla_drained = true;
        return;
    }
    ManagerSlot slot{};
    slot.solver = std::make_unique<FastLabelLayoutSolver>();
    slot.vanilla_drained = true;
    managers_.emplace(manager, std::move(slot));
}

void FastLabelLayoutRegistry::erase(void* manager) {
    managers_.erase(manager);
}

void FastLabelLayoutRegistry::clear_all() {
    managers_.clear();
}

// ============================================================================
// Live Win64 Detours & Lifecycle Management
// ============================================================================

namespace fast_label_layout {

namespace {

bool env_truthy(const char* value) noexcept {
    if (!value) return false;
    auto is_space = [](char c) noexcept {
        return c == ' ' || c == '\t' || c == '\r' || c == '\n';
    };
    while (*value && is_space(*value)) ++value;
    const char* end = value;
    while (*end) ++end;
    while (end > value && is_space(end[-1])) --end;
    const size_t len = static_cast<size_t>(end - value);
    if (len == 0u) return false;
    auto eq_ci = [value, len](const char* lit) noexcept -> bool {
        size_t i = 0;
        for (; i < len && lit[i] != '\0'; ++i) {
            const char ca = (value[i] >= 'A' && value[i] <= 'Z')
                ? static_cast<char>(value[i] + 32)
                : value[i];
            if (ca != lit[i]) return false;
        }
        return i == len && lit[i] == '\0';
    };
    return eq_ci("1") || eq_ci("true") || eq_ci("on") || eq_ci("yes");
}

// Verified UI::Control layout fields & vtable slots (PoE 3.29.3d):
//   +0x150: float pos_x
//   +0x154: float pos_y
//   +0x158: uint8_t pos_x_locked
//   +0x160: uint8_t pos_y_locked
//   vtable[14] (+0x70): float GetWidth(Control*)
//   vtable[15] (+0x78): float GetHeight(Control*)
//   vtable[85] (+0x2a8): void OnPositionChanged(Control*)
constexpr size_t kCtrlMinReadable = 0x168u;
constexpr size_t kCtrlPosXOff = 0x150u;
constexpr size_t kCtrlPosYOff = 0x154u;
constexpr size_t kCtrlPosXLockedOff = 0x158u;
constexpr size_t kCtrlPosYLockedOff = 0x160u;
constexpr size_t kCtrlVtOnPosChangedSlot = 85u;
constexpr size_t kCtrlVtMinEntries = 86u;

#if defined(_WIN32)

constexpr size_t kCtrlVtGetWidthSlot = 14u;
constexpr size_t kCtrlVtGetHeightSlot = 15u;

using AddOrUpdateFn = void(NM_CALL*)(void* self, uint32_t entity_id, void* control);
using UpdateFn      = void(NM_CALL*)(void* self);
using RemoveFn      = void(NM_CALL*)(void* self, uint32_t entity_id);
using DtorFn        = void(NM_CALL*)(void* self);

HookBatch<4>               g_batch;
HookOriginal<AddOrUpdateFn> g_orig_add_or_update;
HookOriginal<UpdateFn>      g_orig_update;
HookOriginal<RemoveFn>      g_orig_remove;
HookOriginal<DtorFn>        g_orig_dtor;

std::mutex                 g_registry_mutex;
FastLabelLayoutRegistry    g_registry;

struct ActiveGuard {
    ActiveGuard() noexcept { g_batch.active.fetch_add(1u, std::memory_order_acq_rel); }
    ~ActiveGuard() noexcept { g_batch.active.fetch_sub(1u, std::memory_order_release); }
};

// Verified LabelLayoutManager header fields (PoE 3.29.3d):
//   +0x00: uint8_t is_clean
//   +0x08: LabelCluster* clusters_begin
//   +0x10: LabelCluster* clusters_end
constexpr size_t kMgrSize = 0x50u;
constexpr size_t kMgrClustersBeginOff = 0x08u;
constexpr size_t kMgrClustersEndOff = 0x10u;

bool read_mgr_is_clean(void* self, uint8_t& out_clean) noexcept {
    out_clean = 0u;
    if (!self) return false;
    struct Ctx {
        void*   self;
        uint8_t clean;
    } ctx{self, 0u};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_readable_cached(c->self, kMgrSize)) return -1;
        c->clean = *static_cast<const uint8_t*>(c->self);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &ctx, &rc, &ex) != NM_OK || rc != 0) return false;
    out_clean = ctx.clean;
    return true;
}

void write_mgr_is_clean(void* self, uint8_t value) noexcept {
    if (!self) return;
    struct Ctx {
        void*   self;
        uint8_t value;
    } ctx{self, value};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<Ctx*>(raw);
        if (!ptr_check_cached(c->self, kMgrSize, true)) return -1;
        *static_cast<uint8_t*>(c->self) = c->value;
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    (void)invoke_guarded(fn, &ctx, &rc, &ex);
}

// Drains any pre-existing vanilla clusters on first encounter (mid-session attach) using
// PoE's own allocator via orig_update with is_clean = 1. Strictly POD inside invoke_guarded.
// Returns true only when clusters_begin == clusters_end or orig_update succeeded.
bool drain_vanilla_clusters_if_needed(void* self) noexcept {
    if (!self) return false;
    struct CheckCtx {
        void* self;
        bool  has_clusters;
    } ctx{self, false};
    auto check_fn = [](void* raw) -> int64_t {
        auto* c = static_cast<CheckCtx*>(raw);
        if (!ptr_readable_cached(c->self, kMgrSize)) return -1;
        const auto* base = static_cast<const uint8_t*>(c->self);
        void* begin = nullptr;
        void* end = nullptr;
        std::memcpy(&begin, base + kMgrClustersBeginOff, sizeof(begin));
        std::memcpy(&end, base + kMgrClustersEndOff, sizeof(end));
        c->has_clusters = (begin != end);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(check_fn, &ctx, &rc, &ex) != NM_OK || rc != 0) {
        return false;
    }
    if (!ctx.has_clusters) {
        return true;
    }

    auto orig_upd = g_orig_update.load();
    if (!orig_upd) return false;
    struct DrainCtx {
        void*    self;
        UpdateFn orig_upd;
        uint8_t  prev_clean;
        bool     saved_clean;
    } dctx{self, orig_upd, 0u, false};
    auto drain_fn = [](void* raw) -> int64_t {
        auto* d = static_cast<DrainCtx*>(raw);
        if (!ptr_writable(d->self, kMgrSize)) return -1;
        d->prev_clean = *static_cast<uint8_t*>(d->self);
        d->saved_clean = true;
        *static_cast<uint8_t*>(d->self) = 1u;
        d->orig_upd(d->self);
        return 0;
    };
    const nm_status_t st = invoke_guarded(drain_fn, &dctx, &rc, &ex);
    if (st == NM_OK && rc == 0) {
        return true;
    }
    if (dctx.saved_clean) {
        write_mgr_is_clean(self, dctx.prev_clean);
    }
    return false;
}

bool read_control_metrics(
    void*  control,
    float& out_x,
    float& out_y,
    float& out_w,
    float& out_h) noexcept {
    if (!control) return false;
    struct ReadCtx {
        void* ctrl;
        float x;
        float y;
        float w;
        float h;
    } ctx{control, 0.0f, 0.0f, 0.0f, 0.0f};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<ReadCtx*>(raw);
        if (!ptr_readable_cached(c->ctrl, kCtrlMinReadable)) return -1;
        void* const* vt = *reinterpret_cast<void* const* const*>(c->ctrl);
        if (!vt || !ptr_readable_cached(vt, kCtrlVtMinEntries * sizeof(void*))) return -2;
        using GetFloatFn = float(NM_CALL*)(void*);
        auto get_w = reinterpret_cast<GetFloatFn>(vt[kCtrlVtGetWidthSlot]);
        auto get_h = reinterpret_cast<GetFloatFn>(vt[kCtrlVtGetHeightSlot]);
        if (!get_w || !get_h) return -3;
        const auto* base = static_cast<const uint8_t*>(c->ctrl);
        std::memcpy(&c->x, base + kCtrlPosXOff, sizeof(c->x));
        std::memcpy(&c->y, base + kCtrlPosYOff, sizeof(c->y));
        c->w = get_w(c->ctrl);
        c->h = get_h(c->ctrl);
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &ctx, &rc, &ex) != NM_OK || rc != 0) return false;
    out_x = ctx.x;
    out_y = ctx.y;
    out_w = ctx.w;
    out_h = ctx.h;
    return true;
}

void reset_state() noexcept {
    // Keep g_orig_* intact: UntilUnload hooks must remain callable by draining/late detours.
    try {
        std::lock_guard<std::mutex> lock(g_registry_mutex);
        g_registry.clear_all();
    } catch (...) {
    }
}

void NM_CALL detour_add_or_update(void* self, uint32_t entity_id, void* control) {
    ActiveWork work;
    if (self && work.admitted() && g_batch.ready()) {
        ActiveGuard active;
        if (g_batch.ready()) {
            float ax = 0.0f;
            float ay = 0.0f;
            float w = 0.0f;
            float h = 0.0f;
            if (!control || !read_control_metrics(control, ax, ay, w, h)) {
                try {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    if (FastLabelLayoutSolver* solver = g_registry.find(self)) {
                        solver->remove(entity_id);
                    }
                } catch (...) {
                }
                return;
            }

            try {
                bool needs_drain = false;
                {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    needs_drain = !g_registry.is_vanilla_drained(self);
                }
                const bool drained = needs_drain && drain_vanilla_clusters_if_needed(self);
                write_mgr_is_clean(self, 0u);

                std::lock_guard<std::mutex> lock(g_registry_mutex);
                if (drained) {
                    g_registry.mark_vanilla_drained(self);
                }
                g_registry.get_or_create(self).add_or_update(entity_id, control, ax, ay, w, h);
            } catch (...) {
            }
            return;
        }
    }
    auto orig = g_orig_add_or_update.load();
    if (orig) orig(self, entity_id, control);
}

void NM_CALL detour_update(void* self) {
    ActiveWork work;
    if (self && work.admitted() && g_batch.ready()) {
        ActiveGuard active;
        if (g_batch.ready()) {
            uint8_t is_clean = 0u;
            if (!read_mgr_is_clean(self, is_clean)) {
                return;
            }

            try {
                bool needs_drain = false;
                {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    needs_drain = !g_registry.is_vanilla_drained(self);
                }
                if (needs_drain && drain_vanilla_clusters_if_needed(self)) {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    g_registry.mark_vanilla_drained(self);
                }

                if (is_clean != 0u) {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    if (FastLabelLayoutSolver* solver = g_registry.find(self)) {
                        solver->clear();
                    }
                    return;
                }

                struct WriteTarget {
                    uint32_t entity_id;
                    void*    control;
                    float    x;
                    float    y;
                    float    written_x;
                    float    written_y;
                    bool     wrote;
                };
                static thread_local std::vector<WriteTarget> t_writes;
                std::vector<WriteTarget> writes;
                writes.swap(t_writes);
                writes.clear();
                {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    FastLabelLayoutSolver& solver = g_registry.get_or_create(self);
                    solver.solve();
                    const auto& placed = solver.labels();
                    writes.reserve(placed.size());
                    for (const FastLabelEntry& e : placed) {
                        if (e.control) {
                            writes.push_back(WriteTarget{
                                e.entity_id, e.control, e.placed_x, e.placed_y, 0.0f, 0.0f, false});
                        }
                    }
                }

                // Mark clean before callbacks so a re-entrant AddOrUpdate setting is_clean = 0 is preserved.
                write_mgr_is_clean(self, 1u);

                // Write-back outside g_registry_mutex on a local buffer so re-entrant Update is safe.
                for (WriteTarget& wt : writes) {
                    wt.wrote = write_back_control_pos(
                        wt.control, wt.x, wt.y, &wt.written_x, &wt.written_y);
                }
                {
                    std::lock_guard<std::mutex> lock(g_registry_mutex);
                    if (FastLabelLayoutSolver* solver = g_registry.find(self)) {
                        for (const WriteTarget& wt : writes) {
                            if (wt.wrote) {
                                solver->mark_written_back(wt.entity_id, wt.written_x, wt.written_y);
                            }
                        }
                    }
                }
                writes.clear();
                if (writes.capacity() > t_writes.capacity()) {
                    t_writes.swap(writes);
                }
            } catch (...) {
            }
            return;
        }
    }
    auto orig = g_orig_update.load();
    if (orig) orig(self);
}

void NM_CALL detour_remove(void* self, uint32_t entity_id) {
    ActiveWork work;
    if (self && work.admitted() && g_batch.ready()) {
        ActiveGuard active;
        if (g_batch.ready()) {
            try {
                std::lock_guard<std::mutex> lock(g_registry_mutex);
                if (FastLabelLayoutSolver* solver = g_registry.find(self)) {
                    solver->remove(entity_id);
                }
            } catch (...) {
            }
            return;
        }
    }
    auto orig = g_orig_remove.load();
    if (orig) orig(self, entity_id);
}

void NM_CALL detour_dtor(void* self) {
    ActiveWork work;
    if (self && work.admitted() && g_batch.ready()) {
        ActiveGuard active;
        if (g_batch.ready()) {
            try {
                std::lock_guard<std::mutex> lock(g_registry_mutex);
                g_registry.erase(self);
            } catch (...) {
            }
        }
    }
    auto orig = g_orig_dtor.load();
    if (orig) {
        orig(self);
    }
}

#endif // _WIN32

} // namespace

bool disabled_by_env() noexcept {
#if defined(_WIN32)
    char buf[64] = {};
    const DWORD n = GetEnvironmentVariableA("LECE_DISABLE_FAST_LABEL_LAYOUT", buf, sizeof(buf));
    if (n == 0u || n >= sizeof(buf)) return false;
    return env_truthy(buf);
#else
    return env_truthy(std::getenv("LECE_DISABLE_FAST_LABEL_LAYOUT"));
#endif
}

bool write_back_control_pos(
    void*  control,
    float  placed_x,
    float  placed_y,
    float* out_final_x,
    float* out_final_y) noexcept {
    if (!control || !std::isfinite(placed_x) || !std::isfinite(placed_y)) return false;
    struct WriteCtx {
        void* ctrl;
        float px;
        float py;
        float final_x;
        float final_y;
    } ctx{control, placed_x, placed_y, 0.0f, 0.0f};
    auto fn = [](void* raw) -> int64_t {
        auto* c = static_cast<WriteCtx*>(raw);
        if (!ptr_check_cached(c->ctrl, kCtrlMinReadable, true)) return -1;
        void* const* vt = *reinterpret_cast<void* const* const*>(c->ctrl);
        if (!vt || !ptr_readable_cached(vt, kCtrlVtMinEntries * sizeof(void*))) return -2;
        using OnPosChangedFn = void(NM_CALL*)(void*);
        auto on_pos_changed = reinterpret_cast<OnPosChangedFn>(vt[kCtrlVtOnPosChangedSlot]);
        if (!on_pos_changed) return -3;
        auto* base = static_cast<uint8_t*>(c->ctrl);
        auto* cur_x = reinterpret_cast<float*>(base + kCtrlPosXOff);
        auto* cur_y = reinterpret_cast<float*>(base + kCtrlPosYOff);
        const uint8_t x_locked = base[kCtrlPosXLockedOff];
        const uint8_t y_locked = base[kCtrlPosYLockedOff];
        const bool update_x = (x_locked == 0u && *cur_x != c->px);
        const bool update_y = (y_locked == 0u && *cur_y != c->py);
        if (update_x) {
            *cur_x = c->px;
        }
        if (update_y) {
            *cur_y = c->py;
        }
        c->final_x = *cur_x;
        c->final_y = *cur_y;
        if (update_x || update_y) {
            on_pos_changed(c->ctrl);
        }
        return 0;
    };
    int64_t rc = 0;
    nm_exception_info_t ex{};
    if (invoke_guarded(fn, &ctx, &rc, &ex) != NM_OK || rc != 0) return false;
    if (out_final_x) *out_final_x = ctx.final_x;
    if (out_final_y) *out_final_y = ctx.final_y;
    return true;
}

bool install(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks) {
#if defined(_WIN32)
    if (disabled_by_env()) {
        logger_logf("INFO", "[UI] Fast ground-item label layout disabled via LECE_DISABLE_FAST_LABEL_LAYOUT");
        return false;
    }
    if (build_id == NM_BUILD_UNKNOWN || build_id == NM_BUILD_SYNTHETIC || image_base == 0ull) {
        return false;
    }

    const EmbeddedSymbol* s_add = find_symbol(build_id, "ui.label_layout_add_or_update");
    const EmbeddedSymbol* s_upd = find_symbol(build_id, "ui.label_layout_update");
    const EmbeddedSymbol* s_rem = find_symbol(build_id, "ui.label_layout_remove");
    const EmbeddedSymbol* s_dtor = find_symbol(build_id, "ui.label_layout_dtor");
    if (!s_add || !s_upd || !s_rem || !s_dtor ||
        s_add->rva == 0ull || s_upd->rva == 0ull || s_rem->rva == 0ull || s_dtor->rva == 0ull) {
        logger_logf("INFO", "[UI] Fast ground-item label layout skipped (symbols unverified on active build)");
        return false;
    }

    constexpr auto lifetime = HookEngine::ContinuationLifetime::UntilUnload;
    auto remove_fn = [&](nm_hook_handle_t h) noexcept {
        const nm_status_t st = hooks.remove(h);
        return st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND;
    };
    auto reset_fn = [&]() noexcept { reset_state(); };
    auto arm_fn = [&](auto&& add) noexcept -> bool {
        auto arm_one = [&](const EmbeddedSymbol* sym, void* detour, void** orig_slot) noexcept -> bool {
            const uint64_t target = image_base + sym->rva;
            if (!ptr_readable_cached(reinterpret_cast<const void*>(static_cast<uintptr_t>(target)), 32u)) {
                return false;
            }
            nm_hook_handle_t h = NM_HOOK_INVALID;
            const nm_status_t st = hooks.install_inline(
                target,
                sym->expected_bytes_hex,
                detour,
                orig_slot,
                &h,
                nullptr,
                lifetime);
            return st == NM_OK && add(h);
        };
        return arm_one(s_add, reinterpret_cast<void*>(&detour_add_or_update), g_orig_add_or_update.slot()) &&
               arm_one(s_upd, reinterpret_cast<void*>(&detour_update), g_orig_update.slot()) &&
               arm_one(s_rem, reinterpret_cast<void*>(&detour_remove), g_orig_remove.slot()) &&
               arm_one(s_dtor, reinterpret_cast<void*>(&detour_dtor), g_orig_dtor.slot());
    };

    const bool ok = g_batch.install(arm_fn, remove_fn, reset_fn);
    logger_logf(
        "INFO",
        "[UI] Fast O(N) ground-item label layout hooks (%s; LECE_DISABLE_FAST_LABEL_LAYOUT=1 to opt out)",
        ok ? "OK" : "SKIP");
    return ok;
#else
    (void)build_id;
    (void)image_base;
    (void)hooks;
    return false;
#endif
}

bool reset(HookEngine* hooks) noexcept {
#if defined(_WIN32)
    auto remove_fn = [&](nm_hook_handle_t h) noexcept {
        if (!hooks) return false;
        const nm_status_t st = hooks->remove(h);
        return st == NM_OK || st == NM_ERR_HOOK_NOT_FOUND;
    };
    auto reset_fn = [&]() noexcept { reset_state(); };
    return g_batch.uninstall(remove_fn, reset_fn);
#else
    (void)hooks;
    return true;
#endif
}

} // namespace fast_label_layout

} // namespace nativemods
