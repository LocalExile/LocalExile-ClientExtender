# Importing Assets

[← Documentation Home](../README.md)

## Replace the sand on Beach

This example uses loose textures with LECE 1.6.11. The sand and shoreline turn blue while
the water, rocks and plants keep their usual colours. The original bundles stay in place.

Start with four of your own 1024 × 1024 sand images, one for each `.dds` filename below.
Tint them blue and save them as PNG. Use the `convert-dds` command
in [Content, Assets & Packaging](content-and-assets.md) with your input and output paths
and `--format bc7` instead of `--format rgba8` for each image. Run the Bash example
from the LECE source checkout with the .NET 10 SDK installed. Use single-quoted absolute paths without apostrophes
and a new, empty output folder so you don't overwrite existing files.
Keep the `.dds` and `.dds.header` from the same conversion together, even where the
original filename includes `bc1` or `dxt5`. Keep those suffixes: they are part of the path
the client requests.

Close the game. Temporarily disable other overlays (including `LECE_OVERLAY_DIR`
or its `NATIVEMODS_OVERLAY_DIR` fallback) that supply any of the eight paths below.
Even one overridden header can leave the client reading a mismatched pair.

Choose the active mods directory **before creating any folders**. Use
`LECE_MODS_DIR` if set, otherwise `NATIVEMODS_MODS_DIR` if set. Without an override,
the default is `Mods/` beside `LocalExile.ClientHost.dll`. With a local
`Mods/Client/`, the native loader uses it only if `Mods/` contains neither a
`.merged-cache/` directory nor a non-dot child directory with `mod.json`.
If local `Mods/` is absent, the loader falls back to `../Mods/Client/` if it
exists. Keep the root your launch already uses; if you need to pin it, set
`LECE_MODS_DIR` to that same absolute path in the launch environment.

Choose an unused mod folder name. If `BlueBeach` already exists (even with different
capitalisation), substitute another unused name without a leading dot throughout.
Create this directory **inside the chosen mods directory**:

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

The `/goto` shortcuts below require the optional `gm-commands`
server mod. Without it, visit the Beach map and Act 9 Highgate through normal gameplay.

1. Use your normal LocalExile launcher with LECE enabled (`scripts/dev/live.ps1`
   for the LocalExile source setup), log in and enter `/goto MapWorldsBeach 12345` in chat.
   Check both the dry sand and the strip along the water.
2. Enter `/goto 2_9_town`. The town should look normal.
3. Close the game and move only the mod folder you created out of the active mods directory.
   Restore the previous directory settings and any disabled overlays before restarting.
