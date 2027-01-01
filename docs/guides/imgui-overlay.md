# Dear ImGui + ImPlot Overlay & Playtest Control Plane

Build GPU-accelerated in-game tools, dashboards, click-through world-space markers, interactive always-on HUDs, custom-font / CJK interfaces, interactive canvases, and multi-axis real-time ImPlot charts over Path of Exile 3.29's **DirectX 12** and **Vulkan** swapchains via **`IOverlayService`** and **`IOverlayDraw`** (introduced in `1.5.0`, C ABI `0.8.0`; expanded in **`1.6.0`**), contribute zero-dependency tabs to the shared **Mod-Tab Hub**, load stock PoE `.dds` icons in pure C#, and automate live testing with the opt-in loopback **HTTP/JSON Playtest Control Server** (`LECE_CTL_PORT`).

[← Documentation Home](../README.md) · [UI & Stock Screens Guide](ui-and-screens.md) · [Testing & Live Proton Guide](testing-and-proton.md) · [SDK API Reference](../api/sdk-net-files-raw-extend.md)

---

## 1. Architecture & When to Use ImGui vs. Native `.ui`

LECE's overlay subsystem vendors **Dear ImGui `1.92.9b`** (with the embedded scalable `ProggyForever` vector font), **ImPlot**, and Khronos **Vulkan-Headers `v1.4.304`** inside `LocalExile.ClientHost.dll`:

- **Binary `LOV1` Command Stream:** Client mods write immediate-mode UI commands on the game thread through `IOverlayDraw` into a validated `LOV1` binary buffer (capped at `16 MiB` per frame), which the native `OverlayRuntime` double-buffers and replays on the GPU `Present` thread. All `1.6.0` overlay features run over `LOV1` with zero C ABI slot breakage.
- **Fault & Scope Isolation:** Every registered renderer and Mod-Tab Hub callback runs inside a guarded checkpoint. If a mod throws an exception, overflows the `16 MiB` frame buffer, or leaves unbalanced `Begin*`/`End*` scopes, `OverlayService` rolls back only that mod's commands and unwinds native scopes cleanly in LIFO order.
- **Supported Graphics Backends:**
  - **DirectX 12 (`OverlayBackend.Dx12`):** Hooks `IDXGISwapChain3::Present` / `CreateSwapChainForHwnd` with Agility SDK private `D3D12Core.dll` command-queue discovery, strong COM queue references, confirmed fence waits, `4096`-slot SRV descriptor heap (`2048` shared dynamic textures), and HDR-aware backbuffer screenshot readback.
  - **Vulkan (`OverlayBackend.Vulkan`):** Uses PE export-table redirection on `vkQueuePresentKHR` with per-device dispatch, per-swapchain-image present semaphores, `4096`-slot descriptor pool (`2048` shared dynamic textures), screenshot semaphore chaining, and deferred buffer teardown on timeout.
  - **DirectX 11 / Headless:** Not hooked (`context.Game.Overlay.IsAvailable == false`). Always check `IsAvailable` and fall back to native `.ui` (`IUiService`) or chat when supporting DX11 players or headless tests.

| Use Case | Recommended UI Surface |
|---|---|
| In-world PoE-styled panels, inventory/stash slot buttons, stock tooltip augmentation | Native `.ui` via [`IUiService` / `IScreensService`](ui-and-screens.md) (works on DX11, DX12, Vulkan) |
| Rich developer dashboards, sortable virtualized tables, multi-axis ImPlot graphs, click-through world markers, minimap/interactive canvases, mod settings/tools | **Dear ImGui + ImPlot Overlay (`IOverlayService`)** (DX12 & Vulkan) |
| Zero-coupling tab shared with other overlay mods | **`IOverlayService.RegisterTab(...)` (Mod-Tab Hub)** |

---

## 2. Contributing a Tab to the Shared Mod-Tab Hub (`RegisterTab`)

Any client mod can expose a tab inside the shared Mod-Tab Hub without referencing any other mod's assembly. Tabs are sorted deterministically by `(Group, Order, Label)` and exposed via `IOverlayService.RegisteredTabs`:

