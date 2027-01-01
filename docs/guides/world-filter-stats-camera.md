# World Entities, Item Filter, Live Stats, Area Lifecycle & Camera

Query live entities in Path of Exile 3.29's `EntityManager`, read and reload the active client item filter, inspect live entity/player stats (including high-ID custom stats `>= 0x10000`), subscribe to rich area transitions, project world-to-screen coordinates, and apply collectible-ALC-safe camera zoom overrides.

[← Documentation Home](../README.md) · [World, Filter, Stats & Camera API Reference](../api/sdk-world-filter-stats-camera.md) · [Capabilities & Limits](capabilities-and-limits.md)

---

## 1. Live World Entities & Ground Loot (`IWorldService`)

`context.Game.World` reads live entities directly from PoE 3.29's `ClientWorld + 0xa18` `EntityManager` dual RB-trees (`+0x10` awake / `+0x20` asleep) across **14 wired components**: `Positioned`, `Render`, `WorldItem`, `Targetable`, `Life`, `ObjectMagicProperties`, `Chest`, `Stats`, `Player`, `NPC`, `Portal`, `AreaTransition`, `MinimapIcon`, and `Transitionable`.

```csharp
using LocalExile.Client.Sdk.Engine;

// 1. Local player snapshot
WorldEntitySnapshot? player = context.Game.World.GetLocalPlayer();

// 2. Filter-visible ground loot within 800 world units
IReadOnlyList<WorldEntitySnapshot> visibleLoot = context.Game.World.GetWorldItems(
    filterVisibleOnly: true,
    maxDistance: 800f);

// 3. Structured query for alive nearby monsters
IReadOnlyList<WorldEntitySnapshot> nearbyAliveMonsters = context.Game.World.GetEntities(
    new WorldEntityQuery(
        RequiredKind: WorldEntityKind.Monster | WorldEntityKind.Alive,
        MaxDistance: 600f,
        MaxResults: 32));

// 4. Lookup single entity or 3D position
WorldEntitySnapshot? boss = context.Game.World.GetEntity(entityId);
WorldPosition3D? pos = context.Game.World.GetEntityPosition(entityId);

// 5. Client-only visual object (raw mimalloc ClientEntity 0x248, EntityId >= 0x40000000, invisible to server)
uint markerId = context.Game.World.SpawnClientObject(
    "Metadata/MiscellaneousObjects/Mods/MyMod/Marker.ot", 120f, 240f, 0f);
// 1.2.0 extended spawn with explicit rotation (radians) and uniform scale:
uint scaledMarkerId = context.Game.World.SpawnClientObject(
    "Metadata/MiscellaneousObjects/Mods/MyMod/Altar.ot", 140f, 240f, 0f, rotationRadians: 1.57f, scale: 1.25f);
// 1.2.0 live native entity VFX playback (1.6.0 also supports .ao via world.effect_task_vtable, but not .epk; SpawnClientObject remains .ot-only):
context.Game.World.PlayEffect(markerId, "Metadata/Effects/Mods/MyMod/Pulse.ot");
context.Game.World.RemoveClientObject(markerId);
context.Game.World.RemoveClientObject(scaledMarkerId);
```

### 1.2 Enriched Entities, World Labels, Monster Mods, Ground Effects & Lifecycle (`1.6.0`)

LECE `1.6.0` (C ABI `0.9.0`) enriches `WorldEntitySnapshot` (`HasTransitionable`, `TransitionableState`, `TeamFlags`, `Rotation`, `DisplayName`, `BoundsX/Y/Z`, `IsStrongbox`, `IsLocked`, `IsDestroyed`, `IsHovered`, `TileHash`) and adds live entity lifecycle events and focused readers on `IWorldService`:

```csharp
// Enriched metadata, world-label hover/highlight state, hovered entity, monster mods & ground effects:
WorldEntityExtraInfo? extra = context.Game.World.GetEntityExtra(entityId);
WorldLabelStateInfo labels = context.Game.World.GetWorldLabelState();
WorldEntitySnapshot? hoveredEnt = context.Game.World.GetHoveredWorldEntity();
IReadOnlyList<ItemModInfo> monsterMods = context.Game.World.GetMonsterMods(bossEntityId);
GroundEffectInfo? groundFx = context.Game.World.GetGroundEffect(effectEntityId);

// Live entity spawn/despawn callbacks (EntityManager insert/remove hooks):
context.Game.World.EntitySpawned += ev => context.Logger.Debug($"Spawned {ev.EntityId} ({ev.MetadataPath})");
context.Game.World.EntityRemoved += ev => context.Logger.Debug($"Removed {ev.EntityId}");
```

> **More `1.6.0` Game-State Services:** See [**Platform DX & Deep Game-State**](platform-dx-and-gamestate.md) for `IInventoryService` (inventories, stash tabs, deep item mods/sockets/defences), `IBuffsService`, `IPlayerService` (identity, death/respawn/level-up, actor skills/cooldowns/Vaal souls), `ITerrainService` (walkability layers `0..1`, elevation, minimap icons), `IPassiveTreeService` (character & Atlas trees + search), and `IPacketObserverService`.

### 1.1 Ground Loot Allocation, Life/Mana/ES Pools & Player Quest Flags (`1.3.0`)

LECE `1.3.0` (C ABI `0.7.0`) adds four zero-hook guarded memory-read capabilities on `IWorldService` (with matching Tier 1 `IClientPhase2Session` async query methods):

```csharp
// 1. Player allocation key (Player+0x188) & ground WorldItem allocation (WorldItem+0x40..0x52)
uint myAllocKey = context.Game.World.GetPlayerAllocationKey(); // entityId = 0 -> local player
if (context.Game.World.GetWorldItemAllocation(worldItemEntityId) is { } alloc)
{
    bool canLootNow = alloc.IsFreeForAll || alloc.IsAllocatedToLocal;
    context.Logger.Debug(
        $"Item {alloc.EntityId}: owner=0x{alloc.OwnerAllocationKey:X}, remaining={alloc.RemainingMs}ms, " +
        $"perm={alloc.IsPermanentlyAllocated}, other={alloc.IsAllocatedToOther}, fresh={alloc.IsDroppedFresh}");
}

// 2. Full Life / Mana / Energy Shield pools (reservation + ES recharge delay + corpse flags)
if (context.Game.World.GetEntityLifePools() is { } pools) // entityId = 0 -> local player
{
    context.Logger.Debug(
        $"HP {pools.Life.Current}/{pools.Life.UnreservedMax} (max={pools.Life.Maximum}, reserved={pools.Life.TotalReserved}), " +
        $"Mana reserved={pools.Mana.ReservedPermyriad / 100.0:0.##}%, " +
        $"ES recharge delay={pools.EnergyShield.RechargeDelaySeconds:0.00}s, corpseUsable={pools.CorpseUsable}");
}

// 3. Player QuestFlags (Player+0x1b8) & LeagueQuestFlags (Player+0x1d0)
bool killedHillock = context.Game.World.HasPlayerQuestFlag(flagId: 42u);
bool hasLeagueFlag = context.Game.World.HasPlayerQuestFlag(flagId: 7u, isLeagueFlag: true);
IReadOnlyList<uint> allQuestFlags = context.Game.World.GetPlayerQuestFlags(isLeagueFlag: false);
```

---

## 2. Client Item Filter Bridge (`IItemFilterService`)

`context.Game.ItemFilter` integrates with live `Options::Instance` (`0x14475e9f0`), `WorldItem::IsFilterVisible` (`0x15e5ed0`), `WorldItem::EvalFilterStyle` (`0x15e5f10`), `ItemFilter::Match` (`0xe15970`), `Options::Tick` reload trigger (`+0x542/+0x543`), and `ItemFilter::NotifyLoaded` (`0x1935130`).

