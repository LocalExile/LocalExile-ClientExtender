# Importing Assets

[← Documentation Home](../README.md)

## Replace the sand on Beach

This example uses loose textures with LECE 1.6.11 or later and game client 3.29.3d. The sand and shoreline turn blue while
the water, rocks and plants keep their usual colours. The original bundles stay in place.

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
trees of your other mods,
the merged cache (`.merged-cache/` under the native mods root, or the directory
configured by `LECE_MERGED_CACHE_DIR` / `NATIVEMODS_MERGED_CACHE_DIR`), and every
entry in the effective semicolon-separated `LECE_OVERLAY_DIR` /
`NATIVEMODS_OVERLAY_DIR` list. Match paths regardless of case or slash direction.
Loaded mods can also serve these paths from code (`IFileOverlayService`), and those
win over loose files, so test without such mods.
If you find a conflict, use a
separate local test setup. A manifest's `enabled` flag doesn't unmount loose
files, and even a single overridden header can leave a mismatched pair.

Choose the active mods directory **before creating any folders**. Use
the existing `LECE_MODS_DIR` if nonempty, otherwise `NATIVEMODS_MODS_DIR` if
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
Build this tree **outside the active mods directory**, on the same filesystem:

```text
BlueBeach/files/Art/Textures/Environment/beach/
```

Put these eight files directly in `beach/`:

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
   for the LocalExile source setup). Check this launch's log entries for
   `[OVERLAY] Registered startup mod overlay dir '<mods>\BlueBeach\files'`. That line only
   shows the folder was found. A later line, `[OVERLAY] Pre-indexed N startup disk overlay file(s)`,
   should count 8 more files than a launch without the mod. The log defaults to
   `nativemods-shim.log` unless `LECE_LOG_PATH` or `NATIVEMODS_LOG_PATH` redirects it.
   Visit the Beach map and check both the dry sand and the
   strip along the water. On an isolated local test server with `gm-commands`
   and a disposable character, `/goto MapWorldsBeach 12345` is a shortcut.
2. Visit Act 9 Highgate (`/goto 2_9_town` on that local test server). The town should look normal.
3. Close the game and move only the mod folder you created out of the active mods directory.
   Restart and revisit Beach to check that
   the original sand and shoreline are back.
