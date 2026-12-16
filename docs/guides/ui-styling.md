# UI Styling Cookbook (`.ui` Sprites, Borders, Buttons & Text)

A practical, stock-verified guide to styling Path of Exile 3.29 `.ui` layouts with sprite backgrounds, 8-piece 9-slice borders, button state art, text glow/outlines, custom DDS textures, and `nativeClient.spritePatches`.

[← Documentation Home](../README.md) · [UI & Stock Screens](ui-and-screens.md) · [Content, Assets & Packaging](content-and-assets.md) · [Waypoint API Reference](../api/waypoint.md)

> Every property name below is from the 3.29.3d `.ui` parser keyword table (`UiLayoutLinter.KnownProperties`) and is used by stock `Metadata/UI/**/*.ui` files. Property names are case-sensitive (`font`, not `Font`), and values follow stock syntax (UTF-16LE BOM + CRLF in the saved `.ui` file).

---

## 1. Stock Property Reference by Control

All controls share basic layout/visibility properties seen in stock layouts: `id`, `size`, `width`, `height`, `min_size`, `max_size`, `location`, `x`, `y`, `float`, `horizontal_float`, `vertical_float`, `margin`, `padding`, `auto_size`, `auto_span`, `visible`, `mouse_enabled`, `propagate_properties`, `priority_image_loading`. The per-control properties below are the ones stock 3.29 files actually set.

| Control | Stock styling / content properties |
|---|---|
| `Frame` | `background`, `background_colour`, `background_display_type`, `border`, `border_position`, `pixel_border_colour`, `aspect_mode`, `clip`, `accepts_focus`, `keyboard_enabled`, `font`, `foreground_colour` |
| `StackLayout` | `auto_size`, `margin`, `padding`, `float`, `horizontal_float`, `vertical_float`, `width`, `height`, `max_size`, `background_colour`, `accepts_focus` |
| `FlowLayout` | `auto_size`, `auto_span`, `float`, `horizontal_float`, `vertical_float`, `margin`, `padding`, `width`, `height`, `background_colour`, `border`, `border_position` |
| `Label` | `text`, `font`, `font_size`, `font_italic`, `font_bold`*(scanner keyword; stock examples show bold via the `font` tuple)*, `foreground_colour`, `outline_colour`, `glow`, `text_align`, `background_colour`, `pixel_border_colour`, `tip_text`, `aspect_mode` |
| `Button` | `text`, `font`, `foreground_colour`, `draw_mode`, `normal_image`, `hover_image`, `pressed_image`, `tip_text`, `tag`, `can_focus_with_controller`, `gamepad_highlight_border`, `keyboard_enabled`, `circle_mouse_area` |
| `ImageButton` | `draw_mode`, `normal_image`, `hover_image`, `pressed_image`, `tip_text`, `tag`, `propagate_properties` |
| `IconLabelButton` | `normal_image`, `hover_image`, `pressed_image` *(stock HUD/menu icon buttons; also paired with `size` and `margin`)* |
| `Picture` | `source`, `source_texture`, `size`, `location`, `float`, `vertical_float`, `priority_image_loading`, `mouse_enabled` |
| `TextBox` | `font`, `text`, `empty_text`, `mode` (`password`), `caret_colour`, `background_colour`, `foreground_colour`, `pixel_border_colour`, `tab_index`, `virtual_keyboard_title`, `gamepad_highlight_border`, `can_focus_with_controller`, `keyboard_enabled` |
| `CheckBox` | `font`, `text`, `text_side` (`right`), `foreground_colour`, `priority_image_loading`, `gamepad_highlight_border`, `can_focus_with_controller` |
| `ComboBox` | `font`, `foreground_colour`, `background_colour`, `drop_height`, `combo_mode` (`combo`), `textfield_margin`, `tab_index`, `priority_image_loading`, `gamepad_highlight_border`, `can_focus_with_controller`, `keyboard_enabled` |
| `TutorialArticle` | `auto_span`, `auto_size` |

Anything not in `KnownProperties` (for example `checked`, `max_length`, `tooltip`, `border_colour`, or `multiline`) makes the 3.29 parser log **"Unrecognised property"** and fail the window load. Set state from C# instead (`ICheckBox.IsChecked`, `ITextBox.MaxLength`, etc.). `UiLayoutLinter` reports those as `UI013`.

---

## 2. Backgrounds, Sprite Names & Modes

`Frame` (and some controls) draw a sprite behind their content with `background`:

```ui
begin Frame
	id = my_panel_window;
	aspect_mode = scaley;
	size = 1000, 560;
	float = centre;
	background = "Art/2DArt/UIImages/Common/Background1", tile;
end
```

- The first argument is a **sprite name** from `art/uiimages1.txt` (or a mod declaration in `nativeClient.spritePatches`). It is **not** a `.dds` file path.
- The optional second argument is the display mode used by stock layouts: `tile` (repeat the sprite) or `stretch` (scale it to the frame). Stock also omits the mode when it wants the sprite's native size (`background = "Art/2DArt/UIImages/InGame/Console/SkillsBarBackground";`).
- `Tile`/`stretch` examples from stock: `background = "Art/2DArt/UIImages/Common/Background1", tile;`, `background = "Art/2DArt/UIImages/Login/WarningBannerWindow", stretch;`.
- `background_display_type = stretch;` appears on a stock `Frame` (`firmwarningconfirmationwindow.ui`); keep `background = "...", stretch;` for the common case.
- For a solid fill use `background_colour = argb( 200, 0, 0, 0 );` instead of a sprite.

