#pragma once

#include "nativemods_abi.h"

#include <array>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <unordered_map>
#include <vector>

namespace nativemods {

class HookEngine;

// One tracked label in a LabelLayoutManager instance.
struct FastLabelEntry {
    void*    control = nullptr;
    uint32_t entity_id = 0;
    float    anchor_x = 0.0f;
    float    anchor_y = 0.0f;
    float    placed_x = 0.0f;
    float    placed_y = 0.0f;
    float    width = 0.0f;
    float    height = 0.0f;
    float    offset_x = 0.0f;
    float    offset_y = 0.0f;
    uint32_t last_seen_gen = 0;
    float    last_written_x = 0.0f;
    float    last_written_y = 0.0f;
    bool     placed = false;
    bool     has_last_written = false;
};

// Pure, host-testable O(N) spatial-hash label layout solver replacing PoE 3.29's
// O(N^3)-O(N^4) LabelLayoutManager cluster solver.
class FastLabelLayoutSolver {
public:
    static constexpr float    kCellW = 128.0f;
    static constexpr float    kCellH = 32.0f;
    static constexpr float    kGridMinX = -512.0f;
    static constexpr float    kGridMinY = -512.0f;
    static constexpr size_t   kHashBuckets = 8192u;
    static constexpr size_t   kHashMask = kHashBuckets - 1u;
    static constexpr int64_t  kMaxLabelGridCells = 256;
    static constexpr int      kMaxRings = 32;
    static constexpr uint32_t kInvalidIdx = 0xFFFFFFFFu;
    static constexpr float    kMaxCoord = 1.0e9f;
    static constexpr float    kMaxDim = 1.0e6f;

    FastLabelLayoutSolver();

    void add_or_update(
        uint32_t entity_id,
        void*    control,
        float    anchor_x,
        float    anchor_y,
        float    width,
        float    height);

    void mark_written_back(uint32_t entity_id, float x, float y) noexcept;
    void remove(uint32_t entity_id);
    void solve();
    void clear();

    const std::vector<FastLabelEntry>& labels() const noexcept { return labels_; }
    size_t count() const noexcept { return labels_.size(); }

    static bool aabb_overlaps(
        float ax, float ay, float aw, float ah,
        float bx, float by, float bw, float bh) noexcept {
        const double dax = static_cast<double>(ax);
        const double day = static_cast<double>(ay);
        const double dbx = static_cast<double>(bx);
        const double dby = static_cast<double>(by);
        return dax < dbx + static_cast<double>(bw) &&
               dbx < dax + static_cast<double>(aw) &&
               day < dby + static_cast<double>(bh) &&
               dby < day + static_cast<double>(ah);
    }

private:
    struct GridNode {
        uint32_t label_idx = 0;
        uint32_t next = kInvalidIdx;
    };

    struct AnchorHint {
        uint16_t ring = 1;
        uint16_t slot = 0;
        float    min_w = 0.0f;
        float    min_h = 0.0f;
        bool     valid = false;
    };

    static int32_t  to_cell_x(float x) noexcept;
    static int32_t  to_cell_y(float y) noexcept;
    static uint64_t pack_cell_key(int32_t cx, int32_t cy) noexcept;
    static size_t   hash_cell(int32_t cx, int32_t cy) noexcept;
    static void     ring_candidate(int ring, int slot, int& out_ix, int& out_iy) noexcept;

    bool overlaps_grid(float x, float y, float w, float h) const noexcept;
    void insert_grid(uint32_t label_idx);
    void prune_stale();

    std::vector<FastLabelEntry>              labels_;
    std::unordered_map<uint32_t, uint32_t>   id_to_index_;
    std::vector<uint32_t>                    to_place_;
    std::vector<uint32_t>                    placed_indices_;
    std::vector<uint32_t>                    oversized_labels_;
    std::vector<GridNode>                    grid_nodes_;
    std::array<uint32_t, kHashBuckets>       cell_head_;
    std::unordered_map<uint64_t, AnchorHint> anchor_hints_;
    uint32_t                                 gen_ = 1;
    double                                   max_placed_y_ = 0.0;
};

// Multi-manager side-table keyed by LabelLayoutManager* (e.g. WorldLabelManager+0x3e8 / +0x438).
class FastLabelLayoutRegistry {
public:
    FastLabelLayoutSolver& get_or_create(void* manager);
    FastLabelLayoutSolver* find(void* manager);
    bool                   has_seen(void* manager) const;
    bool                   is_vanilla_drained(void* manager) const;
    void                   mark_vanilla_drained(void* manager);
    void                   erase(void* manager);
    void                   clear_all();
    size_t                 manager_count() const noexcept { return managers_.size(); }

private:
    struct ManagerSlot {
        std::unique_ptr<FastLabelLayoutSolver> solver;
        bool                                   vanilla_drained = false;
    };

    std::unordered_map<void*, ManagerSlot> managers_;
};

namespace fast_label_layout {

// Returns true when LECE_DISABLE_FAST_LABEL_LAYOUT is set to a truthy value (1/true/on/yes).
bool disabled_by_env() noexcept;

// Writes unlocked pos_x/pos_y to UI::Control (+0x150/+0x154) before firing OnPositionChanged once.
bool write_back_control_pos(
    void*  control,
    float  placed_x,
    float  placed_y,
    float* out_final_x = nullptr,
    float* out_final_y = nullptr) noexcept;

// Installs all 4 LabelLayoutManager hooks atomically via HookBatch<4> (skipped if disabled by env
// or if any symbol is unverified/unavailable for the active build).
bool install(nm_build_id_t build_id, uint64_t image_base, HookEngine& hooks);

// Unhooks atomically and clears all side-table state.
bool reset(HookEngine* hooks) noexcept;

} // namespace fast_label_layout

} // namespace nativemods
