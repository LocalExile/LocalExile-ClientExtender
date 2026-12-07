# DualMod.OverlayWorkbench — LECE 1.6.0 Overlay Showcase

Official end-to-end showcase mod demonstrating the **LECE 1.6.0 Dear ImGui + ImPlot overlay API**:

- **Mod-Tab Hub Integration (`IOverlayService.RegisterTab`)**: Contributes the `Overlay Workbench` tab to the shared hub with a working window `BeginMenuBar` / `BeginMenu` / `MenuItem` bar.
- **Click-Through World-Space `BackgroundDrawList` Markers (`BeginScreenDraw`)**: Projects live world entities and pinned points of interest via `ICameraService.TryWorldToScreen` and renders rounded labels (`DrawRect`), circles (`DrawCircle`), pointer lines (`DrawLine`), scaled text (`DrawText`), and `.dds` icons (`DrawImage`) with zero input capture even while the main overlay is hidden.
- **Interactive Always-On Mini HUD (`drawWhenHidden: true`)**: Renders a compact floating FPS/telemetry HUD window that remains clickable when hovered without stealing clicks outside its bounds, plus per-renderer `SetPassthroughHotkeys` (`F9` toggle) that aggregates cleanly alongside other mods.
- **Expanded ImPlot Charts**: Multi-axis `BeginPlot` with typed `OverlayPlotFlags.Crosshairs`, primary `Y1` frame-time `PlotLine` (configurable `fillAlpha` + markers), secondary `Y2` `PlotBars` DPS bars, `PlotHistogram` distribution mode, `PlotHorizontalLine` / `PlotVerticalLine`, `PlotAnnotation`, and `IsPlotHovered` / `GetPlotMousePos`.
- **Pure-C# Game `.dds` Icon Loading**: Loads stock `Art/2DArt/BuffIcons/Onslaught.dds` via `IOverlayService.LoadGameTexture` (with caching & `TryGetTextureSize`), falling back seamlessly to a procedural RGBA8 DDS decoded via `CreateTextureFromDds`.
- **Sortable, Virtualized Tables + Context Menus + Drag & Drop**: Combines `OverlayTableFlags.Sortable | SortMulti | Hideable`, `TableGetSortSpecs`, `BeginListClipper` / `EndListClipper`, `SelectableEx` (left / right / double click), `BeginPopupContextItem` / `BeginPopupContextWindow`, and `BeginDragDropSource` / `BeginDragDropTarget` row reordering.
- **Mod-Namespaced Control Action**: Exposes `POST /action/overlayworkbench/status` via `RegisterControlAction("overlayworkbench", "status", ...)` using zero-reflection `Utf8JsonWriter` so the client assembly unloads cleanly from a collectible `AssemblyLoadContext`.

## Build & Test

```bash
dotnet test examples/DualMod.OverlayWorkbench/Tests/DualMod.OverlayWorkbench.Tests.csproj -c Release
```