### Picture `source` vs `source_texture`

Stock `Picture` supports two image properties:

| Property | What it points at | Mod workflow |
|---|---|---|
| `source` | A **sprite name** (resolved through `art/uiimages1.txt`) | Declare the sprite in `mod.json` `nativeClient.spritePatches`; ship the `.dds` + `.dds.header` it names in the payload. `UiLayoutLinter` checks mod-scoped sprite names against declarations/payload (`UI025`) and accepts declared names case-insensitively. |
| `source_texture` | A **direct `.dds` texture path** (stock: `source_texture = "Art/2DArt/Logos/POELogo.dds";`) | Ship the `.dds` **and** its matching `.dds.header` in the payload (under a `Mods/<id>/` path for a mod). `UiLayoutLinter` checks both (`UI025` missing DDS, `UI026` missing `.dds.header`). |

Examples from stock:

```ui
begin Picture
	id = header_divider;
	source = "Art/2DArt/UIImages/InGame/Divider";
	size = 520, 8;
end

begin Picture
	id = logo_picture;
	source_texture = "Art/2DArt/Logos/POELogo.dds";
end
```

Stock notes:

- `source` allows extra comma-separated parameters after the first string literal — for example stock HUD pictures use `source = "Art/2DArt/UIImages/InGame/MainLeft", true, false, true;`. The linter validates the first string argument and ignores the extra parameters.
- A `{ClientString}` token is a client string reference, not an image: `source = {TutorialPanelHelpTitle};`. The linter skips `{...}` values.
- Stock controller prompts use `source = "Controller/DPadLeft";` — these are not mod assets and are left alone by asset validation.
- `Picture` with `margin` directly inside `StackLayout` is a verified 3.29 100% CPU hang (`UI008`); use an empty spacer `Frame` instead.

---

## 3. 8-Piece 9-Slice Borders

A `Frame`/`FlowLayout` border is `border = normal,` followed by **exactly 8 sprite paths** in this order:

**TopLeft, Top, TopRight, Left, Right, BottomLeft, Bottom, BottomRight**

Stock multiline form (same as `confirmationwindow.ui` and `escapemenu.ui`):

```ui
begin Frame
	id = bordered_window;
	aspect_mode = scaley;
	size = 1120, 480;
	float = centre;

	border = normal,
		"Art/2DArt/UIImages/Common/OrnateTopLeft", "Art/2DArt/UIImages/Common/OrnateTop", "Art/2DArt/UIImages/Common/OrnateTopRight",
		"Art/2DArt/UIImages/Common/OrnateLeft", "Art/2DArt/UIImages/Common/OrnateRight",
		"Art/2DArt/UIImages/Common/OrnateBottomLeft", "Art/2DArt/UIImages/Common/OrnateBottom", "Art/2DArt/UIImages/Common/OrnateBottomRight";
	border_position = outside;
end
```

- `border_position` stock values are `outside` and `inside`.
- Each of the 8 entries is a **sprite name** (or direct `.dds` path) validated the same way as `background`/`source`. Missing mod sprites are `UI025`; missing `.dds.header` for a direct DDS is `UI026`; a malformed slot is `UI027`; the wrong number of slots is `UI028`.
- The linter accumulates multiline properties until the trailing `;` and validates the completed `border` value, so the stock 4-line form above is checked in full.
- Mod border sprites need 8 `nativeClient.spritePatches` entries (or 8 direct DDS references). See section 7 for the `ui-border` helper that emits the atlas entries and the snippet above.

---

## 4. Button & ImageButton State Art

Stock `Button`, `ImageButton`, and `IconLabelButton` use three sprite names and `draw_mode = DrawModeStretched` so the art fills the control rectangle:

```ui
begin Button
	id = action_button;
	size = 86, 83;
	draw_mode = DrawModeStretched;
	normal_image = "Art/2DArt/UIImages/Mods/my-mod/ActionNormal";
	pressed_image = "Art/2DArt/UIImages/Mods/my-mod/ActionPressed";
	hover_image = "Art/2DArt/UIImages/Mods/my-mod/ActionHover";
end

begin ImageButton
	id = icon_button;
	size = 78, 78;
	draw_mode = DrawModeStretched;
	normal_image = "Art/2DArt/UIImages/Mods/my-mod/IconNormal";
	pressed_image = "Art/2DArt/UIImages/Mods/my-mod/IconPressed";
	hover_image = "Art/2DArt/UIImages/Mods/my-mod/IconHover";
end
```

Stock notes:

- Plain `Button` text uses the engine's button font; for mixed-case left-aligned rows, pair a `Button` with an explicit child `Label` (stock/guide pattern) or set `font`/`foreground_colour` on the button.
- `draw_mode = DrawModeStretched;` is the only stock `draw_mode` value (used by stock HUD/menu buttons). Without it, state images may draw at native size.
- All three state names are validated by `UiLayoutLinter`; a mod-scoped name that is neither declared in `nativeClient.spritePatches` nor present in payload is `UI025`.