> **Item Filter Directory Rule:** Path of Exile 3.29 **always** enumerates `.filter` files from `Documents\My Games\Path of Exile`, ignoring `Client\config.json` subfolder redirection.
> **Color Packing:** `ItemFilterResult.TextRgba`, `BorderRgba`, and `BackgroundRgba` use packed **`0xRRGGBBAA`**.

```csharp
using LocalExile.Client.Sdk.Engine;

ItemFilterState filterState = context.Game.ItemFilter.GetState();
context.Logger.Info($"Active filter: {filterState.FilterName} (loaded={filterState.IsLoaded})");

context.Game.ItemFilter.FilterReloaded += ev =>
{
    context.Game.Toasts.Show(
        "Item Filter",
        $"{ev.State.FilterName} (loaded={ev.Succeeded})",
        ev.Succeeded ? ToastSeverity.Success : ToastSeverity.Warning);
};

// Check filter visibility & rendered style for a ground item:
if (visibleLoot.Count > 0)
{
    uint lootId = visibleLoot[0].EntityId;
    bool shown = context.Game.ItemFilter.IsWorldItemVisible(lootId);
    ItemFilterResult style = context.Game.ItemFilter.GetWorldItemResult(lootId);
    // Live ItemFilter::Match evaluation on demand:
    ItemFilterResult evaluated = context.Game.ItemFilter.EvaluateItem(lootId);
}

// Trigger game-thread reload (Options::Tick -> SelectApply -> NotifyLoaded):
context.Game.ItemFilter.Reload();

// 1.6.0: Enumerate installed filters, switch active filter (persists INI via ConfigStore::SetString),
// evaluate custom filter text on demand, and query custom drop sounds:
IReadOnlyList<ItemFilterEntry> installed = context.Game.ItemFilter.ListInstalledFilters();
context.Game.ItemFilter.SelectFilter("MyStrictFilter.filter");
ItemFilterResult customStyle = context.Game.ItemFilter.ParseAndEvaluate(filterText, lootId, out string? customSound);
string? worldSound = context.Game.ItemFilter.GetWorldItemCustomSound(lootId);
```

---

## 3. Live Entity & Player Stats (`IStatsService`)

`context.Game.Stats` reads live `StatsComponent + 0xf0` sorted `vector<pair<int32, int32>>` tables for any entity (`entityId == 0` targets the local player), including **unbounded high-ID custom stats (`>= 0x10000`)** carried over `StatsComponent` (`0x1b3` varint).

```csharp
using LocalExile.Client.Sdk.Engine;

// Local player convenience helpers (entityId == 0):
int maxLife = context.Game.Stats.ReadLocalPlayerStat(statId: 1);
IReadOnlyDictionary<int, int> allPlayerStats = context.Game.Stats.GetLocalPlayerStats();

// High-ID custom stats (>= 0x10000 — bypasses closed 23,362-row Stats.datc64 ceiling!):
if (context.Game.Stats.TryReadStat(entityId: 0u, statId: 0x10001, out int customVal))
{
    context.Logger.Debug($"Custom stat 0x10001 = {customVal}");
}

// Display-only local stat write (invisible to server, overwritten on next server sync):
context.Game.Stats.SetLocalStat(entityId: 0u, statId: 0x10001, value: 42);

// 1.6.0: Subscribe to live native stat changes (stats.notify_listeners hook):
context.TrackDisposable(context.Game.Stats.OnStatChanged(entityId: 0u, statId: 1, newVal =>
    context.Logger.Debug($"Max Life changed -> {newVal}")));
context.TrackDisposable(context.Game.Stats.OnAnyStatChanged((entId, statId, newVal) => { /* ... */ }));
```

---

## 4. Live Area Enter / Leave Lifecycle (`IGameLifecycle`)

