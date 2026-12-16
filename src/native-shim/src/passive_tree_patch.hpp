#pragma once

#include <cstddef>
#include <cstdint>

namespace nativemods {

class HookEngine;

namespace passive_tree_patch {

// Expanded visitedCluster bitset capacity: 16 large cluster sockets * 39 nodes/socket = 624 bits.
// Strictly below 0x3e8 (1000), which the client uses as a flag offset in cluster node indexing.
inline constexpr uint32_t kStockClusterBitsetBits = 6u * 39u;   // 234 (0xea)
inline constexpr uint32_t kPatchedClusterBitsetBits = 16u * 39u; // 624 (0x270)
static_assert(kPatchedClusterBitsetBits < 0x3e8u, "visitedCluster capacity must stay below 0x3e8");

// Exact size of the raw PassiveSkills.dat row-index calculation replaced in FindConnectedNodes.
inline constexpr size_t kBug1PatchSize = 54u;

// Struct field offsets verified against Game.patched.exe 3.29.3d PassiveSkillTree::FindConnectedNodes.
inline constexpr size_t kTreeMainGraphHolderOffset = 0x160u;
inline constexpr size_t kHolderMainGraphOffset     = 0x28u;
inline constexpr size_t kMainGraphNodeMapOffset    = 0x20u;
inline constexpr size_t kNodeMapEndOffset          = 0x08u;
inline constexpr size_t kNodeMapIterNodeOffset     = 0x10u;
inline constexpr size_t kGraphNodeIndexOffset      = 0x18u;

// Struct field offsets verified against Game.patched.exe 3.29.3d AtlasPassiveTreeMasteryClick (0x1409a0e40).
// Clicking an IsJustIcon=1 node on the Atlas tree (SkillType=1) without an AtlasSubTree reference
// passes &row->AtlasSubTree_table_ptr (+0xd4, NULL) to dat_ensure_loaded (0x1401297c0), crashing at +0x28.
inline constexpr size_t kNodeUiGraphNodeOffset     = 0x298u;
inline constexpr size_t kGraphNodeRowOffset        = 0x08u;
inline constexpr size_t kGraphNodeGroupOffset      = 0x28u;
inline constexpr size_t kPassiveRowAscendancyKey   = 0x66u;
inline constexpr size_t kGroupIsAscendancyOffset   = 0x8cu;
inline constexpr size_t kPassiveRowAtlasSubTreeRow = 0xccu;
inline constexpr size_t kPassiveRowAtlasSubTreeTbl = 0xd4u;

// Struct field offsets verified against Game.patched.exe 3.29.3d PassiveSkillTreeUI::RenderSelf
// (0x14098d7a0), DrawJewelRadii (0x1409816d0), and DrawJewelRadius (0x1409819c0).
inline constexpr size_t kTreeUiRenderOffsetX       = 0x668u;
inline constexpr size_t kTreeUiRenderOffsetY       = 0x66cu;
inline constexpr size_t kJewelRadiusCtxPassPtr     = 0x28u;

// Struct field offsets verified against Game.patched.exe 3.29.3d MasteryPopup::OpenMasteryPopup
// (0x1409b4d00) and UIElement::GetAbsolutePosition (0x1418b1250).
inline constexpr size_t kUiElementPosXOffset       = 0x150u;
inline constexpr size_t kUiElementPosYOffset       = 0x154u;
inline constexpr size_t kUiElementScaleOffset      = 0x168u;
inline constexpr size_t kUiElementParentOffset     = 0x1e0u;
inline constexpr size_t kUiElementFlagsOffset      = 0x1e8u;
inline constexpr size_t kUiElementWidthOffset      = 0x268u;
inline constexpr size_t kUiElementHeightOffset     = 0x26cu;
inline constexpr size_t kUiElementOnPosChangedVOff = 0x2a8u;
inline constexpr size_t kMasteryPopupNodeUiOffset  = 0x330u;
inline constexpr uint32_t kUiElementVisibleBit     = 11u;

// Signature match offsets relative to the scanned .text buffer start.
struct MatchLocations {
    size_t entry_offset         = 0; // PassiveSkillTree::FindConnectedNodes entry
    size_t bug2_imm_offset      = 0; // 4-byte immediate inside `mov edx, 0xea`
    size_t bug1_offset          = 0; // start of 54-byte raw PassiveSkills.dat row-index block
    size_t node_map_find_offset = 0; // mainGraph->nodeMap.find(map, &out_it, slot_row)
};

struct AtlasMasteryClickLocation {
    size_t entry_offset      = 0; // AtlasPassiveTreeMasteryClick entry
    size_t crash_site_offset = 0; // unchecked `lea rcx, [rbx + 0xd4]; call dat_ensure_loaded`
};

struct AscendancyJewelRadiusLocations {
    size_t render_ascendancy_panels_offset = 0; // PassiveSkillTreeUI::RenderAscendancyPanels
    size_t draw_jewel_radii_offset         = 0; // PassiveSkillTreeUI::DrawJewelRadii
    size_t draw_jewel_radius_offset        = 0; // PassiveSkillTreeUI::DrawJewelRadius
};

struct AscendancyMasteryPopupLocations {
    size_t open_mastery_popup_offset = 0; // MasteryPopup::OpenMasteryPopup
    size_t get_abs_pos_offset        = 0; // UIElement::GetAbsolutePosition
};

using NodeMapFindFn = void* (*)(const void* map, void** out_it, const void* key_ptr);

// Scans a .text buffer for the exact unique signatures of PassiveSkillTree::FindConnectedNodes
// (entry, Bug 2 visitedCluster resize immediate, Bug 1 raw-row-index block) and nodeMap.find.
// Fails closed (returns false) if any signature is missing or ambiguous (>1 match).
bool find_patch_locations(const uint8_t* code, size_t code_size, MatchLocations& out) noexcept;

// Scans a .text buffer for the exact unique signatures of AtlasPassiveTreeMasteryClick
// (entry prologue + unchecked AtlasSubTree lookup site). Fails closed on missing/ambiguous match.
bool find_atlas_mastery_click_location(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasMasteryClickLocation& out) noexcept;

// Scans a .text buffer for the exact unique signatures of RenderAscendancyPanels, DrawJewelRadii,
// and DrawJewelRadius. Fails closed if any signature is missing or ambiguous (>1 match).
bool find_ascendancy_jewel_radius_locations(
    const uint8_t*                  code,
    size_t                          code_size,
    AscendancyJewelRadiusLocations& out) noexcept;

// Scans a .text buffer for the exact unique signatures of MasteryPopup::OpenMasteryPopup and
// UIElement::GetAbsolutePosition. Fails closed if any signature is missing or ambiguous (>1 match).
bool find_ascendancy_mastery_popup_locations(
    const uint8_t*                   code,
    size_t                           code_size,
    AscendancyMasteryPopupLocations& out) noexcept;

// Computes the local (pos.x, pos.y) for MasteryPopup so it opens beside an Ascendancy mastery
// node in screen space (outside any enclosing Ascendancy panel if min_screen_x > node right edge)
// instead of at the node's raw unshifted group coordinates.
bool compute_ascendancy_mastery_popup_pos(
    const float node_abs[2],
    float       node_scale,
    const float node_wh[2],
    const float popup_abs[2],
    float       popup_scale,
    float       popup_h,
    const float popup_cur_pos[2],
    float       min_screen_x,
    float       out_pos[2]) noexcept;

// Offsets for Player::GetMainPassiveTreeState + PassiveTreeState::IsAllocated redirection.
constexpr size_t   kPlayerClientDataOffset         = 0x320u;
constexpr size_t   kClientDataMainTreeOffset       = 0xc2e0u;
constexpr size_t   kClientDataActiveAtlasIdxOffset = 0xc2f0u;
constexpr size_t   kClientDataAtlasTreesBaseOffset = 0xc2f8u;
constexpr size_t   kClientDataAtlasTreeStride      = 0x10u;
constexpr uint8_t  kClientDataMaxAtlasTreeSlots    = 8u;
constexpr size_t   kClientDataGenesisTreeOffset    = 0xc388u;
constexpr size_t   kPassiveRowSkillTypeOffset      = 0xb8u;
constexpr uint32_t kPassiveSkillTypeAtlas          = 1u;
constexpr uint32_t kPassiveSkillTypeGenesis        = 2u;

struct AtlasJewelSocketLocations {
    size_t get_main_tree_state_offset = 0; // Player::GetMainPassiveTreeState
    size_t is_allocated_offset        = 0; // Main PassiveTreeState::IsAllocated (+0x180)
    size_t base_is_allocated_offset   = 0; // BasePassiveTreeState::IsAllocated (Atlas/Genesis, +0x178)
};

// Scans a .text buffer for Player::GetMainPassiveTreeState and Inventory::CanPlaceItem's
// PassiveTreeState::IsAllocated call target. Returns false unless both resolve uniquely.
bool find_atlas_jewel_socket_locations(
    const uint8_t*             code,
    size_t                     code_size,
    AtlasJewelSocketLocations& out) noexcept;

// Given a PassiveTreeState::IsAllocated(tree_state, node_ref) call and the thread's most recent
// (client_data, main_tree_state) pair from Player::GetMainPassiveTreeState, returns the active
// Atlas or Genesis PassiveTreeState* when node_ref points to an Atlas/Genesis PassiveSkills row
// and tree_state is still the current Main PassiveTreeState*. Returns nullptr if no redirect applies.
void* select_tree_state_for_node_ref(
    void*       tree_state,
    const void* node_ref,
    const void* last_client_data,
    const void* last_main_tree_state) noexcept;

// Offsets for BrequelSkillTreeCanvas::UpdateNode lazy JewelSlotUI initialization (Genesis Tree).
constexpr size_t kCanvasClientDataOffset     = 0x640u;
constexpr size_t kNodeUiJewelSlotIndexOffset = 0x680u;
constexpr size_t kNodeUiJewelSlotPtrOffset   = 0x688u;
constexpr size_t kNodeUiClientDataOffset     = 0x778u;

struct BrequelJewelSlotLocations {
    size_t brequel_update_node_offset = 0; // BrequelSkillTreeCanvas::UpdateNode (vtbl[+0x18])
    size_t node_set_client_data_offset = 0; // PassiveSkillNodeUI::SetClientData
};

// Scans a .text buffer for BrequelSkillTreeCanvas::UpdateNode and PassiveSkillNodeUI::SetClientData.
// Fails closed (returns false) unless both resolve uniquely.
bool find_brequel_jewel_slot_locations(
    const uint8_t*             code,
    size_t                     code_size,
    BrequelJewelSlotLocations& out) noexcept;

// Returns true iff a Genesis PassiveSkillNodeUI is a jewel socket (slot_idx >= 0) whose
// m_clientData (+0x778) and m_jewelSlot (+0x688) are still null while canvas->m_clientData (+0x640)
// is non-null, setting out_client_data to canvas->m_clientData.
bool should_init_brequel_jewel_slot_client_data(
    const void* canvas,
    const void* node_ui,
    void*&      out_client_data) noexcept;

// Offsets for MainInventoryGridUI::SendPickUpItem virtual-cursor bypass when Genesis Tree is open.
constexpr size_t kMainInvClientDataOffset         = 0x2E0u;
constexpr size_t kMainInvInventoryIdOffset        = 0x5C0u;
constexpr size_t kInvItemUiEntityOffset           = 0x420u;
constexpr size_t kItemEntityLockedFlagAOffset     = 0x2Bu;
constexpr size_t kItemEntityLockedFlagBOffset     = 0x2Cu;
constexpr size_t kBaseCompInfoOffset              = 0x10u;
constexpr size_t kBaseInfoBaseItemTypeRowOffset   = 0x68u;
constexpr size_t kInGameUiShouldVirtualVtblOffset = 0x878u;
constexpr size_t kInGameUiBrequelWindowVtblOffset = 0x1030u;

struct BrequelJewelPickupLocations {
    size_t main_inv_send_pickup_offset = 0; // MainInventoryGridUI::SendPickUpItem (vtbl[+0x500])
    size_t main_inv_lookup_item_offset = 0; // MainInventoryGridUI::LookupItemUI
    size_t client_send_pickup_offset   = 0; // ClientConn::SendPickUpItem (C->S 0x0028)
    size_t get_ingame_ui_offset        = 0; // GetInGameUI()
    size_t get_base_comp_offset        = 0; // Entity::GetComponent<Base>()
};

// Scans a .text buffer for MainInventoryGridUI::SendPickUpItem, GetInGameUI, GetBaseComponent,
// and resolves LookupItemUI (+0xa4) and ClientConn::SendPickUpItem (+0x2b5). Fails closed.
bool find_brequel_jewel_pickup_locations(
    const uint8_t*               code,
    size_t                       code_size,
    BrequelJewelPickupLocations& out) noexcept;

// Returns true iff a UTF-16LE BaseItemTypes.Id string starts with "Metadata/Items/Jewels/".
bool is_jewel_base_item_id(const uint16_t* utf16_id) noexcept;

// Returns true iff node_ui -> graphNode (+0x298) -> PassiveSkills row (+0x08) has both
// non-null AtlasSubTree row pointer (+0xcc) and table pointer (+0xd4).
bool atlas_mastery_node_has_subtree(const void* node_ui) noexcept;

// Returns true iff node_ui belongs to an Ascendancy socket (row->AscendancyKey != 0 or
// graphNode->group->IsAscendancy != 0). Safe against null/unreadable pointers.
bool jewel_radius_node_is_ascendancy(const void* node_ui) noexcept;

// Pass filter for DrawJewelRadius: passIdx != 1 (over-node overlays) always draws; passIdx == 1
// draws main-tree sockets before RenderAscendancyPanels and Ascendancy sockets right after it.
bool should_draw_jewel_radius_for_pass(
    uint32_t pass_idx,
    bool     is_ascendancy,
    bool     in_ascendancy_pass) noexcept;

// Emits the 54-byte x64 replacement for Bug 1:
//   mov rcx, r14 ; movabs rax, helper_addr ; call rax ; mov r9, rax ; nop[36]
void build_bug1_patch_bytes(uint64_t helper_addr, uint8_t out_bytes[kBug1PatchSize]) noexcept;

// Resolves a cluster jewel socket's PassiveTreeExpansionJewelSlots row (`slot_row`) to its
// mainGraph node->index via mainGraph->nodeMap.find. Returns UINT64_MAX on miss or null pointer
// so the caller's `cmp r9, [visitedMain + 0x18]; jae skip` safely skips the slot.
uint64_t resolve_cluster_slot_node_index_with(
    const void*   tree,
    NodeMapFindFn find_fn,
    const void*   slot_row);

// Scans the loaded game module's .text section and installs both FindConnectedNodes fixes.
// Idempotent; fails closed without modifying game code on unsupported builds.
bool install(uint64_t image_base, HookEngine& hooks) noexcept;

// Restores patched code bytes and removes the FindConnectedNodes entry hook.
void uninstall(HookEngine* hooks) noexcept;

bool is_installed() noexcept;

} // namespace passive_tree_patch
} // namespace nativemods
