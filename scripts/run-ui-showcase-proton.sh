#!/usr/bin/env bash
# Isolated Xvfb live verification for examples/UiShowcase on LocalExile 3.29.3d under Proton.
# Safety: uses Xvfb >=50, launches only LocalExile scripts/dev/live.ps1, snapshots/restores
# Game.exe / Game.patched.exe / Mods/ / characters.db*, and cleans all staged files on exit.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"

DISPLAY_NUM=95
LOCALEXILE_DIR="/home/nam/Git/LocalExile"
DIST_DIR="${REPO_ROOT}/dist/win-x64"
LOG_DIR="${REPO_ROOT}/build/ui-showcase-proton-logs"
REBUILD=0
DRY_RUN=0
SOAK_SECONDS=8

usage() {
    cat <<'USAGE'
Usage: ./scripts/run-ui-showcase-proton.sh [options]
  --display <N>             Preferred Xvfb display >= 50 (default: 95; auto-increments)
  --localexile-dir <path>   LocalExile checkout (default: /home/nam/Git/LocalExile)
  --dist-dir <path>         Win64 LECE bundle (default: <repo>/dist/win-x64)
  --log-dir <path>          Log output directory (default: <repo>/build/ui-showcase-proton-logs)
  --soak-seconds <N>        Extra seconds after opening the panel (default: 8)
  --rebuild                 Build win-x64 bundle and UiShowcase before launching
  --dry-run                 Validate paths/tools and print the plan without writing
  -h, --help                Show help
USAGE
}
while [[ $# -gt 0 ]]; do
    case "$1" in
        --display) DISPLAY_NUM="$2"; shift 2 ;;
        --localexile-dir) LOCALEXILE_DIR="$2"; shift 2 ;;
        --dist-dir) DIST_DIR="$2"; shift 2 ;;
        --log-dir) LOG_DIR="$2"; shift 2 ;;
        --soak-seconds) SOAK_SECONDS="$2"; shift 2 ;;
        --rebuild) REBUILD=1; shift ;;
        --dry-run) DRY_RUN=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "ERROR: Unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

