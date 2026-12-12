# Importing Assets

## Replace the sand on Beach

This example uses loose textures with LECE 1.6.11. The sand and shoreline turn blue while
the water, rocks and plants keep their usual colours. The original bundles stay in place.

Start with four replacement textures. For each one, keep the `.dds` and `.dds.header`
from the same conversion together. See [Content, Assets & Packaging](content-and-assets.md)
for the `convert-dds` command. The example uses BC7 for all four pairs, even where the
original filename includes `bc1` or `dxt5`. Keep those suffixes: they are part of the path
the client requests.

With the game closed, create this directory under your client folder:

```text
Mods/BlueBeach/files/Art/Textures/Environment/beach/
```

Put these eight files directly in it:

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

1. Launch the client with LECE, log in and enter `/goto MapWorldsBeach 12345` in chat.
   Check both the dry sand and the strip along the water.
2. Enter `/goto 2_9_town`. The town should look normal.
3. To remove the overlay, close the game and move `BlueBeach` out of `Mods/`.
