# Custom Drawn UI Controls (`ICustomUiDrawable`)

`ICustomUiDrawable` is an **optional** hybrid escape hatch for mod-defined native `.ui` controls that need rich vector drawing (gauges, plots, bars, custom icons, procedural art) without giving up native layout. The `.ui` control stays a stock `Frame` with host-measured `Rect`, visibility, and control-tree placement; LECE renders its leaf content each frame through the existing Dear ImGui foreground screen draw list (`IOverlayService` / `IOverlayDraw`).

Sprite/native styling remains the default: controls that implement only `ICustomUiControl` are unchanged and do not need `OnDraw`. Prefer native controls and `Picture`/sprite styling for ordinary widgets, and use `ICustomUiDrawable` only where native primitives cannot express the visual.

## Requirements & Lifecycle

- **Overlay backend:** Rendering requires LECE's DX12 or Vulkan Dear ImGui overlay (`IOverlayService.IsAvailable`). When the overlay is unavailable or hidden, drawing is a no-op. If your mod must support the DX11 fallback path, keep a native/sprite presentation and only use `ICustomUiDrawable` when the overlay is available.
- **Callbacks:** `OnFrame(deltaSeconds)` still updates state once per game frame; `OnDraw(IUiDrawContext)` runs afterwards on the game thread each frame while the owning window is open, the control and its ancestors/window are visible, the overlay is initialized, and the control's native rect is non-zero and finite. Closed windows/reloads call `OnDestroy()`.
- **Input:** Screen-draw primitives are click-through and never capture mouse or keyboard input. Put interactive hit targets on native controls (buttons, etc.) or use `IInputService`/hover APIs; `OnDraw` is for rendering only.
- **Registration:** Register the control before `Ui.Load(...)` with `Ui.RegisterControl<T>("MyGauge")` or `Ui.RegisterControl("MyGauge", factory)`, and declare the type name in `mod.json` (`"customControls": ["MyGauge"]`). `UiControls.Register(...)` also preserves the drawable interface. Always run `UiLayoutLinter` on your `.ui` files.

## Coordinates, Colors & Text

- `IUiDrawContext` coordinates are in Path of Exile's **1600-high virtual UI units**, **relative to the custom control's top-left** (`Rect.X`, `Rect.Y`). `Width` and `Height` are the control's virtual dimensions in the same units.
- The host maps virtual points to client pixels using `CameraState.TryVirtualUiToClientPixels`, then client pixels to swapchain pixels using `CameraState.TryClientPixelsToSwapchain` and the overlay `DisplayWidth`/`DisplayHeight`. Thickness, radius, and rounding values are scaled the same way. If the camera viewport is unavailable (for example pre-game menus), the host falls back to mapping the 1600-high virtual space directly onto the overlay display height.
- `UiScale` is the client-pixel size of one virtual unit (`ViewportHeight / 1600`, e.g. `0.45` at 720p).
- Colors are packed **ABGR** (`0xAABBGGRR`, Dear ImGui `ImU32`) and pass through unchanged to the overlay: use `OverlayColors` / `OverlayColors.Rgba(r, g, b, a)` (for example `OverlayColors.Gold`). They are the same values accepted by `IOverlayDraw`.
- `DrawText(x, y, abgr, text, fontSizeVirtual = 33f)` approximates PoE typography with the overlay's built-in 13px ImGui font: `fontScale = fontSizeVirtual * swapchainPixelScale / 13`. For pixel-exact game fonts use native `Label` controls.
- `DrawImage` accepts a handle from `IOverlayService.CreateOrUpdateTexture` / `LoadGameTexture` / `CreateTextureFromPng` / `CreateTextureFromDds`; the default tint is opaque white (`0xFFFFFFFF`) and UVs default to `0..1`.

## Example

`.ui` layout:

```text
<DEFINITIONS>
begin Frame
    id = my_panel;
    begin MyGauge
        id = harvest_gauge;
        progress = 0.65;
    end
end
```

C# custom drawable control:

```csharp
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

public sealed class GaugeControl : ICustomUiDrawable
{
    private IUiControl? _host;
    private float _progress = 0.5f;
    private OverlayTextureHandle _icon;

    public string ControlTypeName => "MyGauge";

    public void OnInitialize(IUiControl hostControl)
    {
        _host = hostControl;
        // Example: upload a dynamic texture once and draw it in OnDraw.
        // _icon = services.Overlay.CreateOrUpdateTexture(32, 32, rgba32Bytes);
    }

    public void OnPropertyChanged(string propertyName, string value)
    {
        if (propertyName == "progress" && float.TryParse(value, out float p))
            _progress = Math.Clamp(p, 0f, 1f);
    }

    public void OnFrame(float deltaSeconds) { }

    public void OnDraw(IUiDrawContext ctx)
    {
        float w = ctx.Width;
        float h = ctx.Height;

        // Rounded background, inset progress bar, fill line, label and optional image.
        ctx.DrawRect(0f, 0f, w, h, OverlayColors.Rgba(24, 28, 36, 220), filled: true, rounding: 8f);
        ctx.DrawRect(8f, 8f, w - 8f, h - 8f, OverlayColors.Gold, filled: false, thickness: 2f, rounding: 6f);
        ctx.DrawRect(12f, h * 0.55f, 12f + (w - 24f) * _progress, h * 0.8f, OverlayColors.Ok, filled: true, rounding: 3f);
        ctx.DrawLine(12f, h * 0.5f, w - 12f, h * 0.5f, OverlayColors.Muted, thickness: 2f);
        ctx.DrawText(12f, 10f, OverlayColors.Text, $"{_progress * 100f:0}%", fontSizeVirtual: 33f);

        if (_icon.IsValid)
            ctx.DrawImage(_icon, w - 44f, 8f, w - 12f, 40f, OverlayColors.Gold);
    }

    public void OnDestroy() => _host = null;
}
```

Registration in `IClientMod.Load(IClientContext context)`:

```csharp
context.TrackDisposable(context.Game.Ui.RegisterControl<GaugeControl>("MyGauge"));
```

The matching native control keeps its `.ui` layout sizing and visibility; if the window is hidden/closed, its rect becomes empty, or the overlay is unavailable, `OnDraw` is skipped automatically.
