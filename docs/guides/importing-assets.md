# Importing Assets

[← Documentation Home](../README.md)

## Replace the sand on Beach

This example uses loose textures with LECE 1.6.11 or later and game client 3.29.3d. The sand and shoreline turn blue while
the water, rocks and plants keep their usual colours. Because the overlay replaces four shared terrain textures by virtual path,
any other area that requests those same paths also changes. The original bundles stay in place.

Start with four of your own 1024 × 1024 sand images, one for each `.dds` filename below.
Tint them blue and save them as PNG. Use the `convert-dds` command
in [Content, Assets & Packaging](content-and-assets.md) with your input and output paths
and `--format bc7` instead of `--format rgba8` for each image. Run the Bash example
from the LECE source checkout with the .NET 10 SDK installed. Use single-quoted absolute paths without apostrophes
and a new, empty output folder so you don't overwrite existing files.
This example was checked in game with 1024 × 1024 images and `--format bc7` only.
Keep the `.dds` and `.dds.header` from the same conversion together, even where the
original filename includes `bc1` or `dxt5`. Keep those suffixes: they are part of the path
the client requests.

Close the game. Check for the eight paths below in the `files/` and `client/`
trees of your other mods, the folder named by `payloadDir` (or `files/` when omitted or missing)
in each enabled mod's `mod.json` under both the native and managed mods roots (managed `mod.json`
discovery also scans dot-prefixed folders),
**both** `.merged-cache/` under the active native and managed mods roots **and**
the directory configured by `LECE_MERGED_CACHE_DIR` / `NATIVEMODS_MERGED_CACHE_DIR` when set, and every
entry in the effective semicolon-separated `LECE_OVERLAY_DIR` /
`NATIVEMODS_OVERLAY_DIR` list. (When no `LECE_MODS_DIR` / `NATIVEMODS_MODS_DIR` override is set,
the managed host resolves `Mods`, `Mods/Client`, `../Mods`, `../Mods/Client`, and `../../Mods/Client` relative to the
folder containing `LocalExile.Client.Host.dll`—`LECE_HOST_DIR` / `NATIVEMODS_HOST_DIR`, the folder of
`LocalExile.ClientHost.dll`, `nativemods-host/`, or `host/`. In all cases when booted via the native shim,
its priority-500 merged-cache mount uses `LECE_MERGED_CACHE_DIR` / `NATIVEMODS_MERGED_CACHE_DIR` when set, otherwise
`.merged-cache/` under the active managed mods root, and logs the chosen
directory in `Client mod auto-load complete: ... loaded from '<dir>'.` or, if absent,
`Mods directory '<dir>' not found; skipping client mod auto-load.` in the managed log:
`LECE_MANAGED_LOG_PATH` / `NATIVEMODS_MANAGED_LOG_PATH`, else `LECE_LOG_PATH` / `NATIVEMODS_LOG_PATH`,
else `nativemods-shim.log` in the folder containing `LocalExile.Client.Host.dll`.) Match paths regardless of case or slash direction.
Loaded mods can also serve these paths from code (`IFileOverlayService`), and those
win over loose files, so test without such mods.
If you find a conflict, use a
separate local test setup. A manifest's `enabled` flag doesn't unmount loose
files, and even a single overridden header can leave a mismatched pair.

Choose the active mods directory **before creating any folders**. Launchers (such as Waypoint or
`scripts/dev/live.ps1`) may set `LECE_MODS_DIR` or `NATIVEMODS_MODS_DIR` for the game process even
when neither variable is set in your shell; you can confirm the root used by the most recent launch in
`nativemods-shim.log` (in the folder containing `LocalExile.ClientHost.dll`, unless `LECE_LOG_PATH`
or `NATIVEMODS_LOG_PATH` redirects it; the log appends across launches) from its
`[OVERLAY] Registered startup mod overlay dir '<root>\<mod>\files'` (or `\client`) line—or,
only when neither `LECE_MERGED_CACHE_DIR` nor `NATIVEMODS_MERGED_CACHE_DIR` is set, from its
`[OVERLAY] Registered startup .merged-cache dir '<root>\.merged-cache'` line.
Otherwise use the existing `LECE_MODS_DIR` if nonempty, or `NATIVEMODS_MODS_DIR` if
nonempty. A nonempty override must name an existing directory using the
client's path syntax. Without an override,
the default is `Mods/` beside `LocalExile.ClientHost.dll`. With a local
`Mods/Client/`, the native loader uses it only if `Mods/` contains neither a
`.merged-cache/` directory nor a non-dot child directory with `mod.json`.
If local `Mods/` is absent, the loader falls back to `../Mods/Client/` if it
exists. Keep your launch environment as-is for this example. If the root is
unclear or an override is blank whitespace, stale or longer than 2047 characters, use a clean test setup.

Choose an unused mod folder name. If `BlueBeach` already exists (even with different
capitalisation), substitute another unused name throughout. Avoid `Client` and names
starting with a dot.
Build this tree as real directories (not symlinks or junctions, which the native shim skips)
**outside the active mods directory**, on the same filesystem:

```text
BlueBeach/files/Art/Textures/Environment/beach/
```

Put these eight client 3.29.3d beach terrain texture files (listed under `Art/Textures/Environment/beach/` in the game archive) directly in `beach/`:

```text
dunewang_colour.dds
dunewang_colour.dds.header
dunewang_colour_bc1.dds
dunewang_colour_bc1.dds.header
dunewang_colour_dxt5.dds
dunewang_colour_dxt5.dds.header
shorelinewang_colour_dxt5.dds
shorelinewang_colour_dxt5.dds.header
```

The path below `files/` mirrors the game's asset path. This loose overlay needs no
`mod.json` or server change.

Confirm all four complete DDS/header pairs are present, then move the finished
mod folder into the active mods directory with the game closed.

1. Use your normal LocalExile launcher with LECE enabled (`scripts/dev/live.ps1`
   for the LocalExile source setup). Open `nativemods-shim.log` in the folder containing
   `LocalExile.ClientHost.dll` (or the path set by `LECE_LOG_PATH` / `NATIVEMODS_LOG_PATH`).
   Check this launch's log entries for
   `[OVERLAY] Registered startup mod overlay dir '<mods>\BlueBeach\files'`. That line only
   shows the folder was found. Because the log appends across launches, compare this launch's
   `[OVERLAY] Pre-indexed N startup disk overlay entries (including shadowed paths)` count against the previous launch's
   `Pre-indexed` line in the same log (or a baseline launch without the mod): it should increase by 8.
   Visit the Beach map and check both the dry sand and the
   strip along the water. On an isolated local test server with `gm-commands`
   and a disposable character, `/goto MapWorldsBeach 12345` is a shortcut.
2. Visit an unrelated control area such as Act 9 Highgate (`/goto 2_9_town` on that local test server).
   Highgate uses a different ground texture set and should look normal, confirming the overlay did not
   affect unrelated textures or headers.
3. Close the game and move only the mod folder you created out of the active mods directory.
   Restart and revisit Beach to check that
   the original sand and shoreline are back.