---

## 5. Labels: Colours, Glow, Outlines & Fonts

Stock `Label` text styling:

```ui
begin Label
	id = title_label;
	text = "Sacred Grove";
	float = centre;
	font = Fonts.NormalSC;
	foreground_colour = rgb( 225, 225, 205 );
end

begin Label
	id = glowing_title;
	text = "Ruler of Wraeclast";
	font = Fonts.NormalSC, 100, true, false;
	foreground_colour = rgb( 255, 100, 0 );
	glow = rgb( 140, 0, 140 );
	outline_colour = rgb( 0, 0, 0 );
	text_align = MiddleCentre;
end

begin Label
	id = price_label;
	text = "Today's Deal";
	font = Fonts.LargeSC;
	font_size = 80;
	font_italic = true;
	foreground_colour = rgb( 254, 1, 3 );
	auto_size = false;
	size = 360, 65;
end
```

- **Fonts:** stock uses named fonts such as `Fonts.Normal`, `Fonts.NormalSC`, `Fonts.Small`, `Fonts.Large`, `Fonts.LargeSC`, `Fonts.NormalSC`, `Fonts.SmallNormal`, `Fonts.LargeNormal`, `Fonts.LargeNormalSC`, or table form `Fonts[ "TextBox" ].Normal`.
- **Font tuple:** stock `credits.ui` uses the 4-value tuple `font = Fonts.NormalSC, 100, true, false;` — font, size, bold, italic. `UiLayoutLinter` accepts either the named font or this tuple.
- **Separate sizing/style properties:** `font_size = 80;` (stock `dailydeal.ui`) and `font_italic = true;` (stock `changepasswordscreen.ui`). `font_bold` is also in the 3.29 scanner keyword table.
- **Colours:** `foreground_colour`, `outline_colour` (stock: `outline_colour = rgb( 0, 0, 0 );` / `Colours.Black;`), `glow` (stock: `glow = rgb( 140, 0, 140 );`). `glow` takes a colour directly, not a boolean.
- **Alignment:** stock `text_align` values are `MiddleLeft`, `MiddleCentre`, `MiddleRight`, `TopCentre`.
- **Font sizing is in virtual UI units** (same coordinate space as `size`/`x`/`y`), so scale font sizes with your mockup conversion in section 8.

### Runtime Font Binding (`IUiControl.SetFont` / `SetFontSize`)

Controls built at runtime with `IUiService.CreateLabel` (and other `Create*` methods) get the native `Fonts.Normal` style automatically when they are attached, so their text renders without a `.ui` definition. Apply any stock or custom native font face to a live control through the base `Control` style:

```csharp
ILabel title = context.Game.Ui.CreateLabel(parent, "Runtime title", "title");
title.SetFont("Fonts.UiShowcaseTitle", 28f); // custom nativeClient.uiFonts face + explicit size
title.SetFont("Fonts.Normal");                // stock face, keep the face's declared size
title.SetFontSize(24f);                       // resize without changing the face
title.SetFont("Fonts[ \"TextBox\" ].Normal"); // named font-set form
```

- **Accepted font ids:** `Fonts.<id>` (stock or a `nativeClient.uiFonts` custom id), `Fonts[ "Set" ].<id>` (named font set such as stock `Fonts[ "TextBox" ].Normal`, including faces inherited from a parent `<Props>` scope), or a bare id declared in `UISettings.xml` (`Normal`, `UiShowcaseTitle`). `nm_ui_set_font(control, font_id_utf8, font_size)` is the C export; the host resolves it by name (no ABI table slot).
- **Sizes:** `fontSize` is in the same virtual UI units as `.ui` `font_size`, clamped to `1..512`; `SetFont(fontId)` with no size uses the face's declared size from `UISettings.xml` (for example `Fonts.Normal` = 33). `SetFontSize(size)` requires the control to already have a font style (runtime labels always do).
- **Errors:** `SetFont` returns `false` when the font id / font set is not present in the running client (for example a custom `uiFonts` id from a mod not yet installed through Waypoint or before restart); the control keeps its previous style. `SetFontSize` returns `false` if the native shim is older than the host. Both return `true` on managed-only controls (no native handle) after recording the properties in `GetProperty`.
- **Native behavior:** the shim looks up the game's font face (`UI::FontManager` / `FontSet`), builds a native base style from it (optionally overriding the point size), and applies it with `Control::SetStyle`, which recomputes line height and the font atlas used by `Label` layout. Rich-text colors and wrappers (`SetForegroundColorRgba`, `foreground_colour`) continue to work on top of the bound face.

### Rich Text: Multiple Colours & Styles in One Label

A single native `Label` can render multiple colour/style spans in one line. Use `UiTextRun` and `UiRichText.Format`, or set raw PoE markup through `Text` / `setRuns`:

```csharp
ILabel line = context.Game.Ui.CreateLabel(parent, string.Empty, "item_summary");
line.SetFont("Fonts.Normal", 22f);
line.SetRuns(
    new UiTextRun("Item Level: ", ColorRgba: 0xA8A69EFFu),
    new UiTextRun("86", ColorRgba: 0xF0D08CFFu, Bold: true),
    new UiTextRun("  ·  Quality: ", ColorRgba: 0xA8A69EFFu),
    new UiTextRun("+0%", ColorRgba: 0x7FB2FFFFu));

// Or write the native markup directly (same syntax stock .ui labels use):
line.Text = "<rgb(240, 208, 140)>{Unique} <rgb(136, 136, 255)>{Death's Door}";
line.RichText = UiRichText.Color("Gold", 0xF0D08CFFu);
```

- Supported run styling: `ColorRgba` (`<rgb(r, g, b)>{}`), `FontSize` (`<size:N>{}`), `Bold` (`<bold>{}`), `Italic` (`<italic>{}`), `BackgroundRgba` (`<bg:argb(a, r, g, b)>{}`), and `OutlineRgba` (`<outlinecolour:argb(a, r, g, b)>{}`). Markup nests like stock PoE labels (`<rgb(...)>{<bold>{text}}`).
- Colours are the SDK's packed `0xRRGGBBAA` convention (same as `UiShape.PackRgba`). `UiRichText.Escape` / `Format` replace literal `{`/`}` inside run text with parentheses so text cannot break markup nesting.
- Multiple colours are handled by the game's native rich-text renderer; one Label is enough for lines such as `/item <item> [count]`, tags (`Prefix`/`Suffix`), or `Item Level: 86 · Quality: +0%`. Use separate controls for independently clickable/hoverable segments.

### Runtime Style Colours, Button State Art & Text Measurement

- **Background / border colour:** `IUiControl.SetBackgroundColorRgba(uint)` and `SetBorderColorRgba(uint)` write the native Control style fields used by `.ui` `background_colour` and `pixel_border_colour` (same setters as the parser). They work on runtime and `.ui` Frames, Labels, Buttons, TextBoxes, CheckBoxes, etc. — useful for selected rows, active tabs, and toggles:

```csharp
row.SetBackgroundColorRgba(0xB42B23FFu); // selected row fill
row.SetBorderColorRgba(0xE05A4AFFu);     // selected row border
inactiveTab.SetBackgroundColorRgba(0x16141AFFu);
```

- **Button / ImageButton state art:** `IUiControl.SetButtonImage(UiButtonImageState.Normal | Hover | Pressed, texturePath)` assigns the same normal/hover/pressed image slots as `.ui` `normal_image`/`hover_image`/`pressed_image` at runtime (empty path clears the slot). It uses the game's image loader, so stock sprites and Route-A overlaid mod sprite paths work:

```csharp
IImageButton tab = context.Game.Ui.CreateImageButton(tabBar, "tab_item_creator");
tab.SetButtonImage(UiButtonImageState.Normal, "Art/2DArt/UIImages/Mods/my-mod/TabIdle");
tab.SetButtonImage(UiButtonImageState.Hover, "Art/2DArt/UIImages/Mods/my-mod/TabHover");
tab.SetButtonImage(UiButtonImageState.Pressed, "Art/2DArt/UIImages/Mods/my-mod/TabActive");
```

  `IPicture.SetTexture` remains the way to swap arbitrary DDS textures on a `Picture` (`IUiService.Shapes` can generate textures for dynamic states).

- **Runtime background / border sprites & auto-size:** `IUiControl.SetBackgroundTexture(path)` / `ClearBackgroundTexture()` replaces or clears the control's native style background sprite (the same setter as `.ui` `background`; pass a stock sprite name or Route-A `.dds` path). `SetBorderSprites(paths)` replaces the eight border sprites: pass zero paths to clear, one path to repeat for all eight slots, or eight paths in `.ui` border order (`top-left`, `top`, `top-right`, `left`, `right`, `bottom-left`, `bottom`, `bottom-right`). `SetBorderTexture(path)` / `ClearBorderSprites()` are convenience helpers. `SetAutoSize(bool autoWidth, bool autoHeight)` sets the native layout auto-size flags (the `.ui` `auto_size` property, including one-axis forms):

```csharp
frame.SetBackgroundTexture("Art/2DArt/UIImages/Mods/my-mod/PanelTile");
frame.SetBorderSprites(
[
    "Art/2DArt/UIImages/Mods/my-mod/BorderTL", "Art/2DArt/UIImages/Mods/my-mod/BorderT",
    "Art/2DArt/UIImages/Mods/my-mod/BorderTR", "Art/2DArt/UIImages/Mods/my-mod/BorderL",
    "Art/2DArt/UIImages/Mods/my-mod/BorderR",  "Art/2DArt/UIImages/Mods/my-mod/BorderBL",
    "Art/2DArt/UIImages/Mods/my-mod/BorderB",  "Art/2DArt/UIImages/Mods/my-mod/BorderBR",
]);
frame.ClearBackgroundTexture();
frame.ClearBorderSprites();
frame.SetAutoSize(false, true);
```

  Runtime background/border colour setters also cover `SetForegroundColorRgba`, `SetOutlineColorRgba`, and `SetGlowColorRgba` (same style fields as `.ui` `foreground_colour`, `outline_colour`, and `glow`; the legacy `ILabel.SetForegroundColorRgba` setter now also updates the native style foreground field in addition to the ABI label colour slot). These calls fail safely (`false`) on older shims or controls without a style/layout interface.