```csharp
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

public sealed class MyDashboardMod : IClientMod
{
    private bool _trackLoot = true;
    private float _minChaos = 5.0f;
    private string _filterText = string.Empty;
    private readonly float[] _frameHistory = new float[120];
    private int _frameCursor;

    public void Load(IClientContext context)
    {
        context.TrackDisposable(context.Game.Overlay.RegisterTab(
            new OverlayTabDescriptor(
                Id: "my-dashboard.overview",
                Label: "Loot Tracker",
                Group: "MODS",
                Order: 100,
                Summary: "Live filter stats and frame-time telemetry."),
            DrawTab));
    }

    public void Unload() { }

    private void DrawTab(IOverlayDraw ui)
    {
        ui.TextColored(OverlayColors.Gold, "Loot & Telemetry Dashboard");
        ui.SameLine();
        ui.BadgeChip(ui.State.Backend.ToString(), OverlayColors.ChipOkBg, OverlayColors.Ok);
        ui.Separator();

        ui.Checkbox("Track filter-visible drops", ref _trackLoot);
        ui.SliderFloat("Min value (c)", ref _minChaos, 0f, 100f, "%.1f");

        OverlayInputTextResult search = ui.InputText(
            "Filter###loot_filter",
            ref _filterText,
            hint: "Search item base...",
            maxLength: 128,
            flags: OverlayInputTextFlags.EnterReturnsTrue);

        if (search.Submitted)
        {
            // React to Enter key submission
        }

        // Real-time ImPlot chart:
        _frameHistory[_frameCursor++ % _frameHistory.Length] = ui.State.FrameMs;
        ui.BeginPlot("Frame Time (ms)", width: -1f, height: 160f, xLabel: "Sample", yLabel: "ms");
        ui.PlotLine("Frame ms", _frameHistory, OverlayColors.Accent, shaded: true);
        ui.PlotHorizontalLine("16.6 ms (60 FPS)", 16.67, OverlayColors.Warn);
        ui.EndPlot();
    }
}
```

> **Built-In Host Tabs (`1.6.0`):** LECE's centralized **Mod Configuration Menu (`ModConfigMenuService`)** registers Mod-Tab Hub tab `"lece.mod_settings"` (and dedicated pause-menu window `"lece.mcm.window"`) alongside the Pause Menu (`EscapeMenu`) **`Mods`** button, automatically generating live settings & keybind panels for every loaded mod (with a native `.ui` fallback on DX11). It also exposes `mcm.state`, `mcm.open`, and `mcm.close` loopback control actions. See [UI & Stock Screens — Pause Menu MCM](ui-and-screens.md#6-pause-menu-mods-button-centralized-mcm-and-startup-chat-banner-160).
>
> **ID Hashing Tip:** Dear ImGui's `###` widget-ID convention is preserved on UTF-8 labels (`"Visible Label###stable_id"`), letting you change displayed label text dynamically without resetting widget focus or edit buffers.

---

## 3. Click-Through World/Screen DrawList & Always-On HUDs (`1.6.0`)

### Click-Through Screen DrawList (`BeginScreenDraw` / `EndScreenDraw`)

Use **`BeginScreenDraw(OverlayDrawLayer.Background | Foreground)`** inside a `drawWhenHidden: true` renderer to draw full-viewport click-through world markers, boss timers, range rings, and `.dds` icons directly onto ImGui's `BackgroundDrawList` or `ForegroundDrawList` with **zero input capture** (no `InvisibleButton`):

```csharp
context.TrackDisposable(overlay.RegisterRenderer(
    id: "my-mod.world_markers",
    onDraw: ui =>
    {
        ui.BeginScreenDraw(OverlayDrawLayer.Background);
        foreach (WorldEntitySnapshot boss in nearbyBosses)
        {
            if (context.Game.Camera.TryWorldToScreen(boss.Position, out float sx, out float sy))
            {
                ui.DrawCircle(sx, sy, radius: 14f, OverlayColors.Warn, filled: false, thickness: 2f);
                ui.DrawRect(sx + 18f, sy - 14f, sx + 168f, sy + 12f, OverlayColors.CanvasBg, filled: true, rounding: 4f);
                ui.DrawText(sx + 24f, sy - 10f, OverlayColors.Gold, boss.MetadataPath, fontScale: 1.0f);
            }
        }
        ui.EndScreenDraw();
    },
    priority: 5,
    drawWhenHidden: true));
```

Shared `Draw*` primitives work identically inside both `BeginScreenDraw`/`EndScreenDraw` and `BeginCanvas`/`EndCanvas`:
- `DrawLine`, `DrawRect` (with `rounding`), `DrawCircle` (with `segments`), `DrawTriangle` (with `thickness`), `DrawPolyline` (open or closed), `DrawConvexPolyFilled`, `DrawBezierCubic`, `DrawText` (with `fontScale`), and `DrawImage` (with `tintAbgr` and UVs).

### Interactive Always-On HUDs, Layout Persistence & Multi-Mod Isolation

- **Interactive `DrawWhenHidden = true` Windows (`1.6.0`):** A renderer registered with `drawWhenHidden: true` that omits `OverlayWindowFlags.NoMouseInputs` / `NoInputs` can receive mouse and keyboard input when hovered or focused even while the main overlay shell is hidden — without stealing clicks outside its window bounds! Global overlay shortcuts (`Ctrl+P`/`Ctrl+F`/`Ctrl+PgUp`/`Ctrl+PgDn`) remain gated on `IsVisible`.
- **Per-Renderer `SetPassthroughHotkeys` Aggregation (`1.6.0`):** Multiple renderers can call `ui.SetPassthroughHotkeys(...)` independently without clobbering each other's bindings (aggregated across active renderers and rolled back cleanly on renderer fault).
- **Default `overlay.ini` Persistence (`1.6.0`):** When `OverlayConfig.IniPath == null`, LECE automatically persists ImGui window positions and sizes to `<ModsRoot>/overlay.ini`. Pass `IniPath = ""` explicitly to disable `.ini` persistence.

