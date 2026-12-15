#!/usr/bin/env bash
# Regenerate the UiShowcase example's DDS + .dds.header pairs from the committed PNG art.
# Usage: ./examples/UiShowcase/tools/build-assets.sh [--regen-png]
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
REPO="$(cd "${ROOT}/../.." && pwd)"
if [[ "${1:-}" == "--regen-png" ]]; then
  python3 "${ROOT}/tools/generate_art.py"
fi
dotnet build "${REPO}/src/LocalExile.Client.AssetPipeline/LocalExile.Client.AssetPipeline.csproj" -c Release --nologo -v minimal >/dev/null
DLL="${REPO}/src/LocalExile.Client.AssetPipeline/bin/Release/net10.0/LocalExile.Client.AssetPipeline.dll"
SRC="${ROOT}/art-src"
DST="${ROOT}/client/Art/Textures/Mods/ui-showcase"
TEX="Art/Textures/Mods/ui-showcase"
ART="Art/2DArt/UIImages/Mods/ui-showcase"
mkdir -p "${DST}"
dotnet "${DLL}" ui-border --in "${SRC}/panel_border_grid.png" --out "${DST}/PanelBorder.dds" --texture "${TEX}/PanelBorder.dds" --name "${ART}/PanelBorder" >/dev/null
for pair in \
  panel_tile:PanelTile diamond_gold:DiamondGold divider_gradient:DividerGradient \
  button_normal:ButtonNormal button_hover:ButtonHover button_pressed:ButtonPressed badge_diamond:BadgeDiamond; do
  src="${pair%%:*}"; name="${pair##*:}"
  dotnet "${DLL}" ui-sprite --in "${SRC}/${src}.png" --out "${DST}/${name}.dds" --texture "${TEX}/${name}.dds" --name "${ART}/${name}" >/dev/null
done
echo "Rebuilt UiShowcase DDS pairs in ${DST}"