### `.ui` TextBox Placeholder

`ITextBox.Placeholder` (alias `EmptyText`) sets the native `empty_text` hint shown while a `.ui`-loaded or runtime TextBox is empty; an empty string clears it:

```csharp
ITextBox search = window.Require<ITextBox>("filter_box");
search.Placeholder = "Search items...";
```

This uses the game's own placeholder setter (`nm_ui_textbox_set_empty_text`, export-only, no ABI bump), so no overlaid label or focus handling is needed. The setter is silent on older shims; read `TextChanged` / `Submitted` as usual for edits.

### Pointer Interactions on Any Control

`IUiService.AttachInteractions(control, consumePointerEvents)` returns a disposable `IUiControlInteractions` for plain `Frame` rows and any other control, without wrapping it in a native Button:

```csharp
using IUiControlInteractions row = context.Game.Ui.AttachInteractions(rowFrame, consumePointerEvents: true);
row.MouseEnter += _ => rowFrame.SetBackgroundColorRgba(0x232D3BFFu);
row.MouseLeave += _ => rowFrame.SetBackgroundColorRgba(0x141A24F2u);
row.Clicked += e => Select(e.Control.Id);
row.RightClicked += e => OpenContextMenu(e.Control);
row.Wheel += e => { ScrollBy(e.WheelDelta); e.Handled = true; };
```

- Events: `MouseEnter`, `MouseLeave`, `PointerDown`, `PointerUp`, `Clicked`, `RightClicked`, `DoubleClicked`, `Wheel`, and optional drag events (`DragEnabled`, `DragThreshold`, `DragStarted`, `DragMoved`, `DragEnded`). Coordinates are in 1600-high virtual UI units; `LocalX`/`LocalY` are relative to the control's rect.
- A shared game-thread pointer router hit-tests live control rects (`IUiControl.Rect`, including ancestor visibility and enabled state) and selects the highest-priority target. When `ConsumePointerEvents` is true (default) the game does not receive the click; the router still observes the release on frame callbacks because the client's input layer suppresses the paired Up after a consumed Down. Tests should simulate `Down` + `Up` and tick a frame to observe consumed clicks.
- Set `UiPointerEventArgs.Handled = true` inside `PointerDown`/`PointerUp`/`Wheel` to consume an event even on a non-consuming target. Pointer events are dispatched on the game thread; callbacks should be fast and fault-isolated by the router.

### Custom Window Chrome & Drag-to-Move

`CreateWindowChrome(window, options)` attaches a styled draggable title bar (native `Frame` + title `Label` + optional close `Button`) to a window or composite panel; `EnableWindowDrag(target, dragHandle, options)` wires dragging to any existing control pair:

```csharp
using IUiWindowChrome chrome = ui.CreateWindowChrome(window, new UiWindowChromeOptions
{
    Height = 40f,
    Title = "My Tool",
    FontId = "Fonts.Normal",
    BackgroundTexture = "Art/2DArt/UIImages/Mods/my-mod/PanelTile",
    ShowCloseButton = true,
    Draggable = true,
    CloseWindowOnClick = true,
});
chrome.CloseRequested += () => SaveState();
chrome.SyncLayout(); // after a resize; or chrome.SetSize(width)
```

Drag moves the target with `IUiControl.MoveTo` (clamped to the viewport by default; use `ClampToViewport = false` plus optional `MinX`/`MinY`/`MaxX`/`MaxY`). `Title`, `Draggable`, `Visible`, `TitleLabel`, `CloseButton`, and `Moved` (on `IUiWindowDragHandle`) are available at runtime. The chrome is a managed composite of native controls, so it can use runtime background/border textures and button state art.

### Measured Interactive Rich Text Widget

For separately clickable/hoverable inline segments, wrapping, and custom line spacing, use `IUiRichTextWidget` (`CreateRichText`) instead of one native Label. Each run is laid out as its own native `Label` measured with `MeasureText`:

```csharp
using IUiRichTextWidget line = ui.CreateRichText(parent, new UiRichTextOptions
{
    FontId = "Fonts.Normal",
    FontSize = 18f,
    Width = 360f,
    Wrap = true,
    LineSpacing = 4f,
    RunGap = 3f,
    HoverBackgroundRgba = 0x4A6A8A88u,
}, "item_tags");
line.SetRuns(
    new UiTextRun("Tags: "),
    new UiTextRun("[sale]") { Id = "sale", OnClick = () => Search("sale"), HoverBackgroundRgba = 0x6A552488u },
    new UiTextRun(" "),
    new UiTextRun("[new]") { Id = "new", OnRightClick = () => ToggleNewFilter() });
line.RunClicked += e => Log($"clicked {e.Run.Id}");
```

- `Wrap` wraps at `Width`; `Width = 0` auto-sizes the root width to the longest line and `Height` always reports the measured laid-out height. `LineSpacing` adds vertical spacing between lines, `RunGap` inserts horizontal space between runs. `Clear`, `Width`, `Wrap`, `LineSpacing`, `SetPosition`, and `SetFont` rebuild the layout.
- Only runs with `OnClick`, `OnRightClick`, or `HoverBackgroundRgba` (i.e. `UiTextRun.Interactive`) become pointer targets, so non-interactive text passes clicks through to a surrounding row interaction. `RunHovered` / `RunHoverLeft` / `RunClicked` / `RunRightClicked` report `RunIndex`, the run (including `Id`, `Tag`, `Text`), and modifiers. Use `SetRuns(UiTextRun[])` for multi-style single-label markup or `UiRichText.Format` directly on a `Label` when you do not need per-run interaction.
- `SetAutoSize` remains available on a single `Label`/`Frame` layout; the rich-text widget measures its own children height automatically.