```csharp
IOverlayService overlay = context.Game.Overlay;

// Configure hotkeys (default Toggle = Insert 0x2D, Snapshot = Home 0x24) and scaling:
overlay.SetConfig(overlay.Config with
{
    ToggleVirtualKey = 0x2Du,   // VK_INSERT
    SnapshotVirtualKey = 0x24u, // VK_HOME
    ScaleOverride = 0.0f,       // 0.0f = automatic quarter-step DPI scaling
    OpaqueBackground = true,    // Prevents sRGB bleed on main windows
});

// Always-visible click-through HUD strip (use OverlayWindowFlags.None instead of HudStrip for a clickable mini HUD):
context.TrackDisposable(overlay.RegisterRenderer(
    id: "my-mod.hud_strip",
    onDraw: ui =>
    {
        ui.SetNextWindowPos(16f, 16f, OverlayCond.FirstUseEver);
        ui.BeginWindow("MyHudStrip###my_hud_strip", OverlayWindowFlags.HudStrip);
        ui.TextColored(OverlayColors.Gold, $"FPS: {ui.State.Fps:0.0}  ({ui.State.FrameMs:0.0} ms)");
        ui.EndWindow();
    },
    priority: 10,
    drawWhenHidden: true));
```

---

## 4. Custom Fonts, Pure-C# `.dds`/PNG Textures, Full ImGui Widgets & Expanded ImPlot (`1.6.0`)

### Custom Fonts, Unicode / CJK & Surrogate-Pair Input

- Upload `.ttf`/`.otf` fonts via **`LoadFontFromBytes`** (automatically streamed in 2 MiB chunks over `LOV1`) or **`LoadFontFromFile`** (accepts disk paths or `IFileOverlayService` virtual paths), specifying `OverlayFontGlyphRange` (`Default`, `Cyrillic`, `Greek`, `ChineseFull`, `ChineseSimplifiedCommon`, `Japanese`, `Korean`, `Thai`, `Vietnamese`, or custom ranges) and optional `mergeIntoPrevious: true` for icon fonts.
- Switch fonts per scope with **`PushFont(handle, fontSizePixels)`** / **`PopFont()`** or scale the current window with **`SetWindowFontScale(scale)`**. Release fonts with **`DestroyFont(handle)`** (also auto-released on collectible ALC unload).
- `WM_CHAR` / `WM_UNICHAR` input natively decodes UTF-16 surrogate pairs for full non-BMP Unicode, emoji, and CJK Extension input.

### Pure-C# Game `.dds` & PNG Texture Loader (`2048` Shared Texture Budget)

The overlay holds up to **`2048` dynamic GPU textures** (`4096×4096` max per texture) and **`256` custom fonts** **shared across all loaded mods** (with `4096`-slot DX12 SRV heap / Vulkan descriptor pool):

- **Synchronous admission:** `CreateOrUpdateTexture` counts live and queued uploads (accounting for queued destroys). If no slot is available for a new texture, it returns `default` (`IsValid == false`) and logs one warning per saturation listing how many textures each mod holds (`Texture limit reached (2048). Held by: ...`). Updating an existing texture still succeeds at the limit.
- **GPU failures & device resets:** If a Present-thread allocation/upload fails, the shim logs a warning, removes the failed handle from `TryGetTextureSize`, and frees its budget slot. When a graphics device reset or swapchain teardown clears GPU textures, the `TexturesInvalidated` event fires so mods can re-upload.
- **Budget inspection:** Call `overlay.GetTextureBudget()` (`OverlayTextureBudget(Used, UsedByThisMod, Limit)`) or `overlay.GetFontBudget()` (`OverlayFontBudget(Used, UsedByThisMod, Limit)`) before bulk-loading assets.
- **Pack small images into atlases:** Many small icons should be packed into a few atlas pages and drawn via the UV arguments of `Image` / `CanvasImage` rather than uploading one texture per icon.
- **Pure-C# decoders:** Load stock PoE icons (`Art/2DArt/BuffIcons/*.dds`, `Art/2DItems/*.dds`) and custom PNGs with zero external image libraries (`LoadGameTexture` is refcounted per mod and released automatically on unload):