Wired live to `ClientWorld::InitArea` (10-arg raw inline detour `0x141653ee0`), `InGameState::Leave`, and `AreaLoadingState`:

```csharp
using LocalExile.Client.Sdk.Engine;

context.Game.Lifecycle.AreaEntered += ev =>
{
    AreaInfo? area = ev.Area ?? context.Game.Lifecycle.CurrentArea;
    context.Logger.Info(
        $"Entered {ev.AreaId} via {ev.TransitionType} ({area?.AreaName}, Act {area?.Act}, L{area?.EffectiveLevel}, " +
        $"town={area?.IsTown}, hideout={area?.IsHideout}, seed={area?.AreaSeed})");
};

context.Game.Lifecycle.AreaLeft += prevAreaId =>
{
    context.Logger.Info($"Left area {prevAreaId}");
};
```

---

### 4.1 League Category Overrides (`IGameServices.LeagueCategory`)

**Added in SDK 1.9.0.** Released SDK 1.8.1 and earlier lack this API: a mod that still supports them must call it from its own
`[MethodImpl(MethodImplOptions.NoInlining)]` method and catch `MissingMethodException` and `TypeLoadException`.

The server gives each instance one league category (SC `0x1d`), and the client shows a league's interface only in its
own. `Override(use, category)` gives one part of the client another category until the returned handle is disposed, so two
leagues' interfaces work together. The instance's category and the generated level do not change.

| `LeagueCategoryUse` | Part of the client |
|---|---|
| `SentinelPanel` | The inventory's Sentinel section, the Sentinel panel and their keys (stock: 51; the panel's own key also works in 44) |
| `LeagueContent` | League quests, the World panel's league pins and the party member's travel button |

The newest live override of a use applies, at once and from any thread: the native shim changes the client's instructions with
the other threads suspended (`nm_patch_code`). The host ends a mod's overrides on unload. Every handle stays live until then.
To change the category, start the new override first and then dispose the old handle, so the use never falls back to the
instance's category in between. The host logs a warning once for each pair of mods that give one use different categories.
`IsAvailable` is `false`, and overrides do nothing, on a client build without all eleven verified patch sites (today every
build but 3.29.3d), with an older native shim, under Wine or Proton (the shim does not suspend threads there), or after a
change failed. A failure that can pass (the pages cannot be made or kept writable, the threads cannot be suspended or their
registers read, one stands inside a patched instruction, or memory runs out) counts after three attempts in a row, any other
(unexpected code bytes, wrong arguments, no thread suspension on this platform) at once. It then disables further overrides
until the client restarts and tries to restore every other live use; a use whose restore fails keeps reading its last valid
value and is retried on later handle disposals and on host disposal (so if it held the last live override, it stays patched
until disposal).

```csharp
if (context.Game.LeagueCategory is { IsAvailable: true } categories)
    _panel = categories.Override(LeagueCategoryUse.SentinelPanel, 51);
```

---

### 4.2 Crucible Forge Popup (`IGameServices.CrucibleForge`)

**Unreleased.** The 3.29 client still has the popup of the 3.21 league's Crucible Forge: the page with the equipped
weapons, the page with the passive tree, and the channelling. It no longer sends the player's picks to the server or
reads the server's answers. This service carries both between the popup and a mod, whose server half decides everything.

| Member | Meaning |
|---|---|
| `Subscribe(itemPicked, nodePicked)` | The player clicked a weapon, the free slot or Back (0, 0), or pressed a passive skill that can be chosen. The client then goes on as usual. |
| `ShowItem(inventoryId, itemId)` | Opens the item's tree page, or the first page for (0, 0). |
| `ShowExperience(experience)` | The experience the shown item would get now. |
| `ShowCompleted(inventoryId, itemId)` | A revealed tree or a new passive skill: shows the button beside the unspent passive points that opens the item's tree. The client shows it only for an inventory that holds no other item, such as a weapon slot. |