### Stock Item-Art Preview

`IUiService.TryResolveItemArt(itemIdOrName, out UiItemArt?)` resolves stock item metadata and inventory icon paths from the client's `BaseItemTypes` → `ItemVisualIdentity.DDSFile` tables, or unique item names through `UniqueStashLayout` → `Words`. `CreateItemPreview(parent, itemIdOrName, options)` builds a `Frame` + `Picture` preview:

```csharp
using IUiItemPreview preview = ui.CreateItemPreview(parent, "Metadata/Items/Currency/CurrencyRerollRare",
    new UiItemPreviewOptions { Size = 48f });
// or: "Chaos Orb" (localized base/unique name), or "Art/2DItems/Weapons/..." direct icon path
if (ui.TryResolveItemArt("Star of Wraeclast", out UiItemArt? art) && art is not null)
{
    log($"unique {art.Name}: {art.Width}x{art.Height}, {art.IconPath}");
}
```

- Accepted input: `BaseItemTypes.Id` metadata path, localized `BaseItemTypes.Name`, unique item name (`Words.Text`/`Text2`), or a direct `Art/...` / `.dds` svg/dds path. Relative icons (`2DItems/...` or bare filenames) are normalized under `Art/2DItems/` with `.dds` appended.
- `UiItemArt` reports `BaseItemTypeId`, `Name`, `Width`, `Height`, `DropLevel`, `VisualIdentityId`, `IconPath`, and `IsUnique`. `preview.TrySetItem(...)` updates the displayed icon; `SetIconOverride(path)` forces a texture path; `SetSize(size)` resizes the square preview. Resolution uses the live `IDatTableService` tables and refreshes after `.merged-cache` or overlay invalidation; on older hosts/tables without rows the preview hides its icon and returns `false`.

### Custom Styled Widgets: Tab Strip, Select & Check Box

`UiControlTheme` bundles colours (`BackgroundRgba`, `HoverBackgroundRgba`, `PressedBackgroundRgba`, `ActiveBackgroundRgba`, `BorderRgba`, `TextRgba`, `MutedTextRgba`), optional state images (`NormalImage`, `HoverImage`, `PressedImage`), font, and spacing. It styles three composite widgets built from native `Frame`/`ImageButton`/`Label` controls and the shared pointer router:

- **`CreateTabStrip(parent, UiTabStripOptions)` → `IUiTabStrip`:** `AddTab(title, iconPath, hidden)` returns a content `Frame` positioned below the tab row; `SelectTab(index)`, `ClearTabs()`, `SetSize(w,h)`, `ActiveTabIndex`, `TabCount`, `ActiveTabChanged`. Hidden tabs stay hidden and are skipped by layout; tabs share width evenly unless `TabWidth > 0`.
- **`CreateSelect(parent, UiSelectOptions)` → `IUiSelect`:** `AddItem(text, enabled, tag)`, `SelectedIndex`/`SelectedText`, `OpenDropDown()`/`CloseDropDown()`, `CloseDropDown()` outside clicks, wheel scrolling within `DropDownHeight`, disabled items, `Visible`/`Enabled`, `SelectionChanged`, `DropDownChanged`. The header/rows use theme colours, state images, hover/pressed/selected states, and the `ArrowGlyph`/`Placeholder`.
- **`CreateStyledCheckBox(parent, UiStyledCheckBoxOptions)` → `IUiStyledCheckBox`:** `IsChecked`, `Text`, `Enabled`, `Visible`, `Theme`, `CheckedChanged`, `SetSize(w,h)`; renders a themeable box, `CheckedGlyph`/`UncheckedGlyph` (`"x"`/empty by default), state images, and aligned caption.

```csharp
using IUiTabStrip tabs = ui.CreateTabStrip(parent, new UiTabStripOptions { Width = 360f, Height = 220f });
IUiControl overview = tabs.AddTab("Overview");
ui.CreateLabel(overview, "Summary", "summary_label");
using IUiSelect filter = ui.CreateSelect(parent, new UiSelectOptions { Placeholder = "Filter..." });
filter.AddItem("Rare", enabled: true, tag: 1); filter.AddItem("Unique", enabled: true, tag: 2);
using IUiStyledCheckBox toggle = ui.CreateStyledCheckBox(parent, new UiStyledCheckBoxOptions { Text = "Show details" });
toggle.CheckedChanged += on => detailsFrame.Visible = on;
```

Widgets are disposed cleanly with the mod/window; changing `Theme` restyles existing controls. For a radio group, compose `CreateStyledCheckBox` entries and clear the other entries in `CheckedChanged`.

