# Dear ImGui + ImPlot Overlay & Playtest Control Plane

Build GPU-accelerated in-game tools, dashboards, HUD strips, interactive canvases, and real-time ImPlot charts over Path of Exile 3.29's **DirectX 12** and **Vulkan** swapchains via **`IOverlayService`** and **`IOverlayDraw`** (introduced in LECE **`1.5.0`**, C ABI `0.8.0`), contribute zero-dependency tabs to the shared **Mod-Tab Hub**, and automate live testing with the opt-in loopback **HTTP/JSON Playtest Control Server** (`LECE_CTL_PORT`).

[← Documentation Home](../README.md) · [UI & Stock Screens Guide](ui-and-screens.md) · [Testing & Live Proton Guide](testing-and-proton.md) · [SDK API Reference](../api/sdk-net-files-raw-extend.md)

---

## 1. Architecture & When to Use ImGui vs. Native `.ui`

LECE's overlay subsystem vendors **Dear ImGui `1.92.9b`** (with the embedded scalable `ProggyForever` vector font), **ImPlot**, and Khronos **Vulkan-Headers `v1.4.304`** inside `LocalExile.ClientHost.dll`:

- **Binary `LOV1` Command Stream:** Client mods write immediate-mode UI commands on the game thread through `IOverlayDraw` into a validated `LOV1` binary buffer (capped at `4 MiB` per frame), which the native `OverlayRuntime` double-buffers and replays on the GPU `Present` thread.
- **Fault & Scope Isolation:** Every registered renderer and Mod-Tab Hub callback runs inside a guarded checkpoint. If a mod throws an exception, overflows the `4 MiB` frame buffer, or leaves unbalanced `Begin*`/`End*` scopes, `OverlayService` rolls back only that mod's commands and unwinds native scopes cleanly in LIFO order.
- **Supported Graphics Backends:**
  - **DirectX 12 (`OverlayBackend.Dx12`):** Hooks `IDXGISwapChain3::Present` / `CreateSwapChainForHwnd` with Agility SDK private `D3D12Core.dll` command-queue discovery, strong COM queue references, confirmed fence waits, and HDR-aware backbuffer screenshot readback.
  - **Vulkan (`OverlayBackend.Vulkan`):** Uses PE export-table redirection on `vkQueuePresentKHR` with per-device dispatch, per-swapchain-image present semaphores, screenshot semaphore chaining, and deferred buffer teardown on timeout.
  - **DirectX 11 / Headless:** Not hooked (`context.Game.Overlay.IsAvailable == false`). Always check `IsAvailable` and fall back to native `.ui` (`IUiService`) or chat when supporting DX11 players or headless tests.

| Use Case | Recommended UI Surface |
|---|---|
| In-world PoE-styled panels, inventory/stash slot buttons, stock tooltip augmentation | Native `.ui` via [`IUiService` / `IScreensService`](ui-and-screens.md) (works on DX11, DX12, Vulkan) |
| Rich developer dashboards, multi-column data tables, real-time graphs, minimap/interactive canvases, mod settings/tools | **Dear ImGui + ImPlot Overlay (`IOverlayService`)** (DX12 & Vulkan) |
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

## 3. Standalone Renderers, Always-On HUD Strips & Configuration

Use **`RegisterRenderer`** when your mod owns its own top-level overlay window or an always-visible HUD strip (`drawWhenHidden: true`), and configure host-level toggle/snapshot keys or scaling via **`SetConfig`**:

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

// Always-visible click-through HUD strip (renders even while main overlay is hidden):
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

### Tables, Interactive Canvases & Dynamic RGBA32 Textures

- **Structured Data Tables:** Pair `BeginTable(id, columns, OverlayTableFlags.DataTable)` with `TableSetupColumn`, `TableSetupScrollFreeze`, `TableHeadersRow`, `TableNextRow`, `TableNextColumn` / `TableSetColumnIndex`, and `EndTable`.
- **Interactive Clipped Canvases:** `OverlayCanvasInput input = ui.BeginCanvas("minimap", 280f, 280f, OverlayColors.CanvasBg)` returns coalesced mouse coordinates, drag deltas, wheel ticks, and left/right clicks (`CanvasImage`, `CanvasLine`, `CanvasRect`, `CanvasCircle`, `CanvasTriangle`, `CanvasText`, `EndCanvas`).
- **Dynamic GPU Textures:** Upload or update RGBA32 textures (`width * height * 4` bytes, up to `4096×4096`) via `CreateOrUpdateTexture(...)` and release them with `DestroyTexture(...)` on unload. *(In `1.5.0`, the global dynamic texture pool holds up to `128` active textures.)*
- **Input & Hotkey Routing:** Subscribe to `VisibilityChanged`, `SnapshotRequested`, `ShortcutPressed` (`Ctrl+P` CommandPalette, `Ctrl+F` FocusFilter, `Ctrl+PgUp`/`Ctrl+PgDn` tab cycle, `Escape`), `PassthroughHotkeyPressed`, and `HotkeyCaptured`. Call `ui.SetPassthroughHotkeys(...)` or `ui.SetHotkeyCapture(true)` during a frame for live hotkey rebinding.

