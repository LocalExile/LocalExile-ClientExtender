# Passive Trees, Atlas & Node Systems Modding Guide

This guide documents every passive-tree, Atlas, and generated/league node system supported by **LECE (LocalExile Client Extender)** on Path of Exile **3.29.3d**: exact `.datc64` tables, required fields and foreign-key references, client vs. server responsibilities, what works out-of-the-box vs. what relies on LECE native-shim hooks, and known engine ceilings.

> The supported client installs native patches at startup, including Atlas allocation sync, even without mods. No custom data or widgets ship by default. Custom graph gameplay requires matching server data and rules. Widgets alone require no new server opcode.

---

## Summary Matrix

| Node System | Primary Tables (`Dat64SchemaRegistry`) | Graph / Binary Asset | Native-Shim Hooks (`3.29.3d`) | Out-of-the-Box vs. Hooked |
|---|---|---|---|---|
| **1. Character Passive Tree** | `PassiveSkills`, `PassiveSkillMasteryGroups`, `PassiveSkillMasteryEffects`, `PassiveSkillOverrides`, `PassiveSkillTattoos`, `AlternatePassiveSkills`, `PassiveJewelSlots`, `PassiveTreeExpansionSkills` | `Metadata/PassiveSkillGraph.psg`, `Data/PassiveJewelDistanceList.pjd` | `passive_tree_patch` (`FindConnectedNodes` Bug 1 + Bug 2) | Standard nodes/notables/keystones/masteries/jewels work out-of-the-box; >6 large cluster sockets & non-contiguous `PassiveSkills` row indices require `passive_tree_patch`; jewel radius requires `.pjd` rebuild (`PassiveJewelDistanceBuilder`). |
| **2. Ascendancy & Bloodline Trees** | `PassiveSkills` (`AscendancyKey`, `IsAscendancyStartingNode`, `DescendancyKey`), `PassiveSkillMasteryGroups`, `PassiveJewelSlots` | `Metadata/PassiveSkillGraph.psg`, `Data/PassiveJewelDistanceList.pjd` | `passive_tree_patch` (Ascendancy mastery popup + Ascendancy jewel radius pass) | Ascendancy & Bloodline nodes render out-of-the-box; Ascendancy mastery popup positioning and main-tree jewel radius rendering use `passive_tree_patch` + `.pjd` world-position projection. |
| **3. Atlas Passive Tree** | `PassiveSkills` (`SkillType=1`, `AtlasGroup`), `PassiveJewelSlots`, `PassiveTreeExpansionSkills` | `Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg` | `passive_tree_patch` (`AtlasPassiveTreeMasteryClick` null-guard, `GetMainPassiveTreeState`/`IsAllocated` redirect) + `atlas_cluster_jewels` (29 inline hooks + inline mastery-skip patch, `3.29.3d` only) | Normal/notable/keystone/gateway nodes work out-of-the-box; Atlas jewel sockets and Atlas Cluster Jewels require `passive_tree_patch` + `atlas_cluster_jewels`. |
| **4. Genesis / Brequel Tree** | `PassiveSkills` (`SkillType=2`), `PassiveJewelSlots` | `Metadata/LeagueSkillGraphs/ChayulaTreePassiveSkillGraph.psg` | `passive_tree_patch` (lazy `SetClientData`, Wombgift virtual cursor bypass, `IsAllocated`/`GetMainPassiveTreeState` redirect) | Standard Genesis nodes & `Forsaken Technique`-style choice hubs work out-of-the-box; Genesis jewel sockets require `passive_tree_patch`. |
| **5. Atlas of Worlds** | `AtlasNode`, `MapPins`, `MapConnections`, `MapDeviceRecipes` | `Data/AtlasNode.datc64`, `Data/MapPins.datc64`, `Data/MapConnections.datc64` | `atlas_widgets_patch` (6 hooks, dynamic zero-default registry) | Map nodes, links, and completion tracking work via DAT + server; custom central Atlas beacons & counter plaques use `IGameServices.AtlasWidgets` (`IAtlasWidgetService`). |
| **6. Generated & League Node Systems** | `IncursionRooms`, `DelveFeatures`, `DelveRooms`, `LabyrinthSection`, `LabyrinthSectionLayout`, `SanctumRoomTypes`, `SanctumRooms`, `DeepwaterRooms`, `VillageShippingPorts` (+ `VillageBaseStats` read-only), `PantheonPanelLayout`, `MemoryLineType` | Respective `Data/*.datc64` tables | None (data-driven) | All listed tables are appendable in `DatPatchMerger` (offline node tables); gameplay generation/rewards remain server-authoritative in LocalExile. |