- **Measuring native text:** `UiSize size = label.MeasureText(text)` measures UTF-8/UTF-16 text with the control's current native font style (face, point size, bold/italic, scale) and returns width/height in virtual UI units. It measures the supplied text literally (to size a styled run, measure its plain text; `IUiRichTextWidget` does this automatically). Use it to place a tag right after a prefix or right-align columns without guessing glyph widths:

```csharp
UiSize prefixSize = prefixLabel.MeasureText("+41–48% to Cold Resistance");
tagLabel.MoveTo(prefixLabel.Rect.X + prefixSize.Width + 6f, prefixLabel.Rect.Y);
```

  Call `MeasureText` on the game thread (UI event, key handler, or frame callback); it allocates and releases a temporary label internally, so cache results if measuring many times per frame. It works on `Label` controls (or any control with a configured text style); non-native/older-shim controls return `(0, 0)`.
- **Runtime text alignment:** `label.SetTextAlign(UiTextAlign.MiddleRight)` applies the same alignment field/setter as the `.ui` `text_align` property (`TopLeft`, `TopCentre`, `TopRight`, `MiddleLeft`, `MiddleCentre`, `MiddleRight`, `BottomLeft`, `BottomCentre`, `BottomRight`), so code-created rows, right-aligned table columns, and centred titles no longer need `.ui` label templates.

---

## 6. ARGB Colours

PoE 3.29 `.ui` colour syntax:

| Syntax | Meaning | Stock example |
|---|---|---|
| `rgb( r, g, b )` | Opaque RGB, channels `0..255`, comma-separated | `foreground_colour = rgb( 225, 225, 205 );` |
| `argb( a, r, g, b )` | **Alpha first** (`a=0` transparent, `a=255` opaque) | `background_colour = argb( 200, 0, 0, 0 );` |
| `Colours.<Name>` | Named stock palette colour | `foreground_colour = Colours.White;`, `pixel_border_colour = Colours.BorderColour;` |

`UiLayoutLinter` rejects `rgba(...)` (throws a native RuntimeError) and CSS `#RRGGBB` with `UI023`. Use `argb( a, r, g, b )` or `rgb( r, g, b )` instead. `pixel_border_colour` draws a stock one-pixel border; `background_colour` fills behind content; `caret_colour` colours `TextBox` carets.

---

## 7. DDS + `.dds.header` + `spritePatches` Workflow

PoE 3.29 streams textures as a **pair**: `<name>.dds` (DX10 DDS with mip chain) and `<name>.dds.header` (28-byte PoE header + embedded mip tail). A `.dds` without its `.dds.header` is reported by `UiLayoutLinter`/`DualModPackageValidator` as `UI026`. Mod assets must live under the mod payload's `Mods/<id>/` namespace (for example `client/Art/Textures/Mods/my-mod/Button.dds`).

1. **Export source art** as PNG/BMP/TGA/DDS with alpha (RGBA) at the pixel size you want in game (stock UI sprites are typically 32–512 px).
2. **Convert to a DDS pair** with the AssetPipeline `ui-sprite` command (default format `rgba8`, lossless; pass `--format bc3` or `bc7` for compressed alpha):
   ```bash
   dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
     ui-sprite --in ./art/button.png \
     --out ./client/Art/Textures/Mods/my-mod/Button.dds \
     --texture Art/Textures/Mods/my-mod/Button.dds \
     --name Art/2DArt/UIImages/Mods/my-mod/Button \
     --format rgba8 --json-out button.sprite.json
   ```
   This writes `Button.dds` and `Button.dds.header` and prints a ready-to-paste `nativeClient.spritePatches` entry (also saved to `button.sprite.json`):
   ```json
   {
     "name": "Art/2DArt/UIImages/Mods/my-mod/Button",
     "texture": "Art/Textures/Mods/my-mod/Button.dds",
     "x1": 0, "y1": 0, "x2": 64, "y2": 64
   }
   ```
3. **Declare the sprite in `mod.json`** under `nativeClient.spritePatches` (the JSON keys are `name`, `texture`, `x1`, `y1`, `x2`, `y2`). Waypoint merges these entries into `.merged-cache/art/uiimages1.txt` when the mod is installed. A mod copied by hand into `Mods/` without Waypoint will show blank sprites.
4. **Reference the sprite name in `.ui`**:
   ```ui
   begin Frame
       id = panel;
       background = "Art/2DArt/UIImages/Mods/my-mod/Panel", stretch;
       begin Button
           id = action;
           draw_mode = DrawModeStretched;
           normal_image = "Art/2DArt/UIImages/Mods/my-mod/Button";
           hover_image = "Art/2DArt/UIImages/Mods/my-mod/ButtonHover";
           pressed_image = "Art/2DArt/UIImages/Mods/my-mod/ButtonPressed";
       end
   end
   ```
5. **Or skip the sprite list for a single direct texture** and use `source_texture = "Art/Textures/Mods/my-mod/Picture.dds";` on a `Picture`. The `.dds` and `.dds.header` still both must be in the payload.
6. **Validate** with `nativemods validate <modDir>` or `UiLayoutLinter.Lint(...)`. `DualModPackageValidator` lints every payload `.ui` with the manifest's declared sprite names and checks declared mod sprite textures for the `.dds` + `.dds.header` pair (`UI025` missing asset, `UI026` missing `.dds.header`, `UI027` unsupported/malformed reference, `UI028` malformed border slot count).

