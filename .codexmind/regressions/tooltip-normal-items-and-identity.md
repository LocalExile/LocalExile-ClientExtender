# Stock Item Tooltip Augmentation: Normal-Rarity Skip, Missing Inventory Identity & Forced Rebuild

## Reported Symptoms
1. `ITooltipService.RegisterItemTooltipAugmenter` never fired for Normal (white) maps (e.g., `Metadata/Items/Maps/MapKeyTier16`, `ItemClassId = 98`) or other Normal items whose tooltip had no displayed mod sections — even after attaching an enchantment whose stat was `dummy_stat_display_nothing`. Rare maps worked.
2. Even when the augmenter did fire, `ItemTooltipContext.Item` always had `InventoryId = 0`, `ItemId = 0`, and `GridX = 0, GridY = 0` — and right after currency application while the cursor still held currency, hover queries did not name the underlying map.
3. No SDK API existed to force a rebuild of a currently displayed hovered item tooltip when asynchronous server data (for example a `HostRuleset` channel packet) arrived after the tooltip had already been built.

## Verified 3.29.3d Root Causes (`PathOfExileSteam.exe`)
1. **Why Normal/white maps were skipped:**
   - `ItemPopup::Rebuild` (`ui.item_popup_rebuild`, `0x1416bda90`) unconditionally creates `body_container` (`[popup + 0x3e8]`), but at `0x1416be1ad..0x1416be21a` it **conditionally** calls `ItemPopup::BuildSections` (`ui.item_popup_build_sections`, `0x1416c5740`, single xref in binary) **only when `desc + 0x118` (`!vector::empty()`) is non-empty**.
   - Normal maps/items with no displayed mod sections leave `desc + 0x118` empty, bypassing `ui.item_popup_build_sections` completely.
   - Additionally, at `0x1416c4646..0x1416c46a8`, `ItemPopup::Rebuild` sets `body_container` padding via `[body+0x220]->vtable[0x58]` (`Layout::SetPadding` `0x1419075a0`) to `{0,0,0,0}` when `body` has 0 children (vs. `{10.0f, 10.0f, 10.0f, 10.0f}` when non-empty).
2. **Why `InventoryId` and `ItemId` were always `0`:**
   - `hook_item_popup_build_sections_post` only invoked `Phase1Services::populate_item_snapshot_unguarded`, which populates entity component data only and never resolves inventory identity or `item_view` (and left `grid_x/y = 0` instead of `-1`).
   - `BaseItemHover` stores `InstanceClient*` at `+0x2b8` (`ui.item_hover.instance_client`), `Inventory*` directly at `+0x2e0` (`ui.item_hover.inventory`, copied from `InventoryItemView + 0x670` in `0x141707102`; note `+0x2dc` is `Inventory+0x144` slot/category type, NOT `inventory_id`), and `ClientEntity*` at `+0x370`.
   - `InstanceClient` owns 3 `InventoryManager`s (`+0xC890` personal, `+0xCA10` guild, `+0xCB90` trade), each with a sorted vector of 24-byte `InventoryEntry` records at `+0x168..+0x170` (`+0x00 uint32_t inv_id`, `+0x08 Inventory*`, `+0x10 ctrl`).
3. **Forced hover tooltip rebuild:**
   - `BaseItemHover::vtable[32]` (`0x1416b91b0`) checks `*(uint8_t*)(popup + 0x384) != 0` (`ui.item_hover.is_dirty`); when dirty and visible, it clears `is_dirty`, calls `BaseItemHover::RebuildTooltip` (`0x1416b85b0`), and calls `ItemPopup::Rebuild` (`vtable[114]`).
   - `BaseItemHover::Invalidate` (`0x1416b9160`) sets `+0x384 = 1` and, if `*(uint8_t*)(popup + 0x3c0) != 0` (`copy_text_valid`), destroys `std::wstring` at `+0x398` (`runtime.wstring_destroy` `0x140134500`) and clears `+0x3c0 = 0`.
   - Active popups (primary + comparison) are reachable without dangling pointers from `UIManager + 0x270` (`active_tooltip_owner`, whose `Control` tooltip entries live at `+0x1f8..+0x200`, 24B stride) and `UIManager + 0x230` (`hovered` ancestor chain's `InventoryItemView + 0x4f8` `ItemHoverContainer*`, tag `0x44DF`, primary popup at `+0x2b8`, children at `+0xc0..+0xc8`).

## Resolution Implemented
- **Address Library (`data/addresses/{3.29.3d,3.29.3c,3.29.3c-328126}.json`):** Added 13 verified offsets (`540` → `553` offsets, preserving `528` symbols and C ABI `0.9.0` `1800 B` / `224` slots).
- **Native Shim (`src/native-shim/`):**
  - Switched Phase 4 tooltip hook from `ui.item_popup_build_sections` (`0x16c5740`) to **`ui.item_popup_rebuild`** (`0x16bda90`, `NM_HOOK_PHASE_POST`, 15B non-RIP-relative prologue).
  - Implemented 3-pass `Phase4Services::resolve_item_inventory_identity_raw`: (1) fast path via `popup+0x2e0` `Inventory*` + `InstanceClient` `InventoryManager` vector lookup; (2) full 3-`InventoryManager` scan fallback; (3) `UIManager` `active_tooltip_owner`/`hovered` `InventoryItemView` enrichment & fallback. Works even during currency use-mode; ground/chat items stay `0/0/-1/-1`.
  - Updated `tooltip_add_item_section` to pass active `(frame_style, is_compact)` from `ItemDescription` (`+0x90`/`+0xf14`), suppress orphan top or duplicate `0x3621` separators, restore stock `{10,10,10,10}` padding when adding the first visible child to an empty `body_container`, and invoke `ui.layout_update` on both `body` and `popup`.
  - Exported **`nm_tooltip_invalidate_hovered(uint32_t* out_invalidated_count)`** (plain `.def` export, zero ABI break) walking `UIManager+0x270` and `UIManager+0x230` to mark all active `ItemPopup`s dirty and clear cached copy text.
- **Managed SDK & Host:**
  - Added binary-compatible default interface method `bool ITooltipService.InvalidateHoveredItemTooltip() => false;` (and `INativeBridge`, `TooltipService`, `TrackedTooltipService`, `SimulatedNativeBridge`, `NativeShimBridge` with automatic off-thread `EnqueueGameThread` marshaling).
  - Added `TooltipLine.Color` → packed `0xRRGGBBAA` fallback in `NativeShimBridge.OnNativeTooltipAugment` when `RgbaColor == 0`.
- **Verification:** `54/54` Linux C++20, `56/56` Win64/Wine C++20, `687/687` `.NET 10` (15 suites), `generate-address-table.py --check`, `generate-api-docs.py --check`.