---

## 1. Character Passive Tree

### Tables & Assets
- **Appendable tables:** `PassiveSkills`, `PassiveSkillMasteryGroups`, `PassiveSkillMasteryEffects`, `PassiveSkillOverrides`, `PassiveSkillTattoos`, `AlternatePassiveSkills`, `PassiveJewelSlots`, `PassiveTreeExpansionSkills`.
- **Graph & distance files:** `Metadata/PassiveSkillGraph.psg` (groups, orbits, nodes, edges), `Data/PassiveJewelDistanceList.pjd` (precomputed socket-to-node distances for jewel radius highlights and server/client radius queries).

### Node Types & Required Fields
- **Normal / Notable / Keystone (`PassiveSkills`):**
  - `Id` (unique string key), `PassiveSkillGraphId` (unique `u16` matching the `.psg` node ID; shared 16-bit pool across all trees), `Name`, `Icon_DDSFile`, `Stats` (`rid[]` into `Stats`), `Stat1Value`..`Stat5Value`, `IsKeystone`, `IsNotable`, `SkillPointsGranted`.
  - **Edges & Orbits (`.psg`):** Nodes live in a `Group` (`x, y`) at an `orbit` index and `orbitIndex`. Standard edges are undirected in gameplay, but see the Ascendancy edge-direction rule below.
- **Mastery (`PassiveSkills` + `PassiveSkillMasteryGroups` + `PassiveSkillMasteryEffects`):**
  - Set `IsJustIcon = true` and `MasteryGroup` -> row in `PassiveSkillMasteryGroups` (columns `MasteryEffects`, `InactiveIcon` and `ActiveIcon`).
  - Note: Mastery nodes are excluded from jewel radius targets.
- **Class Start Nodes:**
  - `Characters` foreign key (`Characters[]`) marks a node as a class root (`IsRoot` / class starting position in `.psg`).
- **Jewel Sockets (`PassiveSkills` + `PassiveJewelSlots`):**
  - Set `IsJewelSocket = true` on the `PassiveSkills` row and append a matching `PassiveJewelSlots` row (`Slot` -> `PassiveSkills` row, `ClusterJewelSize` = null for standard sockets).
  - **`.pjd` Rebuilding (`PassiveJewelDistanceBuilder`):** The client reads `Data/PassiveJewelDistanceList.pjd` to determine which nodes fall inside Small / Medium / Large / Very Large jewel radii (up to `DefaultReach = 2880.0` world units). Use `LocalExile.Client.AssetPipeline.Dat64.PassiveJewelDistanceBuilder.Rebuild(...)` after modifying `.psg` or `PassiveJewelSlots` to regenerate `.pjd`.
    - `PassiveJewelDistanceBuilder.CollectExcludedTargetNodes(...)` automatically excludes `IsJustIcon`, `IsAnointmentOnly`, `IsProxyPassive`, Ascendancy nodes (`AscendancyKey != NullForeignRow`), and cluster expansion nodes (`IsExpansion && DescendancyKey == NullForeignRow`), matching stock client semantics.
- **Large / Medium / Small Cluster Jewel Sockets (`PassiveJewelSlots` + `PassiveTreeExpansionSkills`):**
  - Set `IsExpansion = true` and link `PassiveJewelSlots.ClusterJewelSize` (`Large` / `Medium` / `Small`), `StartIndices`, `ProxySlot` (`IsProxyPassive = true` proxy node), and `ReplacesSlot` for sub-sockets.

### Native-Shim Fixes (`passive_tree_patch`)