```csharp
// Loads & caches stock or overlaid game .dds/.png (supports RGBA8, BGRA8, BGRX8, BC1, BC2, BC3, BC4, BC5, all 8 BC7 modes, & PNG):
OverlayTextureHandle icon = overlay.LoadGameTexture("Art/2DArt/BuffIcons/Onslaught.dds");
if (icon.IsValid && overlay.TryGetTextureSize(icon, out uint w, out uint h))
{
    ui.Image(icon, width: 32f, height: 32f, tintAbgr: 0xFFFFFFFFu);
}

// Or decode raw bytes directly:
OverlayTextureHandle fromDds = overlay.CreateTextureFromDds(rawDdsBytes);
OverlayTextureHandle fromPng = overlay.CreateTextureFromPng(rawPngBytes);
// Call overlay.InvalidateGameTextureCache(virtualPath) after hot-reloading an overlaid texture.
```

### Expanded ImGui Widgets, Virtualized Sortable Tables & ImPlot Charts

| Area | `1.5.0` Baseline + `1.6.0` Additions |
|---|---|
| **Menus & Popups** | `BeginMenuBar` / `EndMenuBar` (with `OverlayWindowFlags.MenuBar`), `BeginMainMenuBar` / `EndMainMenuBar`, `BeginMenu` / `EndMenu`, `MenuItem`; non-modal `OpenPopup`, `BeginPopup`, `BeginPopupContextItem`, `BeginPopupContextWindow`, `BeginTooltip`, `BeginPopupModal` |
| **Selection & Drag-Drop** | `SelectableEx` (`OverlaySelectableResult` exposing `Clicked`, `RightClicked`, `DoubleClicked`), `BeginTreeNode` / `EndTreeNode`, `BeginDragDropSource` / `SetDragDropPayload` / `EndDragDropSource`, `BeginDragDropTarget` / `AcceptDragDropPayload` / `EndDragDropTarget` |
| **Rich Inputs & Colors** | `RadioButton`, `InputFloat`, `InputDouble`, `InputTextMultiline`, `DragFloat` / `DragInt` / `DragFloat2` / `DragFloat3`, `SliderFloat2` / `SliderFloat3`, `ColorEdit3` / `ColorEdit4` / `ColorPicker4` / `ColorButton`, tinted `Image`, `ImageButton`, `ArrowButton` |
| **Virtualized & Sortable Tables** | `BeginListClipper` / `EndListClipper` / `DrawClippedList` (handles 100k+ rows well inside the `16 MiB` frame cap), `OverlayTableFlags.Sortable | SortMulti | Hideable`, `TableSetupColumn(..., userId)`, `TableGetSortSpecs`, `TableSetBgColor` |
| **Layout Queries & Typed Styles** | `IsItemHovered`, `IsItemActive`, `IsItemClicked`, `IsItemEdited`, `GetContentRegionAvail`, `CalcTextSize`, `GetWindowPos`, `GetWindowSize`; typed `OverlayStyleColor` and `OverlayStyleVar` overloads (retaining `int` overloads) |
| **Interactive Canvas & Keys** | `BeginCanvas`/`EndCanvas` + extended `OverlayCanvasInput` (`MiddleClicked`, `DoubleClicked`, `IsRightDragging`, `IsMiddleDragging`, right/middle drag deltas, `OverlayKeyModifiers`), plus `F13`–`F24`, `VK_APPS`, media/browser, OEM102, and numpad Enter key mapping |
| **ImPlot Charts** | `BeginPlot` with typed `OverlayPlotFlags`, X/Y/Y2 limits, `OverlayPlotAxisScale.Log10` & `Time`, secondary `OverlayPlotAxis.Y2`, `PlotSetupAxis`, `PlotSetupAxisLimits`, `PlotSetAxis`, `PlotLine` (configurable `fillAlpha`, `lineWeight`, `OverlayPlotMarker`), `PlotBars`, `PlotBarsXY`, `PlotScatter`, `PlotHistogram`, `PlotHeatmap` (`OverlayPlotColormap`), `PlotStairs`, `PlotShaded`, `PlotHorizontalLine`, `PlotVerticalLine`, `PlotText`, `PlotAnnotation`, `IsPlotHovered`, `GetPlotMousePos` |

### Official Showcase: `examples/DualMod.OverlayWorkbench/`

Study **`examples/DualMod.OverlayWorkbench/`** for a complete end-to-end `1.6.0` reference combining Mod-Tab Hub + `BeginMenuBar`, click-through `BackgroundDrawList` world markers (`TryWorldToScreen`), an interactive `drawWhenHidden: true` mini HUD + `F9` passthrough toggle, multi-axis ImPlot `Y1`/`Y2` charts + histograms, `LoadGameTexture` `.dds` icon loading, sortable virtualized `BeginListClipper` tables with `SelectableEx` + context menus + drag-and-drop row reordering, and a namespaced control action (`POST /action/overlayworkbench/status`) verified for clean collectible ALC unloading.

---

## 5. Opt-In Loopback Playtest Control Server (`LECE_CTL_PORT`)

LECE includes a hardened, **opt-in** `127.0.0.1` HTTP/1.1 JSON control plane (`OverlayControlServer`) so external playtest harnesses, desktop companions, and automated CI runners can inspect live game state, capture screenshots, inject synthetic input, and invoke mod-defined actions — without mods ever opening listening sockets themselves.