if ! [[ "${DISPLAY_NUM}" =~ ^[1-9][0-9]*$ ]] || (( 10#${DISPLAY_NUM} < 50 )); then
    echo "ERROR: --display must be >= 50 without leading zeros" >&2; exit 2
fi
while [[ -S "/tmp/.X11-unix/X${DISPLAY_NUM}" || -f "/tmp/.X${DISPLAY_NUM}-lock" ]]; do
    DISPLAY_NUM=$((10#${DISPLAY_NUM} + 1))
done

REQUIRED_TOOLS=(pwsh umu-run Xvfb xdotool ffmpeg import magick python3 sha256sum dotnet)
for cmd in "${REQUIRED_TOOLS[@]}"; do
    command -v "${cmd}" >/dev/null 2>&1 || { echo "ERROR: Required command not found: ${cmd}" >&2; exit 1; }
done
for f in "${LOCALEXILE_DIR}/scripts/dev/live.ps1" "${LOCALEXILE_DIR}/Client/Game.exe" "${LOCALEXILE_DIR}/Client/Game.patched.exe"; do
    [[ -f "${f}" ]] || { echo "ERROR: Missing ${f}" >&2; exit 1; }
done
LOCALEXILE_DIR="$(cd "${LOCALEXILE_DIR}" && pwd)"
CLIENT_DIR="${LOCALEXILE_DIR}/Client"
GAME_EXE="${CLIENT_DIR}/Game.exe"
GAME_PATCHED_EXE="${CLIENT_DIR}/Game.patched.exe"
LIVE_PS1="${LOCALEXILE_DIR}/scripts/dev/live.ps1"
SHOWCASE_DIR="${REPO_ROOT}/examples/UiShowcase"
SHOWCASE_CSPROJ="${SHOWCASE_DIR}/Client/UiShowcase.Client.csproj"
CLI_CSPROJ="${REPO_ROOT}/src/LocalExile.Client.Cli/LocalExile.Client.Cli.csproj"

if [[ "${DRY_RUN}" -eq 1 ]]; then
    echo "==> UiShowcase Xvfb Proton Runner [DRY RUN]"
    echo "    Display: :${DISPLAY_NUM} (1280x720x24, Wayland/Hyprland stripped)"
    echo "    LocalExile: ${LOCALEXILE_DIR}"
    echo "    Dist bundle: ${DIST_DIR}"
    echo "    Showcase: ${SHOWCASE_DIR}"
    echo "    Log dir: ${LOG_DIR}"
    exit 0
fi

if [[ "${REBUILD}" -eq 1 || ! -f "${DIST_DIR}/LocalExile.ClientHost.dll" || ! -f "${DIST_DIR}/LocalExile.Client.Host.dll" ]]; then
    echo "==> Building Win64 LECE bundle..."
    "${REPO_ROOT}/scripts/build-win64.sh"
fi
DIST_DIR="$(cd "${DIST_DIR}" && pwd)"
echo "==> Building UiShowcase and CLI..."
dotnet build "${SHOWCASE_CSPROJ}" -c Release --nologo -v minimal
dotnet build "${CLI_CSPROJ}" -c Release --nologo -v minimal

mkdir -p "${LOG_DIR}"
RUN_ID="$(date +%Y%m%d-%H%M%S)-$$"
RUN_LOG_DIR="${LOG_DIR}/${RUN_ID}"
SCREENSHOT_DIR="${RUN_LOG_DIR}/screenshots"
mkdir -p "${RUN_LOG_DIR}" "${SCREENSHOT_DIR}"

GAME_EXE_SHA_BEFORE="$(sha256sum "${GAME_EXE}" | awk '{print $1}')"
GAME_PATCHED_SHA_BEFORE="$(sha256sum "${GAME_PATCHED_EXE}" | awk '{print $1}')"
MODS_SNAPSHOT_BEFORE="$(find "${LOCALEXILE_DIR}/Mods" -maxdepth 4 -printf '%P %y\n' 2>/dev/null | sort || true)"
CHAR_DB_BACKUP_DIR="${RUN_LOG_DIR}/char-db-backup"
mkdir -p "${CHAR_DB_BACKUP_DIR}"
for dbf in "${LOCALEXILE_DIR}/data/characters.db" "${LOCALEXILE_DIR}/data/characters.db-wal" "${LOCALEXILE_DIR}/data/characters.db-shm"; do
    [[ -f "${dbf}" ]] && cp -a "${dbf}" "${CHAR_DB_BACKUP_DIR}/"
done

CLIENT_BACKUP_DIR="${RUN_LOG_DIR}/client-file-backup"
mkdir -p "${CLIENT_BACKUP_DIR}"
HAD_VERSION_DLL=0
HAD_CLIENT_HOST=0
if [[ -f "${CLIENT_DIR}/version.dll" ]]; then cp -a "${CLIENT_DIR}/version.dll" "${CLIENT_BACKUP_DIR}/version.dll"; HAD_VERSION_DLL=1; fi
if [[ -f "${CLIENT_DIR}/LocalExile.ClientHost.dll" ]]; then cp -a "${CLIENT_DIR}/LocalExile.ClientHost.dll" "${CLIENT_BACKUP_DIR}/LocalExile.ClientHost.dll"; HAD_CLIENT_HOST=1; fi
VERSION_DLL_SHA_BEFORE="$(sha256sum "${CLIENT_DIR}/version.dll" 2>/dev/null | awk '{print $1}' || true)"
CLIENT_HOST_SHA_BEFORE="$(sha256sum "${CLIENT_DIR}/LocalExile.ClientHost.dll" 2>/dev/null | awk '{print $1}' || true)"

STAGE_DIR="${LOCALEXILE_DIR}/data/ui-showcase-stage-${RUN_ID}"
RUNNER_SCRIPT="${STAGE_DIR}/showcase-client-runner.sh"
SHIM_LOG_LINUX="${STAGE_DIR}/nativemods-shim.log"
LE_ROOT="${STAGE_DIR}/le-root"
XVFB_PID=""
LIVE_STARTED=0
CLEANED_UP=0
STAGED_CLIENT_FILES=()

to_wine_path() { printf 'Z:%s' "${1//\//\\}"; }

focus_poe_window() {
    local wid
    wid="$(DISPLAY=":${DISPLAY_NUM}" xdotool search --name "Path of Exile" 2>/dev/null | head -n 1 || true)"
    [[ -n "${wid}" ]] || return 1
    DISPLAY=":${DISPLAY_NUM}" xdotool windowactivate "${wid}" 2>/dev/null || true
    DISPLAY=":${DISPLAY_NUM}" xdotool windowfocus "${wid}" 2>/dev/null || true
    echo "${wid}"
}

capture_screenshot() {
    local name="$1" out_png="${SCREENSHOT_DIR}/$1.png"
    if ! DISPLAY=":${DISPLAY_NUM}" ffmpeg -y -loglevel error -f x11grab -video_size 1280x720 -i ":${DISPLAY_NUM}.0" -frames:v 1 "${out_png}" 2>/dev/null; then
        DISPLAY=":${DISPLAY_NUM}" import -window root "${out_png}" 2>/dev/null || return 1
    fi
    echo "    [shot] ${out_png} ($(wc -c < "${out_png}" 2>/dev/null || echo 0) bytes)"
}

cleanup() {
    local exit_code=$?
    [[ "${CLEANED_UP}" -eq 1 ]] && return
    CLEANED_UP=1
    trap '' INT TERM
    set +e
    echo "==> Cleaning up..."
    if [[ "${LIVE_STARTED}" -eq 1 ]]; then
        (cd "${LOCALEXILE_DIR}" && pwsh -NoProfile -File "${LIVE_PS1}" -Stop) >/dev/null 2>&1 || true
        for _ in $(seq 1 20); do pgrep -f "${GAME_PATCHED_EXE}" >/dev/null 2>&1 || break; sleep 0.25; done
        pkill -TERM -f "${GAME_PATCHED_EXE}" >/dev/null 2>&1 || true
        sleep 0.5
    fi
    [[ -n "${XVFB_PID}" ]] && { kill "${XVFB_PID}" >/dev/null 2>&1 || true; wait "${XVFB_PID}" >/dev/null 2>&1 || true; }
    if [[ -f "${SHIM_LOG_LINUX}" ]]; then cp -f "${SHIM_LOG_LINUX}" "${RUN_LOG_DIR}/nativemods-shim.log" 2>/dev/null || true; fi
    for f in "${STAGED_CLIENT_FILES[@]}"; do rm -f "${f}" 2>/dev/null || true; done
    if [[ "${HAD_VERSION_DLL}" -eq 1 ]]; then cp -a "${CLIENT_BACKUP_DIR}/version.dll" "${CLIENT_DIR}/version.dll" 2>/dev/null || true; fi
    if [[ "${HAD_CLIENT_HOST}" -eq 1 ]]; then cp -a "${CLIENT_BACKUP_DIR}/LocalExile.ClientHost.dll" "${CLIENT_DIR}/LocalExile.ClientHost.dll" 2>/dev/null || true; fi
    rm -f "${CLIENT_DIR}/nativemods-shim.log" 2>/dev/null || true
    rm -f "${LOCALEXILE_DIR}/data/characters.db-wal" "${LOCALEXILE_DIR}/data/characters.db-shm" 2>/dev/null || true
    for dbf in "${CHAR_DB_BACKUP_DIR}"/characters.db*; do [[ -f "${dbf}" ]] && cp -a "${dbf}" "${LOCALEXILE_DIR}/data/" 2>/dev/null || true; done
    rm -rf "${STAGE_DIR}" 2>/dev/null || true
    local restore_ok=1 sha_game_after sha_pat_after mods_after
    sha_game_after="$(sha256sum "${GAME_EXE}" | awk '{print $1}')"
    sha_pat_after="$(sha256sum "${GAME_PATCHED_EXE}" | awk '{print $1}')"
    mods_after="$(find "${LOCALEXILE_DIR}/Mods" -maxdepth 4 -printf '%P %y\n' 2>/dev/null | sort || true)"
    [[ "${sha_game_after}" == "${GAME_EXE_SHA_BEFORE}" ]] || { echo "CRITICAL: Game.exe changed" >&2; restore_ok=0; }
    [[ "${sha_pat_after}" == "${GAME_PATCHED_SHA_BEFORE}" ]] || { echo "CRITICAL: Game.patched.exe changed" >&2; restore_ok=0; }
    if [[ "${HAD_VERSION_DLL}" -eq 1 ]]; then
        [[ "$(sha256sum "${CLIENT_DIR}/version.dll" 2>/dev/null | awk '{print $1}')" == "${VERSION_DLL_SHA_BEFORE}" ]] || { echo "CRITICAL: pre-existing version.dll not restored" >&2; restore_ok=0; }
    else
        [[ ! -e "${CLIENT_DIR}/version.dll" ]] || { echo "CRITICAL: staged version.dll remains" >&2; restore_ok=0; }
    fi
    if [[ "${HAD_CLIENT_HOST}" -eq 1 ]]; then
        [[ "$(sha256sum "${CLIENT_DIR}/LocalExile.ClientHost.dll" 2>/dev/null | awk '{print $1}')" == "${CLIENT_HOST_SHA_BEFORE}" ]] || { echo "CRITICAL: pre-existing LocalExile.ClientHost.dll not restored" >&2; restore_ok=0; }
    else
        [[ ! -e "${CLIENT_DIR}/LocalExile.ClientHost.dll" ]] || { echo "CRITICAL: staged LocalExile.ClientHost.dll remains" >&2; restore_ok=0; }
    fi
    [[ "${mods_after}" == "${MODS_SNAPSHOT_BEFORE}" ]] || { echo "CRITICAL: LocalExile/Mods changed" >&2; restore_ok=0; }
    if [[ "${restore_ok}" -eq 1 ]]; then echo "==> LocalExile Client/ & Mods/ restored cleanly."; else exit_code=1; fi
    echo "    Logs: ${RUN_LOG_DIR}"
    exit "${exit_code}"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

echo "==> UiShowcase Proton Runner (display=:${DISPLAY_NUM})"
echo "    Staging: ${STAGE_DIR}"
mkdir -p "${STAGE_DIR}/host" "${STAGE_DIR}/server-mods" "${LE_ROOT}"

echo "==> [1/6] Installing UiShowcase into isolated target (rebuilds .merged-cache for fonts + sprites)..."
SHOWCASE_PACKAGE="${STAGE_DIR}/package"
mkdir -p "${SHOWCASE_PACKAGE}"
cp -f "${SHOWCASE_DIR}/mod.json" "${SHOWCASE_PACKAGE}/mod.json"
cp -a "${SHOWCASE_DIR}/client" "${SHOWCASE_PACKAGE}/client"
cp -f "${SHOWCASE_DIR}/Client/bin/Release/net10.0/ui-showcase.Client.dll" "${SHOWCASE_PACKAGE}/ui-showcase.Client.dll"
dotnet run --project "${CLI_CSPROJ}" -c Release --no-build -- deploy \
    "${SHOWCASE_PACKAGE}" --target "${LE_ROOT}" --stock "${CLIENT_DIR}" >"${RUN_LOG_DIR}/deploy.log" 2>&1 \
    || { cat "${RUN_LOG_DIR}/deploy.log" >&2; exit 1; }
MODS_STAGE="${LE_ROOT}/Client/Mods"
MERGED_CACHE="${MODS_STAGE}/.merged-cache"
[[ -f "${MODS_STAGE}/ui-showcase/mod.json" && -f "${MERGED_CACHE}/Metadata/UI/UISettings.xml" && -f "${MERGED_CACHE}/art/uiimages1.txt" ]] \
    || { echo "ERROR: deploy did not produce expected mod + merged-cache files" >&2; find "${LE_ROOT}" -maxdepth 5 -type f >&2; exit 1; }

echo "==> [2/6] Staging Win64 host + overlays..."
cp -a "${DIST_DIR}/." "${STAGE_DIR}/host/"
cp "${DIST_DIR}/LocalExile.ClientHost.dll" "${CLIENT_DIR}/LocalExile.ClientHost.dll"
STAGED_CLIENT_FILES+=("${CLIENT_DIR}/LocalExile.ClientHost.dll")
cp "${DIST_DIR}/version.dll" "${CLIENT_DIR}/version.dll"
STAGED_CLIENT_FILES+=("${CLIENT_DIR}/version.dll")
: > "${SHIM_LOG_LINUX}"

echo "==> [3/6] Starting isolated Xvfb :${DISPLAY_NUM}..."
Xvfb ":${DISPLAY_NUM}" -screen 0 1280x720x24 +extension GLX +extension RANDR +render -noreset >"${RUN_LOG_DIR}/xvfb.log" 2>&1 &
XVFB_PID=$!
for _ in $(seq 1 40); do [[ -S "/tmp/.X11-unix/X${DISPLAY_NUM}" ]] && break; kill -0 "${XVFB_PID}" 2>/dev/null || { echo "ERROR: Xvfb exited" >&2; exit 1; }; sleep 0.1; done
[[ -S "/tmp/.X11-unix/X${DISPLAY_NUM}" ]] || { echo "ERROR: Xvfb timeout" >&2; exit 1; }

echo "==> [4/6] Writing isolated runner script..."
HOST_DIR_WINE="$(to_wine_path "${STAGE_DIR}/host")"
ADDR_DIR_WINE="$(to_wine_path "${STAGE_DIR}/host/addresses")"
MODS_DIR_WINE="$(to_wine_path "${MODS_STAGE}")"
MERGED_WINE="$(to_wine_path "${MERGED_CACHE}")"
LOG_PATH_WINE="$(to_wine_path "${SHIM_LOG_LINUX}")"
{
    printf '%s\n' '#!/usr/bin/env bash' 'set -euo pipefail'
    for v in WAYLAND_DISPLAY HYPRLAND_INSTANCE_SIGNATURE HYPRLAND_CMD XDG_CURRENT_DESKTOP XDG_SESSION_DESKTOP XDG_SESSION_TYPE XDG_BACKEND SDL_VIDEODRIVER GDK_BACKEND QT_QPA_PLATFORM; do printf 'unset %s\n' "$v"; done
    printf 'export DISPLAY=%q\n' ":${DISPLAY_NUM}"
    printf '%s\n' 'export PROTON_ENABLE_WAYLAND=0'
    printf 'export NATIVEMODS_HOST_DIR=%q\n' "${HOST_DIR_WINE}"
    printf 'export NATIVEMODS_ADDRESSES_DIR=%q\n' "${ADDR_DIR_WINE}"
    printf 'export NATIVEMODS_MODS_DIR=%q\n' "${MODS_DIR_WINE}"
    printf 'export NATIVEMODS_OVERLAY_DIR=%q\n' "${MERGED_WINE}"
    printf 'export NATIVEMODS_LOG_PATH=%q\n' "${LOG_PATH_WINE}"
    printf '%s\n' 'export WINEDLLOVERRIDES="${WINEDLLOVERRIDES:+${WINEDLLOVERRIDES};}version=n,b"'
    printf '%s\n' 'exec umu-run "$@" --nologo --disable-assert-box'
} > "${RUNNER_SCRIPT}"
chmod +x "${RUNNER_SCRIPT}"

echo "==> [5/6] Launching LocalExile via live.ps1..."
CLIENT_LOG_FILE="${CLIENT_DIR}/logs/Client.txt"
CLIENT_LOG_LINES_BEFORE=0; [[ -f "${CLIENT_LOG_FILE}" ]] && CLIENT_LOG_LINES_BEFORE="$(wc -l < "${CLIENT_LOG_FILE}")"
LIVE_STARTED=1
(
    cd "${LOCALEXILE_DIR}"
    Game_MODS_FOLDER="${STAGE_DIR}/server-mods" Game_CLIENT_RUNNER="${RUNNER_SCRIPT}" \
        pwsh -NoProfile -File "${LIVE_PS1}" -NoBuild -NoExtract
) 2>&1 | tee "${RUN_LOG_DIR}/live-ps1.log"

CLIENT_PID=""
for _ in $(seq 1 15); do
    if [[ -f "${LOCALEXILE_DIR}/data/clients/default.json" ]]; then
        CLIENT_PID="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["pid"])' "${LOCALEXILE_DIR}/data/clients/default.json" 2>/dev/null || true)"
    fi
    [[ -n "${CLIENT_PID}" && -d "/proc/${CLIENT_PID}" ]] && break
    CLIENT_PID="$(pgrep -n -f "${GAME_PATCHED_EXE}" || true)"
    [[ -n "${CLIENT_PID}" ]] && break
    sleep 1
done
[[ -n "${CLIENT_PID}" ]] || { echo "ERROR: client process not found" >&2; exit 1; }

READY=0
for sec in $(seq 1 60); do
    kill -0 "${CLIENT_PID}" 2>/dev/null || { echo "ERROR: client exited during boot at t=${sec}s" >&2; exit 1; }
    if grep -q "First frame hook hit on game thread" "${SHIM_LOG_LINUX}" 2>/dev/null && grep -q "NativeEntryPoint.Initialize" "${SHIM_LOG_LINUX}" 2>/dev/null; then
        READY=1; echo "    [t=${sec}s] CoreCLR + frame hook live"; sleep 5; break
    fi
    sleep 1
done
[[ "${READY}" -eq 1 ]] || { echo "ERROR: client did not become ready" >&2; exit 1; }
focus_poe_window >/dev/null || true
capture_screenshot "01-login-screen" || true

echo "==> [6/6] Logging in and entering world..."
GATEWAY_LOG="${LOCALEXILE_DIR}/logs/live-gateway.log"
AUTH_LOG="${LOCALEXILE_DIR}/logs/live-auth.log"
focus_poe_window >/dev/null || true
DISPLAY=":${DISPLAY_NUM}" xdotool key --delay 50 Return || true
sleep 2
for sec in $(seq 1 20); do
    kill -0 "${CLIENT_PID}" 2>/dev/null || { echo "ERROR: client exited during login" >&2; exit 1; }
    if grep -qiE "login|character list|0x0015|authenticated|session" "${AUTH_LOG}" 2>/dev/null; then sleep 3; break; fi
    if (( sec == 4 )); then DISPLAY=":${DISPLAY_NUM}" xdotool mousemove 640 535 click 1 || true; fi
    sleep 1
done
capture_screenshot "02-character-select" || true
focus_poe_window >/dev/null || true
DISPLAY=":${DISPLAY_NUM}" xdotool key --delay 50 Return || true
sleep 2
for sec in $(seq 1 90); do
    kill -0 "${CLIENT_PID}" 2>/dev/null || { echo "ERROR: client exited entering world" >&2; exit 1; }
    if grep -qiE "You have joined global chat|Area generated at Seed|You have entered" "${GATEWAY_LOG}" 2>/dev/null \
       || tail -n +"$((CLIENT_LOG_LINES_BEFORE + 1))" "${CLIENT_LOG_FILE}" 2>/dev/null | grep -qiE "You have joined global chat|Area generated at Seed|You have entered"; then
        echo "    [world t=${sec}s] entered town"; sleep 4; break
    fi
    if (( sec == 4 )) && ! grep -qiE "CONNECT" "${GATEWAY_LOG}" 2>/dev/null; then
        DISPLAY=":${DISPLAY_NUM}" xdotool mousemove 1190 623 click 1 || true
    fi
    sleep 1
done
# Wait for UiShowcase to auto-open.
for _ in $(seq 1 30); do
    grep -q "UiShowcase window opened." "${SHIM_LOG_LINUX}" 2>/dev/null && break
    sleep 1
done
sleep "${SOAK_SECONDS}"
capture_screenshot "03-ui-showcase" || true

echo "==> Verifying log markers..."
SHIM_OUT="${SHIM_LOG_LINUX}"
grep -q "UiShowcase loaded." "${SHIM_OUT}" || echo "WARNING: missing 'UiShowcase loaded.' log marker" >&2
grep -q "UiShowcase window opened." "${SHIM_OUT}" || echo "WARNING: missing 'UiShowcase window opened.' log marker" >&2
if grep -E "\[(ERROR|WARN)\]" "${SHIM_OUT}" | grep -iE "ui-showcase|UiShowcase|UISettings|sprite|font" >"${RUN_LOG_DIR}/showcase-warnings.log"; then
    echo "WARNING: showcase-related warnings/errors found:" >&2; cat "${RUN_LOG_DIR}/showcase-warnings.log" >&2
else
    echo "    No showcase-related WARN/ERROR log lines."
fi
[[ -s "${SCREENSHOT_DIR}/03-ui-showcase.png" ]] || { echo "ERROR: missing showcase screenshot" >&2; exit 1; }
echo "==> UiShowcase live run completed. Screenshot: ${SCREENSHOT_DIR}/03-ui-showcase.png"