The two `FindConnectedNodes` changes install together with the entry hook. The shim skips this patch when it cannot suspend threads safely (including the Wine/Proton freeze bypass) or detects a call already in progress.
On stock `3.29.3d`, `PassiveSkillTree::FindConnectedNodes` has two engine bugs that break custom cluster sockets:
1. **Bug 1 (non-contiguous row index):** Stock code computes `node->index` from raw `PassiveSkills.dat` row arithmetic instead of looking up `slot_row` in `mainGraph->nodeMap`. `passive_tree_patch` replaces the 54-byte sequence with a safe `mainGraph->nodeMap.find` lookup (`resolve_cluster_slot_node_index_with`).
2. **Bug 2 (6-socket bitset ceiling):** Stock `visitedCluster` allocates `6 * 39 = 234` (`0xea`) bits, truncating expansion graphs beyond 6 large cluster sockets. `passive_tree_patch` expands this to `16 * 39 = 624` (`0x270`) bits (safely below the engine's `0x3e8` cluster flag offset).

### Client vs. Server & Known Limits
- **Server:** LocalExile Gateway owns allocation validation, point pools, jewel item slotting, and stat recomputation; both client `.merged-cache/` and server `client.db` must agree on `PassiveSkills` rows, `.psg`, and `.pjd`.
- **Limit:** All trees share one `u16` `PassiveSkillGraphId` namespace (stock already reaches `65528`; keep custom IDs in unused gaps and never collide with stock IDs).

---

## 2. Ascendancy & Bloodline Trees

### Tables & Assets
- **Tables:** `PassiveSkills` (`AscendancyKey` -> `Ascendancy` row, `IsAscendancyStartingNode`, `DescendancyKey`), `PassiveSkillMasteryGroups`, `PassiveJewelSlots`.
- **Graph & distance files:** Stored inside `Metadata/PassiveSkillGraph.psg` (groups flagged `isAscendancy` via `AscendancyKey`), plus `Data/PassiveJewelDistanceList.pjd` for Ascendancy jewel sockets.

### Node Types, Edge Rule & Jewel Projection
- **Ascendancy Nodes:** Set `AscendancyKey` to the target `Ascendancy` row. The root node of each Ascendancy has `IsAscendancyStartingNode = true`.
- **Bloodline Nodes:** Set `DescendancyKey` alongside the corresponding bloodline/ascendancy group (`PassiveJewelDistanceBuilder.CollectExcludedTargetNodes` preserves nodes with `DescendancyKey != NullForeignRow`).
- **Edge-Direction Rule:** In `.psg` groups, edges connecting an Ascendancy start node to its branches must preserve consistent parent-to-child adjacency from the Ascendancy root; do not create cross-Ascendancy edges or edges directly linking an Ascendancy node to a non-Ascendancy main-tree node (the client renders Ascendancy panels in their own offset panel space).
- **Ascendancy Masteries:**
  - Stock `MasteryPopup::OpenMasteryPopup` positions the mastery selection wheel using main-tree coordinates, misplacing popups opened from inside an Ascendancy panel.
  - **Hook (`passive_tree_patch`):** Hooks `MasteryPopup::OpenMasteryPopup` and repositions the popup using `UIElement::GetAbsolutePosition` whenever the clicked node belongs to an Ascendancy group (`kGroupIsAscendancyOffset` / `kPassiveRowAscendancyKey`).
- **Ascendancy Jewel Sockets & Main-Tree Radius:**
  - Stock `PassiveSkillTreeUI::DrawJewelRadii` skips Ascendancy jewel sockets during the main-tree pass (or draws them in the wrong coordinate space).
  - **Hook (`passive_tree_patch`):** Hooks `RenderAscendancyPanels`, `DrawJewelRadii`, and `DrawJewelRadius` so Ascendancy jewel sockets render their radius rings in the proper pass.
  - **`.pjd` World-Position Formula (`PassiveJewelDistanceBuilder.ComputeAscendancySocketMainTreePosition`):** When rebuilding `.pjd`, Ascendancy sockets are projected into main-tree world coordinates using the exact client panel layout formula:
    ```
    panelWidth = isOriginClassStart ? 1530.0 : 1300.0   // Scion (origin) = 1530, others = 1300
    dir        = isOriginClassStart ? (0, +1) : normalize(-classStartPos)
    panelPos   = classStartPos + dir * (panelWidth * 0.5 + 270.0)
    worldPos   = panelPos + (socketPsgPos - ascendancyStartPsgPos)
    ```
    Call `PassiveJewelDistanceBuilder.ComputeAscendancySocketWorldPositions(...)` and pass the resulting dictionary as `socketWorldPositionOverrides` to `PassiveJewelDistanceBuilder.Rebuild(...)` so radius-based jewels work seamlessly on Ascendancy trees.

### Known Limits
- Registering a *brand-new* selectable Ascendancy class (beyond adding nodes/masteries/sockets to existing Ascendancies) still requires coordinated server class-catalog, protocol, and native selection UI support (see [PassiveGraphAPI RFC](../architecture/passive-graph-api-rfc.md)).

---

## 3. Atlas Passive Tree

### Tables & Assets
- **Tables:** `PassiveSkills` (`SkillType = 1`, optional `AtlasGroup` reference), `PassiveJewelSlots`, `PassiveTreeExpansionSkills`.
- **Graph file:** `Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg`.

### Node Types & Required Fields
- **Normal / Notable / Keystone:** Standard `PassiveSkills` rows with `SkillType = 1` and unique `PassiveSkillGraphId` in `Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg`.
- **Atlas ascendancy nodes:** Rows with `AscendancyKey` pointing at a mod `Ascendancy` row form an ascendancy wheel in the Atlas tree. This is the only `PassiveSkills` patch that reaches the runtime cache; see [Atlas ascendancy nodes](content-and-assets.md#atlas-ascendancy-nodes-passiveskills) for the rules (`DAT038`).
- **Gateways & Stat Descriptions:**
  - Gateway nodes link distant sectors of the Atlas tree via `PassiveSkills` + `Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg` edges; stat descriptions resolve through `StatDescriptions` (`atlas_stat_descriptions.txt`) and `Stats`.
- **Atlas Mastery / `IsJustIcon = 1` Nodes (Defensive Null-Guard):**
  - On stock `3.29.3d`, clicking an `IsJustIcon = 1` node on the Atlas tree whose `AtlasGroup` foreign key is null passes a null table pointer (`+0xd4`) into `dat_ensure_loaded` and crashes.
  - **Hook (`passive_tree_patch`):** Patches `AtlasPassiveTreeMasteryClick` with a fail-closed null guard on `row->AtlasGroup_table_ptr`.
- **Atlas Jewel Sockets:**
  - Stock `PassiveTreeState::IsAllocated` and `GetMainPassiveTreeState` assume jewel sockets live on the character passive tree.
  - **Hook (`passive_tree_patch`):** Redirects `GetMainPassiveTreeState` and `PassiveTreeState::IsAllocated` (`0x141efc8d0`, single unified hook shared with `atlas_cluster_jewels`) to the active Atlas tree state when querying Atlas jewel socket nodes.
- **Atlas Cluster Jewel Sockets (`atlas_cluster_jewels`, `3.29.3d` only):**
  - `atlas_cluster_jewels` installs 29 fail-closed inline hooks on `NM_BUILD_3_29_3D_328228` (coordinating with `passive_tree_patch`'s single `IsAllocated` hook) plus a 2-byte inline body patch inside `ClusterGraph_Build` (`kRvaClusterGraphBuildSmallMasterySkip`: `74 38` -> `90 90` via `HookEngine::InlineBody`, which applies to both main-tree and Atlas small cluster jewels while armed and restores cleanly on uninstall):
    - Enforces adjacency & point-budget allocation checks (`atlas_can_allocate_cluster_node`).
    - Enforces connectivity-preserving refund validation (`atlas_can_refund_cluster_node`) and blocks refunding a socket while child cluster nodes remain allocated (`atlas_should_block_socket_refund`).
    - Scopes cluster graph filtering strictly to the active Atlas tree view (`atlas_cluster_filter_matches_view`).
    - Blocks cross-tree jewel placement (`CanPlaceItem` fail-closed when socket/cluster classification fails) and guards `DrawEdge` against missing node UIs.
  - **Generic Registration C ABI (`nm_atlas_cluster_*`):** Exported directly from `LocalExile.ClientHost.dll` (no `nm_abi_table_t` layout change) and exposed on `INativeBridge` / `NativeShimBridge` / `SimulatedNativeBridge` (`SupportsAtlasClusterRegistration`, `RegisterAtlasClusterAlsoGrant`, `ClearAtlasClusterAlsoGrants`, `RegisterAtlasClusterEmptyNodeRewrite`, `ClearAtlasClusterEmptyNodeRewrites`, `SetAtlasClusterMarkerStatId`, `GetAtlasClusterMarkerStatId`, all returning `NmStatus` except the property/getter). `SupportsAtlasClusterRegistration` returns `false` on non-`3.29.3d` builds. Rule tables start empty and the Atlas marker stat ID defaults to `0` (disabled; mods must opt in with a non-zero custom 1-based `Stats.dat` ID so stock stats are never misclassified). Also-grant registration rejects `reused_stat_id == target_stat_id` and forwards raw `val` to `StatContainer_Add(out_stats, target, val)` with no extra scaling, matching stock `3.29.3d` `sub_141F18A00` (and aligned with `LocalExile#2579`).
  - **Managed SDK Surface (`IClientContext.AtlasExtensions` / `IGameServices.AtlasExtensions`):**
    Mods should register Atlas cluster rules through `context.AtlasExtensions` (`IAtlasExtensionService`)
    instead of `unsafe` `NativeLibrary.TryLoad` P/Invoke. Each call returns an `IAtlasExtensionHandle`
    (`IDisposable`) tracked per mod; disposing a handle or unloading a mod removes only that mod's entries
    and deterministically replays all remaining active mods' registrations. For `SetMarkerStatId`, disposing
    a handle restores the previous active marker stat ID when another registration remains, while clearing
    the very last marker stat handle is session-sticky in native until process restart (the C ABI exposes no
    clear-marker export).

```csharp
using LocalExile.Client.Sdk;

IAtlasExtensionService atlas = context.AtlasExtensions;
if (atlas.IsSupported)
{
    atlas.SetMarkerStatId(customMarkerStatId);
    atlas.RegisterAlsoGrant(reusedStatId, targetStatId);
    atlas.RegisterEmptyNodeRewrite("my_mod_empty_", "my_mod_target_node");
}
```

### Atlas Ascendancy Wheels (`IGameServices.AtlasAscendancy`)

**Unreleased.** Build against the matching development SDK, host and shim. Released SDK 1.9.0 (and earlier) lacks this API. For distribution, set the manifest `sdkVersionRange` lower bound to the first release containing all three components once available.

The service draws a mod's own ascendancy wheel on the Atlas passive tree with the game's controls: nodes, frames, tooltips and connections come from the merged client data, so the mod draws nothing itself.

- **Data first:** the ascendancy is an appended `Ascendancy` row, its nodes are `PassiveSkills` rows plus groups in `AtlasSkillGraph.psg`, and its frames are an optional `PassiveSkillTreeUIArtAscendancy` row with the same `Id`. See [Atlas ascendancy nodes](content-and-assets.md#atlas-ascendancy-nodes-passiveskills).
- **The server decides:** the host holds no allocation rules. `Show` takes the sets of allocated, allocatable and refundable node graph ids (include the start node to draw it allocated), and `NodeClicked` only reports what the player clicked. Send the click to the server half and call `Show` again with its answer. Clicks on the wheel never reach the stock Atlas tree.
- **Position:** `CentreX` / `CentreY` are Atlas tree units; the default is 1500 units below the origin. `ShowButton` puts the game's ascendancy button on the wheel's edge facing the origin; it opens and closes the wheel. Without it, or when `SupportsNativeUi` is `false`, open the wheel through `Visible`. One wheel is shown at a time across all mods.
- **Choice window:** `ShowChooser` opens the game's ascendancy window with 1 to 3 ascendancies. On 3.29.3d the ids must be exactly the Atlas ascendancy rows of the client data. Check `SupportsNativeChooser` first and keep another way to choose, such as a chat command.
- **Life cycle:** events arrive on the game thread. Wheels are detached when the tree view closes or the session ends, and are removed when the mod unloads; the state is cleared at the end of a session, so call `Show` again after joining. A reconnect within 1.5 seconds, such as a quick character change, is treated as an area change: the wheel keeps its old state and stays open, and a choice window request that was waiting stays active. An open choice window ends with `Cancelled`, as if the player had closed it, so do not read that as a refusal after an area change. Ask the server half for the state on every `AreaEntered`, and call `Hide` or ignore clicks until it answers.
- **Availability:** 3.29.3d only. Elsewhere, or when a byte check fails or the shim is older than the host, `IsAvailable` is `false` and `Reason` says why; the calls stay safe and do nothing.

```csharp
using LocalExile.Client.Sdk;

IAtlasAscendancyService atlas = services.AtlasAscendancy;
if (!atlas.IsAvailable)
{
    return; // atlas.Reason; AvailabilityChanged fires when this changes
}

IAtlasAscendancyWheel wheel = atlas.Register(new AtlasAscendancyDefinition("MyMod_Navigator") { ShowButton = true });
wheel.NodeClicked += click => SendToServer(click.Node.RowId, click.WasAllocated, click.Mode);

// With each state the server half sends:
wheel.Show(new AtlasAscendancyWheelState(allocated, allocatable, refundable) { PointsLeft = 2 });
```

### Client vs. Server & Known Limits
- **Server:** Atlas point pools, presets, and map-generation hooks (`MapAreaStats` / `MapOpening`) are server-authoritative in LocalExile.
- **Build Gate:** All `passive_tree_patch` and `atlas_cluster_jewels` hooks are strictly gated on `NM_BUILD_3_29_3D_328228` and fail closed (no code modified) on any other build or signature mismatch.

---

## 4. Genesis / Brequel Tree

### Tables & Assets
- **Tables:** `PassiveSkills` (`SkillType = 2`), `PassiveJewelSlots`.
- **Graph file:** `Metadata/LeagueSkillGraphs/ChayulaTreePassiveSkillGraph.psg`.

### Node Types & Hooks
- **Standard Genesis Nodes & Choice Hubs (`Forsaken Technique`-style):**
  - Authored in `PassiveSkills` (`SkillType = 2`) and `Metadata/LeagueSkillGraphs/ChayulaTreePassiveSkillGraph.psg`. Choice hubs use mutually exclusive child branches wired in `.psg` and enforced by server allocation rules; they render out-of-the-box.
- **Genesis Jewel Sockets (`passive_tree_patch`):**
  - Stock `3.29.3d` omits `SetClientData` initialization for Genesis jewel socket UI controls and routes cursor clicks through the Wombgift virtual cursor path, preventing normal jewel slotting.
  - **Hooks (`passive_tree_patch`):**
    - Lazy `SetClientData` initialization on Genesis jewel socket controls.
    - Wombgift virtual cursor bypass when holding a jewel over a Genesis jewel socket.
    - Unified `GetMainPassiveTreeState` / `PassiveTreeState::IsAllocated` redirect for Genesis tree socket queries.

---

## 5. Atlas of Worlds & Central Atlas Widgets API

### Tables & Map Nodes
- **Appendable tables:** `AtlasNode`, `MapPins`, `MapConnections`, `MapDeviceRecipes`.
- **Normal / Unique / Special Map Nodes (`AtlasNode`):**
  - `Area1` -> `WorldAreas`, `UniqueArt`, unnamed coordinate floats, `Tier`, `Connections` (links between map nodes), `IsUniqueMap`, `Node_DDSFile`, `FlavourText`.
  - Links are defined symmetrically in `Connections` (and `MapConnections` for campaign/world map pin connections).
  - Completion and bonus-objective tracking remain server-authoritative (stored per account/league in LocalExile and synced via stock Atlas state packets).

### Central Atlas Beacons & Counter Plaques API (`IGameServices.AtlasWidgets`)

**Added in SDK 1.9.0.** Released SDK 1.8.1 and earlier lack this API. Set `sdkVersionRange` to `>=1.9.0 <2.0.0` if your mod requires Atlas widgets.

LECE exposes a generalized, mod-facing API for rendering custom **Central Atlas Beacons** (interactive boss-tracker buttons with progress counter and active glow state) and **Counter Plaques** (centered text plaques with hover-only tooltips) alongside the stock primordial boss trackers (Maven / Searing Exarch / Eater of Worlds) on the Atlas of Worlds screen.

- **Zero hardcoded widgets:** No beacons or counter plaques are registered by default. After reconciliation, idle screen updates check an atomic generation without copying the registry. Active counters still update hover state every frame.
- **Thread-safe & automatic cleanup:** Widgets are registered through `IGameServices.AtlasWidgets` (`IAtlasWidgetService`). `ClientModLoader` tracks live registrations until release and unregisters any remaining widgets on mod unload or host shutdown.
- **Native rendering details (`atlas_widgets_patch`):**
  - On native Windows, hook install/removal suspends threads to validate active call drains; under Wine/Proton's thread-freeze bypass, byte-verified active-count-checked patching is used cleanly.
  - 7 fail-closed `3.29.3d` hooks (`AtlasScreen::ctor`, `AtlasScreen::Update`, `PrimordialBossTracker::Refresh`, `PrimordialBossTracker::UpdateProgress`, `GetPrimordialTooltip`, `PrimordialBossTracker::OnClick`, `PrimordialBossTracker::OnConfigChanged`).
  - Strings are written into PoE-heap `GameWString` buffers via `fn_wstring_assign` (no cross-allocator frees).
  - Counter plaques check `UIManager::hovered` so tooltips only display while actually hovered.
  - Up to `128` simultaneous custom widgets across all loaded mods; offsets must be finite and within `[-10000, 10000]`.

#### C# SDK Usage Example

```csharp
using LocalExile.Client.Sdk;

namespace Examples.Atlas;

public sealed class MyAtlasMod : IClientMod
{
    private IAtlasWidgetHandle? _beacon;
    private IAtlasWidgetHandle? _counter;
    private const int Witnessed = 0;
    private bool _active;

    public void Load(IClientContext context)
    {
        if (!context.Game.AtlasWidgets.IsAvailable)
        {
            return;
        }

        _beacon = context.Game.AtlasWidgets.RegisterBeacon(new AtlasBeaconOptions(
            Title: "Shaper Witness",
            Tooltip: "Click to toggle Shaper witnessing your maps.",
            ActiveTooltip: "Active: Shaper is witnessing Tier 14+ maps.",
            Progress: Witnessed,
            MaxProgress: 10,
            IsActive: _active,
            OffsetX: -120f,
            OffsetY: 16f,
            OnClick: ToggleBeacon));

        _counter = context.Game.AtlasWidgets.RegisterCounter(new AtlasCounterOptions(
            Text: "0/10",
            Tooltip: "Shaper Invitation progress",
            OffsetX: 0f,
            OffsetY: 88f));
    }

    private void ToggleBeacon()
    {
        _active = !_active;
        _beacon?.UpdateBeacon(new AtlasBeaconOptions(
            Title: "Shaper Witness",
            Tooltip: "Click to toggle Shaper witnessing your maps.",
            ActiveTooltip: "Active: Shaper is witnessing Tier 14+ maps.",
            Progress: Witnessed,
            MaxProgress: 10,
            IsActive: _active,
            OffsetX: -120f,
            OffsetY: 16f,
            OnClick: ToggleBeacon));
    }

    public void Unload()
    {
        _beacon?.Dispose();
        _counter?.Dispose();
    }
}
```

#### C ABI Exports (`nativemods_abi.h`)
For native / low-level callers, `LocalExile.ClientHost.dll` exports:
- `nm_atlas_widget_register(const nm_atlas_widget_desc_t* desc, uint32_t* out_widget_id)`
- `nm_atlas_widget_update(uint32_t widget_id, const nm_atlas_widget_desc_t* desc)`
- `nm_atlas_widget_unregister(uint32_t widget_id)`
- `nm_atlas_widget_clear_all(void)`
- `nm_atlas_widget_set_click_callback(nm_atlas_widget_click_fn cb, void* user_data)` handles beacon clicks only. Counter plaques support hover tooltips.
- `nm_atlas_widgets_is_ready(void)`

---

## 6. Generated & League Node Systems

All tables below are defined in `data/schemas/poe-3.29-dat-schema.json`, marked appendable in `Dat64SchemaRegistry.AppendableRegistryTables` (offline node-system tables in `DatPatchMerger.NodeTableNames`), and require no native-shim hooks — the client reads them directly from `.datc64` overlays while LocalExile generates the runtime encounter/instance state.

| System | Appendable Table(s) | Read-Only Companion | Key Fields & References | Client vs. Server Notes |
|---|---|---|---|---|
| **Incursion Temple Rooms** | `IncursionRooms` | — | `Id`, `Name`, `Tier`, `MinLevel`, `RoomUpgrade_IncursionRoomsKey`, `RoomUpgradeFrom_IncursionRoomsKey`, `Mods`, `PresentARMFile`, `PastARMFile`, `HASH16`, `UIIcon`, `FlavourText`, `Description` | Client renders temple room grid, upgrade arrows, and tooltips from `IncursionRooms.datc64`; server rolls incursion rooms and applies `Mods` to the temple area. |
| **Delve Cavities & Rooms** | `DelveFeatures`, `DelveRooms` | — | `DelveFeatures`: `Id`, `Name`, `SpawnWeight`, `WorldAreasKey`, `Image`, `AchievementItemsKeys`, `MinDepth`, `Description`; `DelveRooms`: `DelveBiomesKey`, `DelveFeaturesKey`, `ARMFile` | Client renders subterranean chart icons/labels from `DelveFeatures`; server generates the infinite grid and picks `ARMFile` from `DelveRooms`. |
| **Labyrinth Layout** | `LabyrinthSection`, `LabyrinthSectionLayout` | — | `LabyrinthSection`: `Id`, `ExclusionGroup`; `LabyrinthSectionLayout`: `LabyrinthSectionKey`, `LabyrinthSectionLayoutKeys`, `LabyrinthSecretsKey0`/`1`, `LabyrinthAreasKey`, `LabyrinthNodeOverridesKeys`, `Float0`, `Float1` | Client renders the Izaro/plaque map chart from `LabyrinthSectionLayout`; server generates daily layouts and room transitions. |
| **Blight Topologies & Towers** | *(stock `.datc64` / `.arm` topology assets via file overlay)* | — | Blight lane topologies and tower foundations are driven by `BlightTowers` / `BlightEncounterTypes` / `BlightEncounterWaves` / `BlightTopologies` / `BlightTopologyNodes` / area `.arm` graphs and server lane generation | Override lane/tower visuals via `IFileOverlayService`; tower placement and wave spawning are server-authoritative. |
| **Sanctum Encounters & Rewards** | `SanctumRoomTypes`, `SanctumRooms` | — | `SanctumRoomTypes`: `Id`, `QuestFlagEnter`, `QuestFlagComplete`, `Icon`, `Description`, `Rooms`; `SanctumRooms`: `Id`, `ArmFile`, `RoomType`, `Script`, `Floor`, `Area` | Client renders the Forbidden Sanctum floor map icons and room tooltips; server rolls floor graphs, afflictions, boons, and rewards. |
| **Deepwater Voyage Rooms** | `DeepwaterRooms` | — | `Id`, `ArmFiles`, `Name`, `Biome`, `Stats`, `StatValues`, `Special`, `AchievementItems` | Client displays voyage room nodes/icons; server runs encounter generation and room transitions. |
| **Settlers Shipping Ports** | `VillageShippingPorts` | `VillageBaseStats` | `VillageShippingPorts`: `Id`, `Name`, `FlagArt`, `MapLineArt`, `ReturnMessage`, `PositionX`, `PositionY`, `DistanceFromPort`, `RiskMultiplier` | Client renders the Kingsmarch shipping map pins and port metadata; server computes shipment timers, quotas, and rewards. `VillageBaseStats` is read-only (`ReferenceOnlyTables`). |
| **Pantheon Panel Layout** | `PantheonPanelLayout` | — | `Id`, `X`, `Y`, `IsMajorGod`, `CoverImage`, `GodName1`..`GodName4`, `SelectionImage`, `Effect1_StatsKeys`..`Effect4_StatsKeys`, `Effect1_Values`..`Effect4_Values`, `QuestFlag`, `IsDisabled` | Client positions god portraits and soul upgrade slots on the Pantheon panel; server tracks captured souls and applies active god stats. |
| **Memory Lines** | `MemoryLineType` | — | `Id`, `MemoryLine`, `HASH16`, `Stats`, `StatValues`, `Suffix`, `FinalAtlasNode`, `Tier`, `CurrencyItem` | Client renders Atlas memory chain overlays and tooltips; server generates memory chains across Atlas nodes. |

### `BaseItemTypes.HASH32` Validation Note
When patching `BaseItemTypes` alongside custom jewels, maps, or league items, `DatPatchMerger` enforces that any explicit `HASH32` value matches the Murmur2 hash of `Id` (matching the game client's item lookup table). Omit `HASH32` to let `DatPatchMerger` compute it automatically, or supply the exact Murmur hash.
