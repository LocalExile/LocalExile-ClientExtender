#!/usr/bin/env bash
# Reproducible Win64 cross-compilation and .NET 10 self-contained staging script
# for the LocalExile NativeMods Script Extender.
#
# Outputs into: <repo>/dist/win-x64/
#   - LocalExile.ClientHost.dll
#   - version.dll
#   - r1_wine_smoke.exe
#   - hostfxr.dll, coreclr.dll, LocalExile.Client.Host.dll, LocalExile.Client.Host.runtimeconfig.json, ...
#   - addresses/{3.29.3d.json,3.29.3c.json,3.29.3c-328126.json}
#   - Mods/harvest-garden/{mod.json,harvest-garden.Client.dll,client/...}

set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
NATIVE_SRC="${REPO_ROOT}/src/native-shim"
NATIVE_BUILD="${REPO_ROOT}/build/native-shim-win64"
STAGE_DIR="${REPO_ROOT}/dist/win-x64"

echo "==> [1/5] Cross-compiling Win64 native shim (MinGW-w64 x86_64)..."
cmake -S "${NATIVE_SRC}" -B "${NATIVE_BUILD}" \
    -DCMAKE_TOOLCHAIN_FILE="${NATIVE_SRC}/cmake/mingw-w64-x86_64.cmake" \
    -DCMAKE_BUILD_TYPE=Release \
    -DBUILD_TESTING=ON
cmake --build "${NATIVE_BUILD}" --parallel "$(nproc)"

echo "==> [2/5] Publishing self-contained win-x64 .NET 10 managed host..."
rm -rf "${STAGE_DIR}"
mkdir -p "${STAGE_DIR}"
dotnet publish "${REPO_ROOT}/src/LocalExile.Client.Host/LocalExile.Client.Host.csproj" \
    -c Release \
    -r win-x64 \
    --self-contained true \
    -o "${STAGE_DIR}"

echo "==> [3/5] Staging Win64 native binaries, address libraries, and HarvestGarden client mod..."
cp "${NATIVE_BUILD}/LocalExile.ClientHost.dll" "${STAGE_DIR}/LocalExile.ClientHost.dll"
cp "${NATIVE_BUILD}/version.dll" "${STAGE_DIR}/version.dll"
cp "${NATIVE_BUILD}/r1_wine_smoke.exe" "${STAGE_DIR}/r1_wine_smoke.exe"

mkdir -p "${STAGE_DIR}/addresses"
cp "${REPO_ROOT}/data/addresses/3.29.3d.json" "${STAGE_DIR}/addresses/3.29.3d.json"
cp "${REPO_ROOT}/data/addresses/3.29.3c.json" "${STAGE_DIR}/addresses/3.29.3c.json"
cp "${REPO_ROOT}/data/addresses/3.29.3c-328126.json" "${STAGE_DIR}/addresses/3.29.3c-328126.json"

dotnet build "${REPO_ROOT}/examples/DualMod.HarvestGarden/Client/DualMod.HarvestGarden.Client.csproj" -c Release
GARDEN_MOD_DIR="${STAGE_DIR}/Mods/harvest-garden"
mkdir -p "${GARDEN_MOD_DIR}"
cp "${REPO_ROOT}/examples/DualMod.HarvestGarden/mod.json" "${GARDEN_MOD_DIR}/mod.json"
cp "${REPO_ROOT}/examples/DualMod.HarvestGarden/Client/bin/Release/net10.0/harvest-garden.Client.dll" \
   "${GARDEN_MOD_DIR}/harvest-garden.Client.dll"
cp -r "${REPO_ROOT}/examples/DualMod.HarvestGarden/client" "${GARDEN_MOD_DIR}/client"

echo "==> [4/5] Verifying staged Win64 bundle completeness..."
REQUIRED_FILES=(
    "LocalExile.ClientHost.dll"
    "version.dll"
    "r1_wine_smoke.exe"
    "hostfxr.dll"
    "coreclr.dll"
    "LocalExile.Client.Host.dll"
    "LocalExile.Client.Host.runtimeconfig.json"
    "LocalExile.Client.Sdk.dll"
    "LocalExile.Client.Waypoint.dll"
    "LocalExile.Client.AssetPipeline.dll"
    "addresses/3.29.3d.json"
    "addresses/3.29.3c.json"
    "addresses/3.29.3c-328126.json"
    "Mods/harvest-garden/mod.json"
    "Mods/harvest-garden/harvest-garden.Client.dll"
)
for rel in "${REQUIRED_FILES[@]}"; do
    if [[ ! -f "${STAGE_DIR}/${rel}" ]]; then
        echo "ERROR: Missing required staged artifact: ${STAGE_DIR}/${rel}" >&2
        exit 1
    fi