### Enabling & Security Model

| Environment Variable | Alias | Default | Purpose |
|---|---|---|---|
| `LECE_CTL_PORT` | `NATIVEMODS_CTL_PORT` | `0` *(disabled)* | Loopback TCP port (`1..65535`) to bind on `127.0.0.1`. Leave unset/`0` in normal play. |
| `LECE_CTL_TOKEN` | `NATIVEMODS_CTL_TOKEN` | *(auto CSPRNG)* | Optional explicit bearer token (`>= 32` chars). When omitted, LECE generates a 64-hex CSPRNG token and writes an owner-only file `lece-ctl-<port>.token` in the host directory. |

Every request is validated **before** reading the body:
- Binds strictly to `127.0.0.1` (non-loopback `Host` headers receive `403 Forbidden`).
- Rejects browser `Origin` headers and cross-site `Sec-Fetch-Site` headers (`403 Forbidden`).
- Requires constant-time `Authorization: Bearer <token>` authentication (`401 Unauthorized`).
- Requires `Content-Type: application/json` on `POST` requests (and non-empty `DELETE` requests) (`415 Unsupported Media Type`), capped at `16 KiB` headers / `1 MiB` body (`33 MiB` HTTP body / `24 MiB` decoded file on `POST /overlay/memory-file`, returning `413 Payload Too Large` when exceeded) and `8` concurrent HTTP connections (plus up to `4` dedicated SSE connections on `GET /events/stream`).
- All game-state reads and mod action invocations are marshaled onto the game thread with a 5 s timeout (`503 game_thread_timeout`).

### HTTP Endpoints