The popup belongs to the area's Crucible ruleset (0x89). The server adds the ruleset and opens and closes the popup; the
`Show` calls do nothing in an area without it. An allocated passive skill is not reported: the client has a working Orb
of Scouring dialog for those. `IsAvailable` is `false` on a client build without the verified addresses. It also turns
`false` until the client restarts when a call into the popup fails or a click hook cannot be removed.

```csharp
if (context.Game.CrucibleForge is { IsAvailable: true } forge)
{
    forge.Subscribe(
        (inventoryId, itemId) => _channel.Send(new SelectItem(inventoryId, itemId)),
        (column, row) => _channel.Send(new SelectNode(column, row)));
    _channel.On<ShowItem>(message => forge.ShowItem(message.InventoryId, message.ItemId));
}
```

---

## 5. Camera Projection & Collectible-ALC-Safe Zoom Override (`ICameraService`)

`context.Game.Camera` reads `FollowCamera + 0x100` (16-float row-major DirectX view-projection matrix, `v_row * M`, matching `Camera::WorldToScreen` bit-for-bit with `int32_t` viewport offsets) and `CameraController` (`+0x4a8` zoom, `+0x4ac` zoom override, `+0x4b0` zoom target):

```csharp
using LocalExile.Client.Sdk.Engine;

CameraState cam = context.Game.Camera.GetState();
if (player is not null && context.Game.Camera.TryWorldToScreen(player.Position, out float sx, out float sy))
{
    context.Logger.Debug($"Player screen pos: ({sx:0.0}, {sy:0.0}), zoom={cam.Zoom:0.00}");
}

// 1.2.0: project directly into PoE's 1600-high virtual UI coordinate space (the units of IUiControl.Rect):
if (player is not null && context.Game.Camera.TryWorldToUiPosition(player.Position, out float uiX, out float uiY))
{
    markerLabel.MoveTo(uiX, uiY); // SetPosition would be relative to the label's layout position
}

// Per-mod owner-scoped zoom override stack:
// Automatically restored to stock zoom (-1.0f) on SetZoomOverride(null) OR collectible ALC unload!
context.Game.Camera.SetZoomOverride(1.35f);

// 1.6.0: Extended camera state (separate view/proj/unshaken matrices, near/far planes, rotation, offset),
// stacked per-mod camera overrides, screen->world raycast (standard Z + infinite reversed-Z), and UI coord helpers:
CameraStateEx camEx = context.Game.Camera.GetStateEx();
context.Game.Camera.SetOverrides(new CameraOverrides(ZRotationRadians: 0.25f, DisableShake: true));

// Unreleased: for a camera further back than the game allows. Keeps area fog as thick as in the game's own view,
// whatever other mods override:
context.Game.Camera.SetOverrides(new CameraOverrides { KeepStockFog = true });

if (context.Game.Camera.TryScreenToWorld(mouseX, mouseY, out WorldPosition3D hit, out int gx, out int gy))
{
    context.Logger.Debug($"Ray hit ({hit.X:0.0}, {hit.Y:0.0}) cell ({gx},{gy})");
}
context.Game.Camera.TryClientPixelsToVirtualUi(mouseX, mouseY, out float uiX2, out float uiY2);
context.Game.Camera.TryVirtualUiToClientPixels(uiX2, uiY2, out float px, out float py);
context.Game.Camera.TryClientPixelsToSwapchain(mouseX, mouseY, out float swapX, out float swapY);
```

---

## 6. Blueprint: `DualMod.LootTools` (Zero LocalExile Server Edits)

`examples/DualMod.LootTools/` demonstrates how Phase 2 (`0.4.0`) client services combine with LocalExile's existing public server APIs (`InstanceGround`, `PlayerInventories`, `Game.SendWorldRemoval`, `Game.SendGroundItem`, `Game.PickUpGold`, `Game.TakeGroundStack`, `GameEvents.AreaTick`) with **zero edits to LocalExile core**:

1. **Filter-Aware Loot Magnet (`Alt+M` / `ScreenSlot.HudTopRight`):**
   - Client queries `context.Game.World.GetWorldItems(filterVisibleOnly: true, maxDistance: ...)` and sends only filter-visible `uint[]` entity IDs.
   - Server validates active session, item allocation (`origin.Shared || ReferenceEquals(origin.By, player)`), lockstep admission (`!LockstepClient || WorldOutput.Has(id)`), clamped radius (`<= 80`), batch cap (`<= 64`), and skips quest & start-weapon drops (`IsStartWeapon` + `TutorialObjects.DropKey`).
2. **Zero-Ghost-Label Relocation Invariant (CRITICAL):**
   - **NEVER** send `InstanceProtocol.Teleport` (`0x01B7`) for a `WorldItem` — `InstanceGround` does not update `_cells`, breaking pickup reach and leaving permanent ghost labels.
   - **ALWAYS** relocate atomically via:
     `Ground.Take(id, item)` → `Ground.Add(relocated, origin.By, origin.Shared, justDropped: false)` → `Game.SendWorldRemoval` (`0x02BD`) → `Game.SendGroundItem(..., justDropped: false)` (`0x02BB` + `0x01A9`).
3. **AoE Pickup (`Alt+G`):**
   - Picks up gold via `Game.PickUpGold`, stackables via `Game.TakeGroundStack` (emitting `Game.SendGroundItem` for any `Rest` so `wake: true` is preserved), and non-stackables into `MainInventory` + `ExpandedInventory` (`ExpandedInventoryMode == 1`) with `KeepOnGroundIfNotSaved` and coalesced `0x00BF`; emits `0x0117 InventoryFull` at most once per trigger and reports a summary via `IToastService`.
4. **Atomic Ground Loot Merger (`Alt+R` + throttled `GameEvents.AreaTick` auto-merge):**
   - Groups compatible stacks via strict `StackIdentityKey` + `ComputeNonPlainPayloadHash`, respects `MaxStack` / gold (`65535`) caps, claims all source stacks first via `Ground.Take` (zero dupes under concurrent pickup), and refreshes labels cleanly via `SendWorldRemoval` + `SendGroundItem(justDropped: false)`.

---

## Tier 1 Server-Only Parity (`0.4.0` → `1.6.0`)

Single-`.cs` Roslyn server mods can query all of these client world/filter/stats/camera/game-state services without shipping a client DLL via `session.Phase2` (`IClientPhase2Session`, incl. `QueryPlayerAllocationKeyAsync`, `QueryWorldItemAllocationAsync`, `QueryEntityLifePoolsAsync`, `QueryPlayerQuestFlagAsync`, `QueryPlayerQuestFlagsAsync`, and `AreaInfo.TransitionType`), `session.Phase4` (`IClientPhase4Session`), `session.GameState` (`IClientGameStateSession`), and `session.Phase5` (`IClientPhase5Session`) — see [ServerBridge Guide](server-bridge.md#4-tier-1-server-only-parity).

---

## Related API Reference

- [`IWorldService`, `WorldEntitySnapshot`, `WorldEntityQuery`, `WorldEntityKind`, `WorldPosition3D`, `WorldItemAllocationInfo`, `LifePoolSnapshot`, `EntityLifePoolsSnapshot`](../api/sdk-world-filter-stats-camera.md)
- [`IItemFilterService`, `ItemFilterState`, `ItemFilterResult`](../api/sdk-world-filter-stats-camera.md)
- [`IStatsService`, `IGameLifecycle`, `AreaInfo`, `AreaEventArgs`, `AreaTransitionType`](../api/sdk-world-filter-stats-camera.md)
- [`ICameraService`, `CameraState`](../api/sdk-world-filter-stats-camera.md)
- [`IClientPhase2Session`](../api/server-bridge.md#iclientphase2session)