done

echo "==> [5/5] Auditing Win64 PE imports & exports with x86_64-w64-mingw32-objdump -p..."
for dll in "LocalExile.ClientHost.dll" "version.dll"; do
    echo "--- ${dll} imports ---"
    IMPORTS="$(x86_64-w64-mingw32-objdump -p "${STAGE_DIR}/${dll}" | grep -E "DLL Name:" || true)"
    echo "${IMPORTS}"
    if echo "${IMPORTS}" | grep -iE "libgcc|libstdc\+\+|libwinpthread" >/dev/null; then
        echo "ERROR: ${dll} has forbidden non-system MinGW runtime DLL dependencies!" >&2
        exit 1
    fi
done

SHIM_PE="$(x86_64-w64-mingw32-objdump -p "${STAGE_DIR}/LocalExile.ClientHost.dll")"
VER_PE="$(x86_64-w64-mingw32-objdump -p "${STAGE_DIR}/version.dll")"
grep -q "LocalExileClientHost_ImportAnchor" <<< "${SHIM_PE}"
grep -q "nm_get_abi_table" <<< "${SHIM_PE}"
grep -q "nm_register_file_overlay_dir" <<< "${SHIM_PE}"
grep -q "nm_audio_play_ogg" <<< "${SHIM_PE}"
grep -q "nm_ui_create_window" <<< "${SHIM_PE}"
for ov_export in \
    nm_action_register_alias \
    nm_action_unregister \
    nm_action_query_hash \
    nm_action_list_registered \
    nm_action_subscribe_adapter \
    nm_action_set_projectile_policy \
    nm_action_set_animation_override \
    nm_action_clear_override \
    nm_action_get_diagnostics \
    nm_test_dispatch_action_lifecycle \
    nm_test_eval_projectile_policy \
    nm_test_eval_animation_override \
    nm_overlay_get_state \
    nm_overlay_set_visible \
    nm_overlay_set_config \
    nm_overlay_submit_frame \
    nm_overlay_poll_events \
    nm_overlay_upload_texture \
    nm_overlay_destroy_texture \
    nm_overlay_request_screenshot \
    nm_overlay_read_screenshot \
    nm_overlay_read_logs \
    nm_overlay_set_window_mode \
    nm_overlay_send_input \
    nm_ui_create_control_by_name \
    nm_ui_set_font \
    nm_ui_set_control_color \
    nm_ui_measure_text \
    nm_ui_set_text_align \
    nm_ui_set_button_state_image \
    nm_ui_set_background_texture \
    nm_ui_set_border_sprites \
    nm_ui_set_auto_size \
    nm_ui_textbox_set_empty_text; do
    if ! grep -qw "${ov_export}" <<< "${SHIM_PE}"; then
        echo "ERROR: LocalExile.ClientHost.dll is missing required shim export: ${ov_export}" >&2
        exit 1
    fi
done
for ver_export in \
    GetFileVersionInfoA \
    GetFileVersionInfoByHandle \
    GetFileVersionInfoExA \
    GetFileVersionInfoExW \
    GetFileVersionInfoSizeA \
    GetFileVersionInfoSizeExA \
    GetFileVersionInfoSizeExW \
    GetFileVersionInfoSizeW \
    GetFileVersionInfoW \
    VerFindFileA \
    VerFindFileW \
    VerInstallFileA \
    VerInstallFileW \
    VerLanguageNameA \
    VerLanguageNameW \
    VerQueryValueA \
    VerQueryValueW; do
    if ! grep -qw "${ver_export}" <<< "${VER_PE}"; then
        echo "ERROR: version.dll is missing required export: ${ver_export}" >&2
        exit 1
    fi
done

echo "==> Win64 build & staging complete: ${STAGE_DIR}"