| Method & Path | Description |
|---|---|
| `GET /health` | SDK/build version, active overlay backend, visibility, display size/scale, FPS, frame count, loaded mod count, handshake status. |
| `GET /state` | Game-thread snapshot of overlay state, current area (`AreaInfo`), local player position, and Life/Mana/Energy Shield pools (incl. reservations). |
| `GET /item?inventory=<id>&id=<itemId>` | Game-thread read of one item (`IInventoryService.GetItemDetails`): `itemId`, `inventoryId`, inventory cell (`x`, `y`, `width`, `height`), `path`, `baseName`, `name` (rare/unique name, empty otherwise), `stackSize`, `maxStackSize`, `rarity`, `itemLevel`, `requiredLevel`, `quality`, `identified`, `corrupted`, `mirrored`, `fractured`, `split`, `synthesised`, `foil`, `accountBound`, `influences` (names), `mapTier`, `gemLevel`, `mods` (`implicit`, `explicit`, `crafted`, `fractured`, `enchant`, `scourge`, `hidden`; each mod `id`, `name`, `generationType` (raw `ItemModInfo.GenerationType`: 1 prefix, 2 suffix, 3 unique, 5 corrupted, 10 enchant, 28 Exarch, 29 Eater), `domain`, `values`) and `sockets` (`index`, `group` = link group, `color` `R`/`G`/`B`/`W`/`A`/`D`, `?` if unknown). Item ids are the ones `GET /inventory?id=N` and `IInventoryService.GetInventoryItems` report. A missing, non-numeric or zero `inventory`/`id` (or one above 4294967295) returns `400` `invalid_inventory_id`/`invalid_item_id`; an item that is not in that inventory (or has no readable entity) returns `404` `item_not_found`. |
| `GET /stats` | Sorted local player `StatsComponent` ID/value pairs. |
| `GET /entities` / `GET /entities?prefix=<path>&limit=<n>` | Live `EntityManager` snapshots (`id`, `path`, `kind`, grid coordinates, HP), at most `limit` of them (default `256`, clamped to `1`..`4096`; a value that is not a 64-bit integer counts as missing). `prefix` (URL-encoded) keeps only entities whose metadata path starts with it, case-sensitive in the game (for example `Metadata/Projectiles/` lists the projectiles in flight, client-only ones included; `metadata/projectiles/` matches nothing), and it is applied before `limit`, so a busy area's other entities cannot push them out of the list. `count` is the number returned. An empty `prefix`, one with a NUL character or one longer than 127 UTF-8 bytes (what the native query keeps) returns `400` `invalid_prefix`. |
| `GET /panels` | Current `PreGameScreen`, active `GamePanel` bitmask, and overlay visibility. |
| `GET /hover` | `control`: the hovered UI control (`id`, `type`, `path`, and `x`/`y`/`width`/`height` from `IUiControl.Rect` in the 1600-high virtual UI space, plus `screen` with the same rect in client window pixels, `null` without a valid viewport or when the rect can't be read). `item`: the hovered inventory/stash item, with the same fields as `/inventory` items. `cursorItem`: the item held on the cursor or in currency use, with `mode` (`HoldingItem`/`UsingItem`), `itemId`, `sourceInventoryId`, `sourceX`, `sourceY`, `width`, `height`, `path`, `baseName`, `stackSize`, `maxStackSize`, `rarity`, `identified`, `corrupted`, `shiftKeep`. In `UsingItem` mode the source fields are the inventory and cell of the currency in use. In `HoldingItem` mode they are the item's place in the cursor inventory, not the cell it was picked up from, so a script that wants to put an item back reads its cell from `/inventory` or `item` before the click. Each of the three is `null` when there is none. |
| `GET /actor?id=N` | Live action and buffs of world entity `N` (an `id` from `/entities`; monsters, NPCs and players), read on the game thread: `animation`, `previousAnimation`, `executingAction`, `moving`, `dead`, the current action's `actionId` (`0` when none; the client keeps an action as the skill's action type id), the `skillId` and `skill` (`internalId`) of the skill-list entry with that `actionTypeId` (both `null` when there is no action or no such entry; `skill` is also `null` when the entry's internal id is empty, as for most granted basic actions), `actionSeq`, the action's `targetId` and `targetGridX`/`targetGridY`, `queuedSkillId` (the raw native value, not resolved through the skill list), `skills` (`id`, `actionTypeId`, `internalId`) and `buffs` (`id`, `name`, `sourceId`, `skillId`, `timeLeft` (`null` for a permanent buff), `debuff`). `400` `invalid_entity_id` for a missing or non-positive id, `404` `actor_not_found` for an unknown id or an entity without an actor. A snapshot of the current frame: poll it to see short actions. |
| `GET /inventory?id=N` | Inventory `N` (`1` = main inventory; stash tab ids as in `IInventoryService`): `id`, `type`, `width`, `height`, `count`, and `items` in grid order (row, then column) with `itemId`, `inventoryId`, `x`, `y`, `width`, `height`, `path`, `baseName`, `stackSize`, `maxStackSize`, `rarity`, `identified`, `corrupted`, `itemLevel`, `itemClassId`. `400` `invalid_inventory_id` for a missing or non-positive id, `404` `inventory_not_found` when the client has no such inventory. |
| `GET /ui` / `GET /ui?window=<id>` | Without `window`: the open `.ui` windows of all mods (`IUiService.OpenWindows`), sorted by id, with `id`, `sourcePath`, `open`, `visible`, `unnamed`. Windows a mod mounted with `CreateWindowInto(parent, path, null)` are not in `OpenWindows`; they are listed too, with `unnamed: true` and the `.ui` root id as `id`, while they hang under a game control (not when they sit inside another window, which lists them in its tree, or when they are detached). With `window` (URL-encoded, case-insensitive like `IUiService.GetWindow`; a named window wins over an unnamed one with the same id, and of several unnamed ones the first is used): that window's control tree as `root`, each node with `id`, `type`, `path`, `text` (live, including `TextBox` input, returned as typed: there is no masking), `visible`, `enabled`, `checked` (check boxes only), `x`/`y`/`width`/`height` in the 1600-high virtual UI space, `screen` in client pixels (as in `/hover`) and `children` in order. `visible` (in the list too) is `true` only when the control and every control above it are visible. A control that can't be read has just `id`, `error` and empty `children`. The tree has at most 5000 nodes and 200 levels; `truncated` is `true` when it was cut off. `400` `invalid_window` for an empty id, `404` `window_not_found` when no window has that id. |
| `GET /tabs` | All registered Mod-Tab Hub descriptors (`id`, `label`, `group`, `order`, `ownerModId`). |
| `GET /actions` | *(1.6.0)* Lists all currently registered mod control action names (`IOverlayService.GetRegisteredControlActions`). |
| `GET /logs?limit=200` | Unified native (`2048`-entry ring) + managed (`4096`-entry ring) recent log entries. |
| `GET /chat?after=0&limit=100` | Chat lines the client received while the control server was running (server S→C chat: player messages, server notices, command replies), oldest first: `lines` (`seq`, `sender` (empty for system lines), `text`) with `seq` greater than `after`, at most `limit` (1–500). `next` is the `after` to pass next time, `last` the newest `seq` so far, and `missed` is true when lines after `after` were already dropped (the log keeps the last 500). An `after` below 0 counts as 0, and one beyond the newest line (for example a cursor kept across a client restart) starts again from the oldest line; a caller that restarts the client should reset its cursor to 0. Lines longer than 4096 characters are cut. The log includes private messages and lives only in memory while ctl runs. `##NM ` protocol lines are not logged and are hidden; with ctl on that includes ones no transport could decode, which 1.6.11 showed (the shim's own rule when no handler is registered). Other lines are never hidden or changed. |
| `GET /events?after=0&limit=1000` | The event log armed with `POST /events`, oldest first: `events` with `seq` greater than `after`, at most `limit` (1 to 50000). Each event has `seq`, `tMs` (client time since arming, from the client's high-resolution clock, taken in the callback before locking), `frame` (the client host frame count) and `kind`: `spawn`/`remove` with `id`, `path` (metadata path), `x`, `y` (grid) and `hasPosition` (false when coordinates are unavailable, in which case both are reported as zero). A `packet` event includes `dir` (`s2c`/`c2s`), `opcode`, `length` and, when `payloadBytes` was set, `payload` (hex of the first bytes). Also `armed`, `generation` (counts arms), `next`, `last`, `dropped` (oldest events dropped over `capacity`), `missed` (events after `after` were dropped), `nowMs` (client time since arming now) and `frame`. A spawn is recorded when the game adds the entity to its entity list and a removal just before it takes it out, both on the game thread; packets when the client's packet observer hook sees them. `after` below 0 or beyond `last` starts from the oldest event. |
| `GET /events/stream` | Long-lived Server-Sent Events (`text/event-stream`) stream for live tooling (`shader_error` diagnostics from `Log::WriteMessage`, `reload_done`, `memory_file`). Supports optional `?topics=shader,reload` filtering and `?after=<seq>` or `Last-Event-ID` replay from the bounded `256`-event ring. Runs on a dedicated `4`-connection SSE gate (`503 sse_limit_reached` when full) so it never starves regular HTTP endpoints, emits `: ping` keepalives every `15 s`, and aborts stalled peers after a `10 s` per-write timeout. |
| `GET /results`, `/packets`, `/drift` | Delegates to registered mod control actions named `"results"`, `"packets"`, `"drift"`. |
| `POST /overlay` | Controls overlay visibility (`{"visible":true}` / `{"toggle":true}`), scale (`{"scale":1.25}`), or delegates `{"page":"..."}` to the `"navigate"` control action. |
| `POST /overlay/memory-file` / `DELETE /overlay/memory-file` | Pushes or clears a highest-precedence in-memory virtual file override (above `.merged-cache/`, mod files, and stock bundles) without restarting the client. `POST` accepts `{"virtualPath":"Art/...","contentBase64":"...","invalidate":true}` (or `{"virtualPath":"...","clear":true}`) with a `24 MiB` per-file / `256 MiB` total memory budget (`413 file_too_large` / `memory_overlay_budget_exceeded`). `DELETE` accepts `?virtualPath=...` (or JSON body) and optional `invalidate=false`. When `invalidate` is enabled, responses and `memory_file` SSE events report `invalidated` (`true` only when `nm_files_invalidate` returns `NmStatus.Ok`) and `invalidateStatus` (the `NmStatus` name). Traversal, leading slashes/whitespace, control characters, and drive letters are rejected with `400`. |
| `POST /overlay/hot-reload` | Triggers a game-thread asset reload: `{"scope":"all"}` refreshes loose-directory overlay indexes and invalidates all active registered + in-memory overlay paths via `nm_files_invalidate` (`0x1010560`, avoiding `files.hot_reload_all` `0x1011270` which self-deadlocks inside the `pass_a` `JobSystem` frame job), while `{"scope":"paths","paths":["Art/..."]}` invalidates up to `256` validated virtual paths via `nm_files_invalidate`. Returns `{"ok", "scope", "reloadedCount", "elapsedMs", "status", "shaderErrors"}` (plus optional `"refusedPaths": [{"virtualPath", "status"}]` when any path invalidation is refused) and publishes a `reload_done` SSE event with the same summary (including optional `refusedPaths`). |
| `POST /cmd` | Delegates `{"command":"..."}` to a registered `"cmd"` control action, or falls back to sending a slash command via client chat. |
| `POST /input` | Sends synthetic Win32 input (`kind`: `keydown`, `keyup`, `keypress`, `char`, `mousemove`, `mousedown`, `mouseup`, `mouseclick`, `wheel`; optional `code`, `x`, `y`, `delta`; `1.6.0` supports non-BMP Unicode code points in `char`; a `keydown` of Shift/Ctrl/Alt (`0x10`/`0x11`/`0x12` or the left/right VKs) stays held for later `/input` calls until its `keyup`: the game thread's `GetKeyState` reports it and mouse messages carry `MK_SHIFT`/`MK_CONTROL`, so `keydown 0x11`, `mouseclick`, `keyup 0x11` is a Ctrl+click; always send the `keyup`, a held modifier only ends with it or when the overlay detaches from or switches to another game window, or the window is destroyed; Alt shows only in `GetKeyState`, key messages stay `WM_KEYDOWN`/`WM_KEYUP`, not `WM_SYSKEYDOWN`). |
| `POST /window` | Adjusts the client window (`mode`: `restore`, `windowed`, `fullscreen`, `focus`, `virtual_focus`, `virtual_focus_off`; optional `width`, `height`). `virtual_focus` lets the game accept `/input` keys and text while another window has the real focus: only the game exe's `GetForegroundWindow`/`GetActiveWindow`/`GetFocus` imports report the game window and its `SetForegroundWindow` does nothing; the real focus is never changed, and real deactivation messages are kept from the game while it is on (`WM_ACTIVATEAPP(FALSE)` arrives as `TRUE`, `WM_ACTIVATE(WA_INACTIVE)` and `WM_KILLFOCUS` are dropped). On `virtual_focus_off` the game gets `WM_ACTIVATE(WA_INACTIVE)` and `WM_ACTIVATEAPP(FALSE)` if another process has the real foreground (only `WM_ACTIVATE` if it is another window of the game itself); it gets no `WM_KILLFOCUS` until its next real focus change. Virtual focus also ends when the overlay leaves the window (window replaced or shutdown). Other modules, `GetProcAddress` lookups, `GetKeyState` and raw input still see the real state. Off by default; `virtual_focus_off` undoes it. Both wait for the game's window thread (up to 2 s). Errors: `{"ok":false,"error":"virtual_focus_unavailable"}` (window not ready, nothing to redirect, the window thread did not answer within 2 s, or a later request overtook this one; also for `virtual_focus_off`; a busy thread still applies the last request later). Native shims up to 1.6.11 answer `{"ok":true}` and do nothing; the native log line `[OVERLAY] virtual focus on (import slots=N)` confirms it took effect. |
| `POST /screenshot` | Captures a backbuffer PNG (`{"includeOverlay":true,"timeoutMs":3000}`). Returns base64 PNG inline, or writes to `<tokenDir>/screenshots/<name>.png` when `"path":"shot.png"` is supplied (flat `.png` filename only; path traversal and symlinks/reparse points are rejected). |
| `POST /wait` | Polls up to `timeoutMs` (`50..60000`) for `condition`: `in_game`, `area`, `mod_loaded`, `overlay_ready`, `overlay_visible`, `overlay_hidden`, `handshake`, `panel_open`, `panel_closed`, `screen` (with optional `value`). `panel_open`/`panel_closed` take `GamePanel` names (`Inventory`, `EscapeMenu`, comma-separated for several; open = all listed open, closed = none open) and `screen` takes a `PreGameScreen` name (`Login`, `SelectCharacter`, `InGame`, ...). Full lists: [`GamePanel`](../api/sdk-ui-screens.md#gamepanel), [`PreGameScreen`](../api/sdk-ui-screens.md#pregamescreen); `GET /panels` reports the current ones in the same spelling. `panel_closed` also matches when not in game; pair it with `screen` `InGame` if that matters. An unknown panel or screen name returns `400` `invalid_panel`/`invalid_screen` right away; an unknown `condition` is not rejected and times out. |
| `POST /events` | Clears the event log and starts recording, so a test can check from the client what it received and when, rather than from server logs. Body (all optional): `entities` (`["spawn","remove"]` by default, `[]` for none), `prefixes` (metadata path prefixes, case-insensitive, up to 32; none = every entity), `opcodes` (stock packet opcodes as numbers, up to 64; none = no packets), `directions` (`both` (default), `s2c`, `c2s`), `payloadBytes` (0 to 256, default 0) and `capacity` (1 to 50000, default 4096; the oldest events are dropped beyond it). Answers `{"ok":true,"armed":true,"generation":N,"frame":F}`. Arming again starts a new log; `{"off":true}` stops recording and keeps the log readable (any other `off` value is `400` `invalid_off`). Bad fields answer `400` with `invalid_entities`, `invalid_prefixes`, `invalid_opcodes`, `invalid_directions`, `invalid_payload_bytes`, `invalid_capacity`, or `nothing_to_record` (no entity kinds and no opcodes) and leave the current recording as it was. Recording stops when the control server stops; a request that arrives while it stops answers `503` `shutting_down`. Packet payloads can hold anything the client sends or receives, including chat; they are only kept in memory. |
| `POST /action/<name>` / `POST /action/<modId>/<name>` | Invokes any mod-registered control action (`IOverlayService.RegisterControlAction`). `1.6.0` supports validated mod-namespaced `<modId>/<name>` routes so multiple mods never collide. |

### Registering a Mod-Namespaced Control Action (`1.6.0`)

```csharp
// Exposed at POST /action/my-mod/status (and discoverable via GET /actions):
context.TrackDisposable(context.Game.Overlay.RegisterControlAction(
    modId: "my-mod",
    name: "status",
    handler: reqJson => """{"ok":true,"mod":"my-mod"}"""));
```

Call it from a playtest script:

```bash
TOKEN=$(cat /path/to/host/lece-ctl-47812.token)
curl -sf \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{}' \
  http://127.0.0.1:47812/action/my-mod/status
```

---

## Related API Reference

- [`IOverlayService`, `IOverlayDraw`, `OverlayState`, `OverlayConfig`, `OverlayTabDescriptor`, `OverlayColors`, `OverlayCanvasInput`, `OverlayLogEntry`](../api/sdk-net-files-raw-extend.md)
- [Capabilities & Limits](capabilities-and-limits.md)
- [Testing & Live Proton Verification](testing-and-proton.md)
