# UiShowcase — Native UI Extensibility Example

Client-only LECE example that exercises all three native UI extensibility tiers in one panel:

- **Tier 1 — styling & assets:** `client/Art/Textures/Mods/ui-showcase/*.dds` + `.dds.header` pairs generated with `AssetPipeline` `ui-sprite`/`ui-border`; 9-slice `border`, tiled `background`, `Button`/`ImageButton` state art, glow/outline text, sprite diamond and gradient divider; declared in `nativeClient.spritePatches`.
- **Tier 2 — native custom font, runtime binding & rich text:** `nativeClient.uiFonts` merges `OpenSans-Bold.ttf` (with `OpenSans-OFL.txt` license) into `.merged-cache/Metadata/UI/UISettings.xml`; the `.ui` title and runtime-created labels bind stock (`Fonts.Normal`, `Fonts.NormalSC`) and custom (`Fonts.UiShowcaseTitle`) faces through `IUiControl.SetFont` / `SetFontSize`; the runtime summary line uses `UiRichText` multi-colour runs in one Label.
- **Tier 3 — runtime shapes/widgets + hybrid custom draw:** C# creates a generated-DDS rounded panel with soft shadow (`IUiService.CreatePanel`), diamond/gradient/line pictures (`IUiService.Shapes`), runtime `Label` captions with native font binding and rich-text runs, a live progress bar (`CreateProgressBar`), and an interactive drag slider (`CreateSlider`); `ShowcaseGauge` implements `ICustomUiDrawable` to draw vector bars, a polyline/sine wave, diamond and text over a native `ShowcaseGauge` Frame.
- **Runtime extensibility additions:** custom draggable window chrome (`CreateWindowChrome`), `.ui` TextBox with runtime `Placeholder`, runtime Frame background texture + 8-slot border sprite swap + `SetAutoSize`, stock item-art preview (`CreateItemPreview` for Chaos Orb), interactive/wrapped rich-text widgets (`CreateRichText`), a styled 4-tab strip (`CreateTabStrip`), styled select (`CreateSelect`) and checkboxes (`CreateStyledCheckBox`).

## Preview

![UiShowcase live panel](../../screenshots/ui-showcase-live.png)

## Build

```bash
dotnet build examples/UiShowcase/Client/UiShowcase.Client.csproj -c Release
./examples/UiShowcase/tools/build-assets.sh          # regenerate DDS pairs from committed art-src PNGs
```

The committed DDS pairs and manifest are ready to install. Install/deploy with Waypoint or the CLI (which also merges `uiFonts` and `spritePatches` into `.merged-cache`):

```bash
# stage a package folder with the built client DLL beside mod.json
mkdir -p /tmp/ui-showcase-package && cp examples/UiShowcase/mod.json /tmp/ui-showcase-package/ \
  && cp -r examples/UiShowcase/client /tmp/ui-showcase-package/ \
  && cp examples/UiShowcase/Client/bin/Release/net10.0/ui-showcase.Client.dll /tmp/ui-showcase-package/
dotnet run --project src/LocalExile.Client.Cli -c Release -- deploy /tmp/ui-showcase-package \
  --target <LocalExileRoot> --stock <LocalExileRoot>/Client
```

The panel opens automatically a moment after entering the game world.

## Live verification

`scripts/run-ui-showcase-proton.sh` deploys the showcase into an isolated target, launches LocalExile on an Xvfb virtual display through Proton, logs in, screenshots the live panel, and restores the game client files. It stages into a temporary folder and backs up/restores any pre-existing `Client/version.dll`, `Client/LocalExile.ClientHost.dll`, `Mods/`, and `characters.db*` files.

```bash
./scripts/run-ui-showcase-proton.sh --rebuild --soak-seconds 4
```

The screenshot is written to `build/ui-showcase-proton-logs/<run>/screenshots/03-ui-showcase.png`.

## Layout

- `mod.json` — manifest (`spritePatches`, `uiFonts`, `customControls`).
- `client/Metadata/UI/Mods/showcase/Showcase.ui` — UTF-16LE BOM + CRLF native layout.
- `client/Art/Textures/Mods/ui-showcase/` — generated UI `.dds` + `.dds.header` assets.
- `client/Art/2DArt/Fonts/Mods/ui-showcase/` — Open Sans Bold font file (OFL, see `OpenSans-OFL.txt`).
- `Client/UiShowcaseClientMod.cs` — runtime labels/widgets, window chrome, pointer/rich-text widgets, styled controls, item preview + `ICustomUiDrawable` gauge.
- `tools/generate_art.py`, `tools/build-assets.sh` — reproducible PNG → DDS asset pipeline.
