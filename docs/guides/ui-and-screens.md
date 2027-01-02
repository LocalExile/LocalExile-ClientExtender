# UI, Controls, Stock Screens & HUD Toasts

Author native Path of Exile 3.29 `.ui` windows, bind typed controls, attach conflict-free buttons and checkboxes to stock game screens, traverse native UI trees, and display queued HUD toasts.

[← Documentation Home](../README.md) · [UI & Screens API Reference](../api/sdk-ui-screens.md) · [Capabilities & Limits](capabilities-and-limits.md)

---

## 1. Authoring Valid 3.29.3d `.ui` Layouts

Always lint every `.ui` file with `UiLayoutLinter.Lint(...)` before testing in-game (see [Capabilities & Limits — `.ui` Parser Crash Traps](capabilities-and-limits.md#9-slab-pool-control-destroy-and-ui-parser-crash-traps) for `UI002`, `UI006`, `UI008`, `UI010`, `UI013`, and `UI016`).

```text
// Leading comment required before <DEFINITIONS> (avoids UI002 parser error)
<DEFINITIONS>

const $w = 720;

begin Frame
	id = my_panel_window;
	aspect_mode = scaley;
	size = $w, 420;
	float = centre;
	y = 240;
	visible = true;
	mouse_enabled = true;
	propagate_properties = false;
	background = "Art/2DArt/UIImages/Common/Background1", tile;

	begin StackLayout
		id = body;
		auto_size = true, true;
		margin = 24, 20, 24, 20;
		float = centre;

		begin Label
			id = status_label;
			font = Fonts.NormalSC;
			foreground_colour = Colours.White;
			text = "Ready";
		end

		begin Picture
			id = header_divider;
			float = centre;
			source = "Art/2DArt/UIImages/InGame/Divider";
			size = 520, 8;
		end

		// Use a spacer Frame instead of margin on Picture inside StackLayout (avoids UI008 hang!)
		begin Frame
			id = divider_spacer;
			size = 10, 12;
		end

		begin TextBox
			id = amount_box;
			size = 240, 44;
			font = Fonts[ "TextBox" ].Normal;
			caret_colour = Colours.White;
			text = "10";
		end

		begin CheckBox
			id = auto_check;
			size = 420, 40;
			font = Fonts.NormalSC;
			text_side = right;
			text = "Enable Auto Mode";
		end

		begin Button
			id = apply_button;
			size = 220, 44;
			text = "Apply";
		end
	end
end
```

### Layout & Encoding Checklist

- **Encoding:** UTF-16LE with BOM (`0xFF 0xFE`) + CRLF (`\r\n`).
- **Coordinate Space:** Virtual `1600`-high screen coordinate space (scaled dynamically to actual resolution, e.g., `0.45×` at 720p).
- **Content Sizing:** Windows auto-size to content; explicit root sizes may be overridden by child `StackLayout` bounds.
- **Explicit Unique IDs:** Give every ancestor `Frame`/`StackLayout` and every sibling control an explicit unique `id` (`UI016`).

### Custom UI Fonts (`nativeClient.uiFonts`)

Path of Exile 3.29 loads UI fonts from `Metadata/UI/UISettings.xml`. A mod can add a `.ttf`/`.otf` through its normal client payload and declare a named `Fonts.<id>` reference in `mod.json`; Waypoint merges it into `.merged-cache/Metadata/UI/UISettings.xml` and the game renders it through its own font renderer and scaling (no renderer hooks or stock file replacement).

```json
"nativeClient": {
  "uiFonts": [
    {
      "id": "MyModDisplay",
      "typeface": "MyMod Display",
      "file": "Art/2DArt/Fonts/Mods/my-mod/MyModDisplay.ttf",
      "size": 33,
      "style": "bold",
      "bold": true,
      "italic": false,
      "typefaceId": "MyModDisplayInstalled"
    }
  ]
}
```

- **Where the font file goes:** ship it inside the payload (default `client/`) under a namespaced path matching the mod id, e.g. `client/Art/2DArt/Fonts/Mods/my-mod/MyModDisplay.ttf`. The `file` value is the virtual path relative to the payload (`Art/2DArt/Fonts/Mods/my-mod/MyModDisplay.ttf`), must be `.ttf` or `.otf`, and must contain a `Mods/<mod-id>/` segment. The font remains an opaque binary overlay in the mod's `files/`/bundle; Waypoint never edits stock `Client/` files.
- **Fields:** `id` (ASCII identifier, no XML-breaking characters) becomes both `<Font id="...">` and `Fonts.<id>`; `typeface` is the font family name written to `<InstalledFont typeface="...">` and `<Font typeface="...">`; `size` is `1..512` (default `33`); `style` is optional (`""`, `"bold"`, or `"italic"`, written on `<InstalledFont style="...">`); optional `bold`/`italic` booleans write `bold="true"`/`italic="true"` on `<Font>`; optional `typefaceId` sets the `<InstalledFont id="...">` (defaults to `id`). Add multiple flat entries for regular/bold/italic variants; ids and installed `typefaceId`s must be unique within a mod and across mods (`FNT001`–`FNT005`, cross-mod `CNF012`).
- **Using it in `.ui`:** reference the declared id as `font = Fonts.MyModDisplay;` (the linter also accepts stock nested-scope forms such as `Fonts[ "TextBox" ].Normal`) and optionally override inline with the stock `font_size`, `font_bold`, and `font_italic` properties:

```text
begin Label
	id = my_font_label;
	font = Fonts.MyModDisplay;
	font_size = 42;
	font_bold = true;
	font_italic = false;
	text = "Rendered with MyMod Display";
end
```

- **Merge & restart:** only Waypoint applies `uiFonts` (on install, upgrade, uninstall, or `RebuildMergedCache`). It inserts deterministic `<InstalledFont .../>` and `<Font .../>` entries inside the root `<Props id="PathOfExile">` of stock `UISettings.xml` (UTF-16LE BOM + CRLF, declaration/comments preserved). The host mounts `.merged-cache/` before game UI loads, so **restart the game** after installing, changing, or removing a font mod. A mod copied into `Mods/` by hand is not merged until Waypoint rebuilds the cache, and rebuilding fails with a clear `InvalidDataException` if stock `Metadata/UI/UISettings.xml` is unavailable. `UiLayoutLinter.Lint(..., knownFontIds: ...)` (used automatically during package validation) checks custom `Fonts.*` references (`UI025` warning if unknown) while accepting stock PoE font names.
- **Runtime labels and controls:** labels created with `IUiService.CreateLabel` (and other runtime controls) automatically receive the native default `Fonts.Normal` style after attach, so their text renders immediately. Use `IUiControl.SetFont` / `SetFontSize` to bind any stock or custom `uiFonts` face and size on a live control:

```csharp
ILabel title = context.Game.Ui.CreateLabel(panel.Content, "Rendered with MyMod Display", "runtime_title");
title.SetFont("Fonts.MyModDisplay", 42f);
title.SetForegroundColorRgba(0xF0D08CFFu);
title.SetFontSize(30f); // resize later without changing the face
```

See [Runtime Font Binding](ui-styling.md#runtime-font-binding-iuicontrolsetfont--setfontsize).

- **Rich text, runtime colours, alignment & measurement:** one label can mix colours/styles with `UiTextRun` + `UiRichText.Format` (`SetRuns`), `SetBackgroundColorRgba`/`SetBorderColorRgba` restyle rows/tabs/switches at runtime, `SetButtonImage` swaps Button/ImageButton normal/hover/pressed textures, `SetTextAlign` aligns runtime Labels, and `MeasureText` returns native layout width/height for aligned tags and columns. See [UI Styling Guide](ui-styling.md).
- **TextBox vtable compatibility:** live `ITextBox.Text` reads/writes and `TextChanged`/`Submitted` subscriptions accept both the stock TextBox vtable and the adjacent `.ui` TextBox-family vtable (`ui.vtable_textbox_alt`, 3.29.3d `+0x30321C0`) instead of rejecting `.ui`-loaded boxes.

---

## 2. Loading Windows, Typed Controls & Clipboard (`IUiService`)

```csharp
using LocalExile.Client.Sdk.Engine;

IUiWindow window = context.Game.Ui.Load("Metadata/UI/Mods/Feature/Panel.ui", "my_panel");
window.Closed += () => context.Logger.Info("Window closed.");
context.TrackDisposable(window);

var statusLabel = window.Require<ILabel>("status_label");
var amountBox   = window.Require<ITextBox>("amount_box");
var autoCheck   = window.Require<ICheckBox>("auto_check");
var applyButton = window.Require<IButton>("apply_button");

amountBox.MaxLength = 16; // Live native TextBox (+0x338) with clamp sync
applyButton.Clicked += () =>
{
    statusLabel.Text = $"Applied: {amountBox.Text} (auto={autoCheck.IsChecked})";
    context.Net.Send(new ApplyRequest(amountBox.Text, autoCheck.IsChecked));
};

amountBox.TextChanged += text => statusLabel.SetProperty("draft", text);
amountBox.Submitted += text => statusLabel.Text = $"Submitted: {text}";
autoCheck.CheckedChanged += isChecked => statusLabel.SetProperty("auto_enabled", isChecked.ToString());

// Geometry, enable state (Control::SetEnabled bit 13 0x2000), foreground color (1.6.0), indexed child reparenting, and Win32 CF_UNICODETEXT clipboard:
UiRect rect = applyButton.Rect;
applyButton.SetSize(220f, 44f);
if (!applyButton.MoveTo(rect.X, rect.Y + 4f)) // Rect units; SetPosition is relative to where the layout puts the control
{
    // The control did not land where asked (e.g. a layout overwrote its position).
}
applyButton.IsEnabled = true;
statusLabel.SetForegroundColorRgba(0x88CCFFFFu); // 1.6.0 native ILabel foreground color setter
// 1.6.0: WrapControl vtable dispatch (UiControlKind incl. ScrollBar/FlowLayout/ItemPopup/TooltipBubble/WorldItemLabel),
// native Control.Text getter, and IUiControl.AddChild(child, index) reparenting!

IUiControl? uiRoot = context.Game.Ui.GetRootControl();
if (uiRoot is not null)
{
    IUiWindow childWin = context.Game.Ui.CreateWindowInto(uiRoot, "Metadata/UI/Mods/Feature/Badge.ui", "my_badge");
    context.TrackDisposable(childWin);
}

IClipboardService clipboard = context.Game.Clipboard;
clipboard.SetText(amountBox.Text);
string? pasted = clipboard.GetText();
```

### Verified 3.29.3d Dynamic UI Behavior

- **Mixed-case vs. SmallCaps (`Button.Text` vs. `Label.Text`):** `Button::SetText` (`+0x3f8` slot 2) updates the button's internal child `Label` (`+0x408`) and lowercases ASCII for PoE's centered SmallCaps button font. For mixed-case, left-aligned dynamic rows (such as Recombinator-style affix pickers in `DualMod.SiphonOrb`), pair a `Button` (`Select` / `Selected`) with an explicit child `Label` (`Fonts.Normal`, `text_align = MiddleLeft`) inside a named row `Frame`.
- **Dynamic Row Visibility:** Setting `rowFrame.Visible = false` invokes `Control::SetVisible` (`0x1418b0a30`), hiding the row, clearing hover/focus/capture on descendants, collapsing the row inside `StackLayout`, and blocking clicks on hidden child buttons.
- **Window Lifecycle & Clean Reopen:** Guard window access with `_window is { IsOpen: true }` and clear stale references in `_window.Closed`. Closing and reopening a `.ui` window reuses the native handle cleanly (resyncing initial visibility/text and replacing per-button click slots with zero duplicate-ID crashes and zero leaked handlers).
- **Positions (`SetPosition` vs. `MoveTo`):** `Rect` is the control's top-left corner on screen in UI units (1600 high). `SetPosition` is taken relative to where the parent's layout puts the control, and a window loaded at the root is centred by the game, so `SetPosition(0, 0)` leaves it in the middle of the screen. `MoveTo(x, y)` puts the `Rect` corner at `(x, y)` whatever `SetPosition` is relative to (it measures the offset with `SetPosition(0, 0)`, `UpdateLayout()` and a `Rect` read) and returns `false` when the control did not land there right after the move (on 3.29.3d a `StackLayout` child does land and stays). Call it after `SetSize`, since a root window's offset depends on its size.
- **Windows Inside the HUD:** The game frees the whole `InGameUI` when you go back to character select and play again. Windows you created with `CreateWindowInto` under it (any depth, with or without an id) are closed by the host without any native call: their handles are dropped as soon as the host sees the change (at the start of each frame before timers and key handlers run, before work queued with `RunOnGameThread` from another thread, before `AreaEntered` handlers, and before any `IUiService` window call), then on the next frame `IsOpen` turns false, `Closed` fires and the id is free again. After that, `context.Game.Screens.HudChanged` fires with the old and new `InGameUI` handles (new is `0` while you are out of the game). Create your HUD windows again from `HudChanged` (when `NewHud != 0`) or on the next `AreaEntered`. A zone change keeps the same `InGameUI` (checked on game version 3.29.3d), so HUD windows survive it. Only the place `CreateWindowInto` put a window counts: a window you move under the HUD later with a native `AddChild` is not tracked.
- **Slab-Pool Safety:** Native child destruction uses `Control::ReleaseOrDestroy` (`0x18b6810`) for slab-pooled controls (`[control+0x08] != 0`) and validates `ui.vtable_textbox` / `ui.vtable_checkbox` before typed control calls.

---

## 3. Stock-Tree Traversal & Custom Controls

### Traversing Live Stock UI Trees

`context.Game.Ui.GetRootControl()` returns the native root control wrapper. Calling `.Find("...")` or enumerating `.Children` walks live native child vectors (`Control + 0xb8`) across stock PoE screens (`InGameUI`, `InventoryPanel`, `StashPanel`, `LeagueOverlay`, etc.):

```csharp
IUiControl? root = context.Game.Ui.GetRootControl();
IUiControl? searchBox = root?.Find("stash_search_box");
if (searchBox is not null)
{
    context.Logger.Debug($"Found native control at {searchBox.Rect}");
}
```

### Registering a Custom UI Control (`ICustomUiControl` — Live Native `1.1.0`)

Declare the control name in `mod.json` (`"customControls": ["GrowthGauge"]`), then register it before calling `Ui.Load(...)`. In **`1.1.0`** (C ABI `0.5.0`), `IUiControlRegistry` registers natively into PoE's 47-control `g_uiControlFactoryMap` (`0x14475e990`), intercepts custom `key = value;` properties via `ui.parser_parse_property` (`0x1872270`), drives `OnFrame` on the game thread, and cleans up via `ui.control_release_or_destroy` (`0x18b6810`) before slab teardown (using an exact 7-slot MSVC `std::_Func_base` vtable `[3]=_Type/[4]=_Delete_this/[5]=_Get/[6]=dtor`):

```csharp
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;

public sealed class GrowthGauge : ICustomUiControl
{
    private IUiControl? _host;
    private float _target, _rendered;

    public string ControlTypeName => "GrowthGauge";

    public void OnInitialize(IUiControl hostControl) => _host = hostControl;

    public void OnPropertyChanged(string propertyName, string value)
    {
        if (propertyName == "progress" && float.TryParse(value, out float p))
            _target = Math.Clamp(p, 0f, 1f);
    }

    public void OnFrame(float deltaSeconds)
    {
        _rendered += (_target - _rendered) * Math.Min(1f, deltaSeconds * 6f);
        _host?.SetProperty("rendered_progress", _rendered.ToString("0.00"));
    }

    public void OnDestroy() => _host = null;
}

// Inside IClientMod.Load(IClientContext context):
context.TrackDisposable(context.Game.Ui.RegisterControl<GrowthGauge>("GrowthGauge"));
```

For rich hybrid vector rendering inside a native custom control (optional; requires the DX12/Vulkan overlay), implement `ICustomUiDrawable` and draw with `IUiDrawContext` in `OnDraw` — see [Custom Drawn UI Controls](ui-custom-draw.md). Sprite/native styling remains the default; existing `ICustomUiControl` implementations are unchanged.

---

## 3.5 Dynamic Rich Controls, `IUiItemGrid`, `ITooltipService` & `IStashAffinityService` (`1.1.0`)

Phase 4 (`SdkVersion 1.1.0`, C ABI `0.5.0`) adds programmatic slab-pooled control construction, composite item grids, stock & custom tooltips, and custom Ctrl+Click stash affinity routing (demonstrated end-to-end in `examples/DualMod.IdolsAndGearVault/`):

### Programmatic Rich Controls (`IUiService.Create*`)

All controls created via `CreateControl` / `CreateFrame` / `CreateLabel` / `CreateButton` / `CreatePicture` / `CreateScrollableFrame` / `CreateTabContainer` / `CreateComboBox` / `CreateListBox` are allocated from PoE's slab pool so `Destroy()` releases them safely through `Control::ReleaseOrDestroy` (`0x18b6810`):

```csharp
ITabContainer tabs = context.Game.Ui.CreateTabContainer(body, "vault_tabs");
IUiControl boardTab = tabs.AddTab("Idol Board (32 Cells)");
IUiControl gearTab  = tabs.AddTab("Gear Vault Affinity");
tabs.ActiveTabChanged += idx => context.Logger.Info($"Active tab: {idx}");

IComboBox classPicker = context.Game.Ui.CreateComboBox(gearTab, "gear_class");
classPicker.AddItem("Helmets");
classPicker.AddItem("Body Armours");
classPicker.SelectionChanged += idx => context.Logger.Info($"Selected class: {classPicker.SelectedText}");

IScrollableFrame scroll = context.Game.Ui.CreateScrollableFrame(gearTab, "rules_scroll");
IListBox list = context.Game.Ui.CreateListBox(scroll.ContentContainer, "rules_list");
ILabel row = context.Game.Ui.CreateLabel(list, "Helmets -> Stash Tab 12", "rule_row_0");
list.AddItem(row, userData: 12);
```

`IComboBox.IsDropDownOpen` tells whether the combo box's list is open right now, so a mod no longer has to guess it from clicks. The game closes the list when an item is picked, when the combo box is clicked again, and on a click elsewhere. It reads `false` for a combo box without a native control, on hosts older than the property, and when the native shim is older than the host.

`IComboBox.CloseDropDown()` closes an open list from code (for example when the mod's window hides or a hotkey acts on the selection), the same way a click elsewhere does: the combo box loses the UI focus. It returns `true` when the list was open and is now closed. The game commits the highlighted item as it closes, so `SelectionChanged` can be raised inside the call, and afterwards no control has the UI focus. `IComboBox.DropDownHeight` reads or sets the list height in the same virtual units as the `.ui` `drop_height` property (default 100), so a combo box made with `CreateComboBox` can get a taller list too; set it while the list is closed.

### Composite Item Grids (`IUiItemGrid`) — Wishlist #13

`IUiItemGrid` composes native `Frame`/`Picture`/`Label`/`Button` controls with zero server `InventorySet` coupling, multi-cell `(Width, Height)` footprints (`1×1`, `1×2`, `2×1`, `2×2`, `1×3`, `3×1`), occupancy validation, click/right-click/Ctrl+click/hover events, and automatic hover tooltips:

```csharp
IUiItemGrid grid = context.Game.Ui.CreateItemGrid(
    boardTab,
    new UiItemGridOptions(Columns: 6, Rows: 6, CellSize: 48f, CellPadding: 2f, ShowTooltipsOnHover: true),
    id: "idol_board");
context.TrackDisposable(grid);

// Place a 2x2 Idol at (1, 1) with hover tooltip lines:
grid.PlaceItem(new UiGridItem(
    ItemId: "idol-01",
    Col: 1, Row: 1, Width: 2, Height: 2,
    Rarity: ItemRarity.Rare,
    Title: "Major Idol of Harvesting",
    TooltipLines: [new TooltipLine("+12% chance for Sacred Grove", Color: "rgb(136,136,255)")]));

grid.CellClicked += e => context.Logger.Info($"Clicked ({e.Col},{e.Row}): {e.Item?.Title ?? "empty"}");

// 1.6.0: Blocked cells, in-place UpdateItem, drag-and-drop events, and fixed client-px -> 1600p virtual UI hit-testing:
grid.SetCellBlocked(0, 0, blocked: true);
grid.UpdateItem(updatedItem);
grid.DragStarted += e => context.Logger.Debug($"Drag started from ({e.Col},{e.Row})");
grid.ItemDropped += e => context.Logger.Debug($"Dropped onto ({e.TargetCol},{e.TargetRow})");
```

### Stock Item Tooltip Augmentation & Anchored Tooltips (`ITooltipService`)

`context.Game.Tooltips` hooks `ui.item_popup_rebuild` (`0x16bda90`, POST) to append, prepend, or replace (`TooltipAugmentMode.Append | Prepend | Replace`) styled lines and rarity-matched separators on stock hovered item tooltips for **all item rarities** — including Normal (white) maps and items whose tooltip body has no stock mod sections, as well as currency-use rebuilds and Alt-held Advanced Mod Descriptions. `ItemTooltipContext.Item` carries the resolved `InventoryId`, `ItemId`, `GridX`, `GridY`, and `ControlHandle` (resolved via `ItemPopup`'s `Inventory*` / `InstanceClient` `InventoryManager`s + `UIManager` fallback, even while the cursor holds currency), and `TooltipLine.Color` expressions (`rgb(...)`, `argb(...)`, `#RRGGBB`, `Colours.*`) automatically fall back to packed RGBA when `RgbaColor == 0`.

When asynchronous mod/server data arrives while a tooltip is already visible, call `context.Game.Tooltips.InvalidateHoveredItemTooltip()` (thread-safe; marshals to the game thread when called off-thread) to mark the active primary/comparison `ItemPopup`(s) dirty so PoE rebuilds them on the next frame. `ITooltipService` also renders NativeMods-owned custom anchored tooltips (`ShowTooltip` / `HideTooltip` / `AttachTooltip` with text wrapping, screen-edge clamping, and background/border/line colors). `ShowTooltip` takes the tooltip's top-left corner in UI units, the units of `IUiControl.Rect`; `AttachTooltip` puts it 8 units right of the control (left of it when there is no room on the right), level with its top. The overlay is 580 units wide; lines wrap at words by estimated text width (an estimate errs wide, so a row can end a little early) and a title too wide is shortened with "...":

```csharp
context.TrackDisposable(context.Game.Tooltips.RegisterItemTooltipAugmenter(ctx =>
{
    if (ctx.Item.ItemClassId == 98 && _scarabs.TryGetValue((ctx.Item.InventoryId, ctx.Item.ItemId), out string? text))
        return [TooltipSection.SingleLine(text, color: "rgb(136, 136, 255)")];

    if (!ctx.IsAltHeld)
        return [];

    return [TooltipSection.SingleLine("[Affix Tags: Life, Resistance] · Tier Summary", rgbaColor: 0x88CCFFFFu)];
}));

// Force a rebuild after server data updates for a currently hovered item:
context.Game.Tooltips.InvalidateHoveredItemTooltip();

context.TrackDisposable(context.Game.Tooltips.AttachTooltip(row, () =>
    TooltipContent.FromLines("Gear Vault Route", [new TooltipLine("Ctrl+Click routes Helmets to Tab 12")])));
```

### Custom Ctrl+Click Stash Affinity Routing (`IStashAffinityService`) — Wishlist #14

`context.Game.StashAffinity` hooks `ui.stash_get_affinity_targets` (`0xa83460`) and `items.compute_affinity_bitset` (`0x1589b20`), letting mods route Ctrl+Clicked items directly to **any arbitrary stash tab index** in `C→S 0x00E1` (bypassing the stock `0..21` `StashTabAffinityId` cap) or map custom items into stock affinity bits:

```csharp
context.TrackDisposable(context.Game.StashAffinity.RegisterRoute(
    id: "idolsvault.helmets",
    router: ctx => string.Equals(ctx.Item.ItemClass, "Helmets", StringComparison.OrdinalIgnoreCase)
        ? new StashAffinityRoute(TabIndex: 12, ReplaceStockTargets: true)
        : null,
    priority: 10));
```

### Compact 6-Socket Rendering Polish (`1.2.0`)

Phase 5 (`SdkVersion 1.2.0`, C ABI `0.6.0`) hooks `SocketOverlay::SetCellSide` and `SocketOverlay::Rebuild` so 6-socket 1×2 / 2×2 items render cleanly with compact socket sizing instead of overflowing their item frame (auto-reset on mod unload):

```csharp
context.Game.Ui.SetCompactSocketsEnabled(true);
```

---

## 4. Stock Screens & Conflict-Free `ScreenSlot`s (`IScreensService`)

Multiple mods can attach buttons, icon buttons, panels, and toggles to the same stock PoE screen without overlapping coordinates by using the **20 managed auto-flow `ScreenSlot`s** on `context.Game.Screens`:

| `ScreenSlot` | Target Stock Screen / Anchor | Behavior |
|---|---|---|
| `InventoryToolbar` | Horizontal strip above the 12×5 main inventory grid | Auto-hides when switching to the Cosmetics (`K`) tab |
| `StashHeader` | Top header bar of `StashPanel` / `GuildStashPanel` | Visible whenever stash is open |
| `StashFooter` | Bottom footer bar of `StashPanel` (left of search box) | Visible whenever stash is open |
| `MapTabBar` | Active `MapStashPage` toolbar | Visible when a Map stash tab is selected |
| `BlightTabBar` | Active `BlightStashPage` toolbar | Visible when a Blight stash tab is selected |
| `PassiveTreeHeader` | `PassiveShellPC` header toolbar | Visible while passive tree is open |
| `AtlasTreeHeader` | `AtlasPassiveTree` header toolbar | Visible while the Atlas passive tree is open |
| `HudTopRight` | Top-right HUD overlay anchor | Auto-shifts left when right side panel, minimap, or `HudIconBar` is visible, placed via centre-offset `SlotFlowLayoutEngine.HudOffset` (`1.6.0`, `PR #15`) so 16:9 HUD widgets stay on-screen; also anchors `IToastService` |
| `HudIconBar` | Shared top-right HUD icon bar beside the minimap | Multi-mod auto-flow icon strip (5 icons/row right-aligned left of minimap, wrapping to row 2, reflowing to 2 columns left of Inventory + shifted minimap, auto-hiding on competing panels or `SuppressHudIconBar`, and automatically pushing `HudTopRight` toasts left) |
| `StashExteriorRail` | Shared vertical exterior icon rail outside `Stash` right edge | Multi-mod stacked rail with shared framed backdrop; detects expanded stash tab drawers, updates `TryGetPanelExteriorBounds(GamePanel.Stash, ...)`, and reflows with zero gaps when items toggle `Visible` |
| `InventoryExteriorRail` | Shared vertical exterior rail outside `Inventory` left edge | Visible when Inventory is open (auto-hides on Cosmetics tab) |
| `CosmeticsExteriorRail` | Shared vertical exterior rail outside `Cosmetics` (`K`) left edge | Visible when Inventory is on the Cosmetics tab |
| `CharacterSheetExteriorRail` | Shared vertical exterior rail outside `CharacterSheet` (`C`) right edge | Visible while Character Sheet is open |
| `VendorExteriorRail` | Shared vertical exterior rail outside `Vendor` / `VendorBuy` / `VendorSell` right edge | Visible while an NPC vendor window is open |
| `MapDeviceExteriorRail` | Shared vertical exterior rail outside `MapDevice` / `MapReceptacle` right edge | Visible while the Map Device is open |
| `CraftingBenchExteriorRail` | Shared vertical exterior rail outside `CraftingBench` / `DynamicCraftingBench` right edge | Visible while the Crafting Bench is open |
| `LeftPanelExteriorRail` | Shared vertical exterior rail outside generic `LeftSide` panels | Covers World Map (`U`), Social, Challenges, and other left-side panels; automatically yields when a dedicated left-panel rail owns that panel |
| `LeagueCardModes` | Mode checkbox `StackLayout` inside each `0xdc35` `LeagueCard` on `LeagueOverlay` | Auto-reinjected on every `LeagueOverlay::Fill`, equalizing widths with HC/SSF/Ruthless inside the `500×905` card budget; `IncompatibleStockModes` locks the stock modes an option cannot be combined with |
| `CreateCharacterBar` | Bottom bar on `CreateCharacterState` | Visible when `LeagueOverlay` is closed or skipped |
| `MercenaryEncounterActions` | Lower edge of `EncounterMercenaryLoadout` | Visible while `GamePanel.MercenaryEncounter` is open. The hired mercenary loadout is a separate panel. |

Panel slots use the parent's top-left corner in virtual UI units and follow changes to its rectangle. Use `ISlotAttachment.ComputedRect` for the panel-local layout and `Control.Rect` for the live screen rectangle. Raw `AttachToControl` coordinates remain native layout offsets.

For `HudIconBar` and the `*ExteriorRail` slots, prefer `RegisterSlotIconButton(...)` to register uniform painterly icon buttons (with dynamic hover tooltips and per-item `ISlotAttachment.Visible` toggling for contextual actions). Use `SuppressHudIconBar(reason)` while a custom full-screen or wide mod window is open, `TryGetSlotBounds(slot, out rect)` to inspect any occupied slot's live screen rectangle, and `TryGetPanelExteriorBounds(GamePanel.Stash, out rect)` to center dialogs cleanly against the live Stash right edge (including expanded tab drawers).

### 4.1 Extensible Multi-Mod HUD Icon Bar & Panel Exterior Rails (`1.7.0+`)

Starting in **LECE `1.7.0`**, mods no longer need to hand-roll manual HUD toolbars beside the minimap or custom exterior strips beside Stash and other stock panels. LECE owns the shared layout, viewport scaling, backdrop z-ordering, toast clearance, and panel-collision logic automatically — **any number of independent mods** can contribute buttons to the same rail without knowing about each other.

| Slot | Dock Side / Frame | Auto-Behavior & Panel Scope |
|---|---|---|
| `ScreenSlot.HudIconBar` | Top-right beside minimap (no box backdrop) | Flows up to **5 icons/row** right-aligned above the quest tracker, wraps extra mods' icons onto row 2+, reflows to **2 columns** cleanly left of Inventory + shifted minimap when Inventory alone is open, automatically shifts `HudTopRight` (`IToastService`) left so toasts never overlap, and auto-hides whenever a competing panel (Stash, Vendor, Passive Tree, Escape Menu, etc.) or `SuppressHudIconBar(...)` is active. |
| `ScreenSlot.StashExteriorRail` | Outside `Stash` right edge (shared framed backdrop) | Stacks buttons from all mods vertically inside one shared bronze-bordered backdrop mounted behind every button. Live-detects PoE's expanded stash tab-list drawer and shifts right automatically (updating `TryGetPanelExteriorBounds(GamePanel.Stash, ...)`). |
| `ScreenSlot.InventoryExteriorRail` | Outside `Inventory` left edge (shared framed backdrop) | Visible while Inventory is open; auto-hides when switching to the Cosmetics (`K`) tab and starts below the shifted corner minimap (`+440 VU`). |
| `ScreenSlot.CosmeticsExteriorRail` | Outside `Cosmetics` (`K`) left edge (shared framed backdrop) | Visible only while Inventory is on the Cosmetics tab, swapping cleanly with `InventoryExteriorRail`. |
| `ScreenSlot.CharacterSheetExteriorRail` | Outside `CharacterSheet` (`C`) right edge (shared framed backdrop) | Visible while the Character Sheet is open. |
| `ScreenSlot.VendorExteriorRail` | Outside `Vendor` / `VendorBuy` / `VendorSell` right edge (shared framed backdrop) | Visible while any NPC vendor window is open. |
| `ScreenSlot.MapDeviceExteriorRail` | Outside `MapDevice` / `MapReceptacle` right edge (shared framed backdrop) | Visible while the Hideout Map Device or Map Receptacle is open. |
| `ScreenSlot.CraftingBenchExteriorRail` | Outside `CraftingBench` / `DynamicCraftingBench` right edge (shared framed backdrop) | Visible while the Crafting Bench is open. |
| `ScreenSlot.LeftPanelExteriorRail` | Outside generic `LeftSide` right edge (shared framed backdrop) | Covers **World Map (`U`)**, Social, Challenges, and other left-side panels; automatically yields whenever a dedicated left-panel rail (`Stash`, `CharacterSheet`, `Vendor`, `MapDevice`, `CraftingBench`) owns that exact native panel handle. |
| `ScreenSlot.AtlasTreeHeader` | Inside `AtlasPassiveTree` header bar | Horizontal header toolbar matching `PassiveTreeHeader` for the Atlas Passive Tree. |

> **Example screenshots (live 3.29.3d, 1920×1080):**
>
> *Multi-mod `ScreenSlot.HudIconBar` (Loot Tools' 5 tools on row 1 + Idols' launcher wrapped cleanly onto row 2 beside the minimap, above the quest tracker):*
> ![Shared HudIconBar with multiple mods](../images/hud-icon-bar.png)
>
> *`ScreenSlot.HudIconBar` automatically reflowed to 2 columns left of Inventory + shifted minimap:*
> ![Shared HudIconBar reflowed when Inventory is open](../images/hud-icon-bar-inventory.png)
>
> *`ScreenSlot.StashExteriorRail` docked outside Stash with LECE's shared framed backdrop, and automatically shifted right when PoE's expanded stash tab drawer opens:*
> ![Shared StashExteriorRail beside Stash](../images/stash-exterior-rail.png)
> ![Shared StashExteriorRail shifted past expanded tab drawer](../images/stash-exterior-rail-drawer.png)

#### Recipe 1: Adding a Button to `ScreenSlot.HudIconBar` (Minimap Sidebar)

Declare your button sprites in `mod.json` under `nativeClient.spritePatches` (so Waypoint merges them into `.merged-cache/art/uiimages1.txt` before startup — `Files.RegisterSprite` in `OnLoad` runs too late for UI sprite lookups):

```json
"nativeClient": {
  "sdkVersionRange": ">=1.7.0 <2.0.0",
  "spritePatches": [
    {
      "name": "Art/2DArt/UIImages/InGame/MyModActionNormal",
      "texture": "Art/Textures/Interface/2D/2DArt/UIImages/Mods/MyMod/Action.dds",
      "x1": 0, "y1": 0, "x2": 46, "y2": 44
    },
    {
      "name": "Art/2DArt/UIImages/InGame/MyModActionHover",
      "texture": "Art/Textures/Interface/2D/2DArt/UIImages/Mods/MyMod/Action.dds",
      "x1": 64, "y1": 0, "x2": 110, "y2": 44
    },
    {
      "name": "Art/2DArt/UIImages/InGame/MyModActionDown",
      "texture": "Art/Textures/Interface/2D/2DArt/UIImages/Mods/MyMod/Action.dds",
      "x1": 128, "y1": 0, "x2": 174, "y2": 44
    }
  ]
}
```

Then register your icon button once in `Load` (or when your feature unlocks) and let LECE manage sizing, multi-mod ordering, Inventory reflow, toast clearance, and `InGameUI` rebuilds:

```csharp
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;

private ISlotAttachment? _hudButton;
private IDisposable? _suppressHudBar;

public void Load(IClientContext context)
{
    const string art = "Art/2DArt/UIImages/InGame/MyModAction";

    // Order convention: 10–90 for primary action strips, 100–199 for panel launchers/toggles, 200+ for utilities.
    _hudButton = context.Game.Screens.RegisterSlotIconButton(
        ScreenSlot.HudIconBar,
        id: "mymod.open_panel",
        normalSprite: art + "Normal",
        onClick: ToggleMyPanel,
        hoverSprite: art + "Hover",
        pressedSprite: art + "Down",
        options: new SlotAttachmentOptions(Order: 110),
        tooltip: () => TooltipContent.FromLines(
            "My Mod Panel · Alt+M",
            [new TooltipLine($"{_readyCount} actions available")]));

    context.TrackDisposable(_hudButton);

    // Toggle visibility cleanly for league- or context-gated features (remaining icons reflow with zero gap):
    _hudButton.Visible = _featureEnabled;
}

private void OpenMyWidePanel(IGameServices game)
{
    // If your mod opens a custom full-height or side panel that would collide with top-right icons,
    // hold a suppression token instead of hiding individual controls. Released automatically on mod unload.
    _suppressHudBar ??= game.Screens.SuppressHudIconBar("mymod_panel");
}

private void CloseMyWidePanel()
{
    _suppressHudBar?.Dispose();
    _suppressHudBar = null;
}
```

#### Recipe 2: Adding Buttons to `StashExteriorRail` & Other Panel Exterior Rails

Use `RegisterSlotIconButton` for standard square icon buttons and `ISlotAttachment.Visible` for contextual actions (such as Map/Blight tab tools). All visible buttons from all mods stack inside one shared backdrop with zero gaps:

```csharp
// Standard icon button on StashExteriorRail:
ISlotAttachment depositBtn = context.Game.Screens.RegisterSlotIconButton(
    ScreenSlot.StashExteriorRail,
    id: "mymod.quick_action",
    normalSprite: "Art/2DArt/UIImages/InGame/MyModStashNormal",
    onClick: RunQuickAction,
    hoverSprite: "Art/2DArt/UIImages/InGame/MyModStashHover",
    pressedSprite: "Art/2DArt/UIImages/InGame/MyModStashDown",
    options: new SlotAttachmentOptions(Order: 80),
    tooltip: () => TooltipContent.FromLines("Quick Stash Action", [new TooltipLine("Runs on the active personal tab.")]));
context.TrackDisposable(depositBtn);

// Contextual visibility (e.g. show only on Map stash tabs — rail reflows with zero gap):
context.Game.Screens.ActiveStashTabChanged += ev =>
{
    depositBtn.Visible = ev.Current is { Mode: StashMode.Personal, IsRemoveOnly: false, Type: StashTabType.Map };
};

// Other panels work identically:
context.TrackDisposable(context.Game.Screens.RegisterSlotIconButton(
    ScreenSlot.InventoryExteriorRail, "mymod.inv_tool", "Art/2DArt/UIImages/InGame/MyInvNormal", OnInvClick,
    options: new SlotAttachmentOptions(Order: 50)));

context.TrackDisposable(context.Game.Screens.RegisterSlotIconButton(
    ScreenSlot.CosmeticsExteriorRail, "mymod.mtx_preset", "Art/2DArt/UIImages/InGame/MyMtxNormal", OnMtxClick,
    options: new SlotAttachmentOptions(Order: 50)));

// World Map (U), Social, Challenges, etc. (automatically yields to Stash/Vendor/CharacterSheet/MapDevice/CraftingBench):
context.TrackDisposable(context.Game.Screens.RegisterSlotIconButton(
    ScreenSlot.LeftPanelExteriorRail, "mymod.world_tool", "Art/2DArt/UIImages/InGame/MyWorldNormal", OnWorldClick,
    options: new SlotAttachmentOptions(Order: 50)));

// Need a custom overlay/badge on a single button (e.g. armed confirmation ring)?
// Register a single-button .ui via RegisterSlot with Width=0, Height=0 so LECE sizes it to match the rail's icon face:
ISlotAttachment customBtn = context.Game.Screens.RegisterSlot(
    ScreenSlot.StashExteriorRail,
    id: "mymod.confirm_action",
    virtualUiPath: "Metadata/UI/Mods/MyMod/ConfirmButton.ui",
    options: new SlotAttachmentOptions(Order: 200));
context.TrackDisposable(customBtn);

// Centering a modal dialog cleanly against Stash's live right edge (including expanded tab drawers):
if (context.Game.Screens.TryGetPanelExteriorBounds(GamePanel.Stash, out UiRect stashOuter))
{
    float freeLeft = stashOuter.X + stashOuter.Width;
    // Place dialog between freeLeft and Inventory.X (or viewport width).
}
```

#### Ground Rules for Mod Authors & AI Agents

1. **Always use `ScreenSlot.HudIconBar` and `ScreenSlot.*ExteriorRail`** instead of manually calling `CreateWindowInto(hud, ...)` for HUD icon strips or panel sidebars. Never probe another mod's controls by ID (e.g., `hud.Find("other_mod_rail")`).
2. **Never use `GamePanel.Minimap.Rect.X`** to compute HUD coordinates — PoE's minimap container tracks the full gameplay viewport and shifts when Stash opens. `HudIconBar` handles minimap and Inventory geometry automatically.
3. **Register once, toggle `ISlotAttachment.Visible`** — never dispose and re-register slot attachments per frame. When all buttons in an exterior rail are hidden (or disposed), LECE hides the shared backdrop automatically.
4. **Always hold `SuppressHudIconBar(reason)`** while your mod's own wide or left-side custom window is open so all mods' HUD icons stay out of the way cleanly, and dispose the handle on close, `HudChanged`, and `Unload`.
5. **Prefix attachment `id`s with your mod id** (e.g., `"mymod.sort"`) so two mods never collide inside a shared slot, and choose predictable `Order` values (`10..90` core actions, `100..199` launchers/toggles, `200+` destructive/secondary actions).
6. **Do not call `Find(...)` on a cached root inside `ISlotAttachment.Unmounted`:** `Unmounted` fires *after* LECE closes and disposes the mounted `UiWindowNode` (`Control` is `null` and `IsAttached` is `false`). Cache any child `IButton` reference on `Mounted`, clear your cached fields first in `Unmounted`, and dispose attached tooltips cleanly.

`ActiveStashTab.Mode` distinguishes personal, guild and trade (merchant) tabs. `Flags` holds the raw byte, including the remove-only bit exposed by `IsRemoveOnly`. These flags and the encounter slot need the updated native shim.

### Attaching Slot Buttons & Observing Panel / Stash Tab State

```csharp
using LocalExile.Client.Sdk.Engine;

// Attach a conflict-free button to the Inventory toolbar:
context.TrackDisposable(context.Game.Screens.RegisterSlotButton(
    ScreenSlot.InventoryToolbar,
    id: "mymod.deposit_all",
    text: "Deposit All",
    onClick: () => context.Net.Send(new DepositAllRequest()),
    options: new SlotAttachmentOptions(Order: 10, Width: 118f, Height: 30f)));

// Observe stock panel open/close (1.6.0 expands GamePanel with 18 new flags: EscapeMenu, DeathScreen,
// CharacterSheet, MapDevice, CraftingBench, TradeMarket, CurrencyExchange, VendorBuy/Sell, Cosmetics,
// Minimap, LeftSide/RightSide, GuildStash, TradeStash, ChatBox, MapReceptacle, DynamicCraftingBench):
context.Game.Screens.ScreenChanged += ev =>
{
    if (ev.Panel == GamePanel.Vendor && ev.IsOpen)
        context.Logger.Info("Vendor window opened.");
};

// 1.6.0: Native panel helpers & slot attachment lifecycle (SlotAttachmentOptions.Tooltip, MaxSpan, Mounted/Unmounted):
// context.Game.Screens.CloseAllPanels();
// context.Game.Screens.OpenSplitStackDialog(inventoryId, itemId, maxStack);
// context.Game.Screens.SetInventoryCosmeticsTab(showCosmetics: true);

// Observe active stash tab & Map Stash tier (1–17) changes:
context.Game.Screens.ActiveStashTabChanged += ev =>
{
    if (ev.Current is { Type: StashTabType.Map, MapTier: int tier })
        context.Logger.Info($"Active Map Tab '{ev.Current.Name}' (T{tier}, idx={ev.Current.Index})");
};
```

> **Lifecycle Safety:** `ScreensService.SyncInGameUiHandle()` runs ahead of `PreGameScreenChanged`, `SyncSlotAttachments`, `AttachToControl`, and `Tick()` so pre-`Tick()` callbacks (e.g., `ItemFilterLoaded`) never double-mount onto a live `InGameUI` or double-free stale controls across zone transitions (`InGameState::Leave` / `CreateCharacterState::Leave`, `destroyNative: false`), while same-zone panel closes or parent switches destroy old native controls cleanly (`destroyNative: true`). For raw custom parenting outside the managed slots, `AttachToControl` provides a managed escape hatch.

### Adding a Row to the HUD Menu (`RegisterHudMenuEntry`)

The HUD menu is the popup that holds Options, Social and the other stock rows. A mod that opens its own main window can add a row there instead of loading its own `.ui` into the menu:

```csharp
// The icon is a sprite declared in mod.json (see below); hover/pressed sprites are optional.
IHudMenuEntry entry = context.Game.Screens.RegisterHudMenuEntry(
    id: "main",
    label: "My Mod (Alt+M)",
    sprite: "Art/2DArt/UIImages/InGame/MyModMenuNormal",
    onClick: () => myWindow.Visible = !myWindow.Visible);
context.TrackDisposable(entry);

entry.Label = "My Mod (Alt+N)"; // e.g. after the keybind changes; updates the live menu
```

The game reads its sprite list (`art/uiimages1.txt`) once at startup, before mods load, so a sprite added with `Files.RegisterSprite` in `OnLoad` never resolves in the menu. Declare the icon in `mod.json` instead and ship the `.dds` at the `texture` path inside your mod's payload folder (for example `client/Art/Textures/...`). When the mod is installed with Waypoint, Waypoint merges the declaration into `.merged-cache`, which the game reads at startup. A mod copied into `Mods/` by hand is not merged until Waypoint rebuilds the cache.

```json
"nativeClient": {
  "spritePatches": [
    { "name": "Art/2DArt/UIImages/InGame/MyModMenuNormal",
      "texture": "Art/Textures/Interface/2D/2DArt/UIImages/Mods/MyMod/MenuEntry.dds",
      "x1": 0, "y1": 0, "x2": 46, "y2": 44 }
  ]
}
```

- The host writes every registered row into the stock `hud.ui` (as a text patch at the end of the `menu` `StackLayout`), so the menu grows to fit, each row has its own icon, and the rows come back with the HUD after area changes.
- Rows show the next time the HUD is built. Register in `OnLoad` and they are there when you enter the game; a row registered while in game shows after the next character-select round trip.
- If `sprite` exists only through `Files.RegisterSprite` (not in the list the game read at startup), the row uses the stock Options icon and the host logs a warning: a row without a known picture would collapse and the rows below it would overlap. A `hoverSprite` or `pressedSprite` in the same situation falls back to `sprite`. Other names are passed through as given.
- A click closes the menu, then runs `onClick` on the game thread. An exception in `onClick` is fault-isolated to your mod like any other callback.
- Each row's control id is an encoded form of your mod id and `id` (starting with `lece_menu_`), so rows from different mods never clash; don't depend on its exact shape. `id` is case-sensitive, trimmed and at most 64 characters (a longer one throws `ArgumentOutOfRangeException`). Registering the same `id` twice in one mod throws `InvalidOperationException`. Unloading the mod removes its rows.

---

## 5. Queued HUD Toasts (`IToastService`)

`context.Game.Toasts` renders non-blocking, auto-dismissing notifications anchored to `ScreenSlot.HudTopRight` (or mounted directly onto `ActiveUiRoot` when pre-game, with `IsChildOfActiveUiRoot` ABA protection) with centre-offset `88px` card stacking (`94px` stride), omitted root `id` (safe against duplicate-ID collisions), severity styling (`Info`, `Success`, `Warning`, `Error`), opaque `argb(...)` background/border colors, click-to-dismiss, in-place height resize, zero empty-state height reservation (`OverlayControl == null`), FIFO queuing with `MaxVisibleToasts` excess requeue + deferred game-thread remount, configurable `DefaultDuration`, and per-mod `Clear()` scoping (`PR #15` + `1.6.0`):

```csharp
using LocalExile.Client.Sdk.Engine;

context.Game.Toasts.Show(
    title: "Deposit Complete",
    body: "Moved 14 items to affinity tabs.",
    severity: ToastSeverity.Success);
```

Tier 1 server-only mods can also emit client HUD toasts with zero client DLL via `await session.Phase1.ShowToastAsync(...)` (see [ServerBridge Guide](server-bridge.md)).

---

## 6. Pause Menu `'Mods'` Button, Centralized MCM and Startup Chat Banner (`1.6.0`)

LECE `1.6.0` ships two built-in host UX services that give players immediate visibility and in-game configuration for all loaded mods:

- **Startup World-Entry Chat Greeting (`StartupChatBannerService`):**
  - Emits a single local client-side chat notice — `LECE v<SdkVersion> Initialized. <N> mod(s) loaded.` — on the first `IGameLifecycle.AreaEntered` of each connection session (resetting on `IGameLifecycle.Disconnected`).
  - Strictly local via native `ChatBox::AddMessage` (`0x1796b0` on `InGameUI + 0x540`, zero `C→S 0x15` traffic), deferring cleanly across frames until `ChatBox` is initialized.
  - Disable via environment variable **`LECE_STARTUP_CHAT_BANNER=0`** (`false`/`off`), `ClientHostOptions.StartupChatBannerEnabled = false`, or live inside the MCM `"LECE Host"` page (`startupChatBannerEnabled`, persisted across restarts in `<ModsRoot>/.data/lece.host/user-settings.json` unless overridden by env/option).
- **Pause Menu (`EscapeMenu`) `'Mods'` Button & Centralized Mod Configuration Menu (`ModConfigMenuService`):**
  - `EscapeMenuPatcher` composably patches `Metadata/UI/InGameState/EscapeMenu.ui` (and `HotCoolEscapeMenu.ui`) to insert a stock-styled **`Mods`** button (`id = lece_mods_button`) inside `escape_menu_inner > buttons_layout` right after `options` (falling back to dynamic injection via `Metadata/UI/Mods/LECE/EscapeModsButton.ui` if another mod replaces `EscapeMenu.ui`). Click handling rebinds cleanly across repeated Esc opens and area transitions via `GamePanel.EscapeMenu`.
  - Clicking **`Mods`** opens a Skyrim-MCM-style two-pane configuration screen:
    - **Left sidebar:** Searchable list of all loaded client mods showing version, author, enabled/disabled status, and fault badges.
    - **Right pane:** Mod metadata, rebindable `IKeybindRegistry` hotkeys, and live editable controls auto-generated from each mod's `settings.json` schema (`bool`, `integer`, `number`, `string`/`text`, `choice`, multi-select `choices`, `range`, nested `group`, `when` visibility conditions, `renamed` migrations, Apply/Save, Discard, and Reset to Defaults). User overrides persist atomically to `<ModsRoot>/.data/<modId>/user-settings.json` using collectible-ALC-safe `JsonNode`/`Utf8JsonWriter`.
  - **Dual rendering:** Opens as a Dear ImGui window (`"lece.mcm.window"`) + Mod-Tab Hub tab (`"lece.mod_settings"`) on DX12/Vulkan, and automatically falls back to a native `.ui` panel (`Metadata/UI/Mods/LECE/ModConfigMenu.ui`) when the overlay is unavailable (e.g., DX11 or headless tests).
  - **Playtest control actions:** Exposes `mcm.state`, `mcm.open` (`{"modId":"..."}`), and `mcm.close` via `IOverlayService` / `LECE_CTL_PORT`.

---

## Related API Reference

- [`IUiService`, `IUiWindow`, `IUiControl`, `IButton`, `ILabel`, `ITextBox`, `ICheckBox`, `IPicture`, `IScrollableFrame`, `ITabContainer`, `IComboBox`, `IListBox`, `IClipboardService`](../api/sdk-ui-screens.md)
- [`IScreensService`, `ScreenSlot`, `GamePanel`, `StashTabInfo`, `IToastService`](../api/sdk-ui-screens.md)
- [`IUiItemGrid`, `ITooltipService`, `IStashAffinityService`, `IUiControlRegistry`](../api/sdk-net-files-raw-extend.md)
- [`UiLayoutLinter`](../api/waypoint.md#uilayoutlinter)
- [UI Styling Cookbook](ui-styling.md) for stock control properties, 9-slice borders, button state art, text glow/outline/fonts, DDS + `.dds.header` + `spritePatches`, and `ui-sprite`