### 9-Slice Border Helper (`ui-border` / `ui-sprite --border-slice`)

Given a 3x3 grid image (border pieces in the 8 cells, center ignored) or 8 separate slot images (TopLeft, Top, TopRight, Left, Right, BottomLeft, Bottom, BottomRight), the builder emits one 3x3 atlas DDS pair, 8 `spritePatches` entries, and a ready-to-paste `border` snippet:

```bash
# 3x3 grid atlas
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  ui-border --in ./art/border-grid.png \
  --out ./client/Art/Textures/Mods/my-mod/Border.dds \
  --texture Art/Textures/Mods/my-mod/Border.dds \
  --name Art/2DArt/UIImages/Mods/my-mod/Border \
  --json-out border.sprites.json

# Or 8 separate slot PNGs (comma-separated, in border order)
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  ui-border --in './art/tl.png,./art/t.png,./art/tr.png,./art/l.png,./art/r.png,./art/bl.png,./art/b.png,./art/br.png' \
  --out ./client/Art/Textures/Mods/my-mod/Border.dds \
  --texture Art/Textures/Mods/my-mod/Border.dds \
  --name Art/2DArt/UIImages/Mods/my-mod/Border

# Same 3x3 grid mode through ui-sprite
dotnet run --project src/LocalExile.Client.AssetPipeline -c Release -- \
  ui-sprite --border-slice --in ./art/border-grid.png \
  --out ./client/Art/Textures/Mods/my-mod/Border.dds \
  --texture Art/Textures/Mods/my-mod/Border.dds \
  --name Art/2DArt/UIImages/Mods/my-mod/Border
```

The emitted snippet has the stock order:

```ui
border = normal,
    "Art/2DArt/UIImages/Mods/my-mod/BorderTopLeft", "Art/2DArt/UIImages/Mods/my-mod/BorderTop", "Art/2DArt/UIImages/Mods/my-mod/BorderTopRight",
    "Art/2DArt/UIImages/Mods/my-mod/BorderLeft", "Art/2DArt/UIImages/Mods/my-mod/BorderRight",
    "Art/2DArt/UIImages/Mods/my-mod/BorderBottomLeft", "Art/2DArt/UIImages/Mods/my-mod/BorderBottom", "Art/2DArt/UIImages/Mods/my-mod/BorderBottomRight";
```

---

## 8. Mapping a Browser Mockup to 1600-High Virtual Units

PoE lays `.ui` controls out in a **virtual coordinate space 1600 units high** (independent of actual resolution). At runtime the engine scales that space to the window: at 720p the factor is 0.45× (720/1600), at 1080p 0.675× (1080/1600). The virtual **width** depends on aspect ratio (about 2844 units at 16:9); do not hardcode a fixed pixel width for the window — use `float`/relative widths where possible.

To convert a browser mockup (any height) into virtual units:

```text
virtual_units = mockup_pixels × (1600 / mockup_height)
```

| Mockup height | Multiply mockup pixels by |
|---|---|
| 720 px | 2.2222 |
| 900 px | 1.7778 |
| 1080 px (1920×1080) | 1.4815 |
| 1440 px | 1.1111 |

Example: a 1920×1080 mockup with a 220×44 px button at (960, 600) and 18 px text:

- Button size: `220 × 1.4815 ≈ 326`, `44 × 1.4815 ≈ 65` → `size = 326, 65;`
- Button top-left: `960 × 1.4815 ≈ 1422`, `600 × 1.4815 ≈ 889` → `location = 1422, 889;`
- Font size: `18 × 1.4815 ≈ 27` → `font = Fonts.NormalSC, 27, false, false;` or `font_size = 27;`
- Root window: `1920 × 1.4815 ≈ 2844` wide × `1600` high → use `aspect_mode = scaley;`, `size = 1200, 800;`, `float = centre;` for a centered dialog; `x`/`y`/`width`/`height` and `margin`/`padding` also use these virtual units.

Stock scaling values for the root `Frame`: `aspect_mode = scaley;` (scale vertically, stock `confirmationwindow.ui`/`escapemenu.ui`) or `aspect_mode = scaleboth;` (stock character panels).

---

## 9. Linter Diagnostic Codes for UI Assets

| Code | Meaning |
|---|---|
| `UI025` | Mod-referenced image asset (`background`, `source`, `source_texture`, `normal_image`/`hover_image`/`pressed_image`, `border`, or a declared `spritePatches` texture) was not found in the mod payload / declared sprites. Stock-only sprite names are not flagged. |
| `UI026` | A referenced mod `.dds` texture exists but its matching `.dds.header` is missing from the payload. |
| `UI027` | Malformed or unsupported image reference (unquoted/empty value, unsupported extension such as `.png`, unsupported name/mode, path traversal, or malformed border slot). |
| `UI028` | `border` does not contain a style plus exactly 8 sprite slots. |

Related `.ui` safety codes: `UI002` leading `<DEFINITIONS>`, `UI004`/`UI009`/`UI010` parser syntax, `UI006` unknown control, `UI008` `Picture` + `margin` inside `StackLayout` hang, `UI013` unknown property, `UI016` duplicate sibling id, `UI018` quoted id, `UI020`–`UI024` const/colour/id rules.