---

## 4. Opt-In Loopback Playtest Control Server (`LECE_CTL_PORT`)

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
- Requires `Content-Type: application/json` on `POST` requests (`415 Unsupported Media Type`), capped at `16 KiB` headers / `1 MiB` body and `8` concurrent connections.
- All game-state reads and mod action invocations are marshaled onto the game thread with a 5 s timeout (`503 game_thread_timeout`).

### HTTP Endpoints

| Method & Path | Description |
|---|---|
| `GET /health` | SDK/build version, active overlay backend, visibility, display size/scale, FPS, frame count, loaded mod count, handshake status. |
| `GET /state` | Game-thread snapshot of overlay state, current area (`AreaInfo`), local player position, and Life/Mana/Energy Shield pools (incl. reservations). |
| `GET /stats` | Sorted local player `StatsComponent` ID/value pairs. |
| `GET /entities` | Up to `256` live `EntityManager` snapshots (`id`, `path`, `kind`, grid coordinates, HP). |
| `GET /panels` | Current `PreGameScreen`, active `GamePanel` bitmask, and overlay visibility. |
| `GET /tabs` | All registered Mod-Tab Hub descriptors (`id`, `label`, `group`, `order`, `ownerModId`). |
| `GET /logs?limit=200` | Unified native (`2048`-entry ring) + managed (`4096`-entry ring) recent log entries. |
| `GET /results`, `/packets`, `/drift` | Delegates to registered mod control actions named `"results"`, `"packets"`, `"drift"`. |
| `POST /overlay` | Controls overlay visibility (`{"visible":true}` / `{"toggle":true}`), scale (`{"scale":1.25}`), or delegates `{"page":"..."}` to the `"navigate"` control action. |
| `POST /cmd` | Delegates `{"command":"..."}` to a registered `"cmd"` control action, or falls back to sending a slash command via client chat. |
| `POST /input` | Sends synthetic Win32 input (`kind`: `keydown`, `keyup`, `keypress`, `char`, `mousemove`, `mousedown`, `mouseup`, `mouseclick`, `wheel`; optional `code`, `x`, `y`, `delta`). |
| `POST /window` | Adjusts the client window (`mode`: `restore`, `windowed`, `fullscreen`, `focus`; optional `width`, `height`). |
| `POST /screenshot` | Captures a backbuffer PNG (`{"includeOverlay":true,"timeoutMs":3000}`). Returns base64 PNG inline, or writes to `<tokenDir>/screenshots/<name>.png` when `"path":"shot.png"` is supplied (flat `.png` filename only; path traversal and symlinks/reparse points are rejected). |
| `POST /wait` | Polls up to `timeoutMs` (`50..60000`) for `condition`: `in_game`, `area`, `mod_loaded`, `overlay_ready`, `overlay_visible`, `overlay_hidden`, `handshake` (with optional `value`). |
| `POST /action/<name>` | Invokes any mod-registered control action (`IOverlayService.RegisterControlAction`). |

### Registering a Custom Mod Control Action

```csharp
context.TrackDisposable(context.Game.Overlay.RegisterControlAction("my-mod.ping", reqJson =>
    """{"ok":true,"mod":"my-mod"}"""));
```

Call it from a playtest script:

```bash
TOKEN=$(cat /path/to/host/lece-ctl-47812.token)
curl -sf \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{}' \
  http://127.0.0.1:47812/action/my-mod.ping
```

---

## Related API Reference

- [`IOverlayService`, `IOverlayDraw`, `OverlayState`, `OverlayConfig`, `OverlayTabDescriptor`, `OverlayColors`, `OverlayCanvasInput`, `OverlayLogEntry`](../api/sdk-net-files-raw-extend.md)
- [Capabilities & Limits](capabilities-and-limits.md)
- [Testing & Live Proton Verification](testing-and-proton.md)
