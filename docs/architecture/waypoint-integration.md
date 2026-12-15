# Waypoint Integration & Dual-Side Mod Packaging

`src/LocalExile.Client.Waypoint/` provides the manifest schema, validator, `.ui` linter, stored-block bundle packer, installer, and extender lifecycle manager designed to integrate directly into **Waypoint** and align with **LocalExile-Mods**.

---

## 1. Alignment with LocalExile-Mods & Waypoint

Existing `LocalExile-Mods` / Waypoint conventions are preserved 100%:

- **`mod.json` base fields:** `id` (`^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$`, canonical lowercase `^[a-z0-9][a-z0-9_.-]{0,127}$` for catalog entries), `name`, `description`, `author`, `version` (`X.Y.Z`), `compatibleClientVersions` (e.g., `["0.5.2-beta"]`), `kind` (`"feature" | "league" | "script"`), `depends` (mod or module IDs such as `"Game"`), optional `assembly` (default `<id>.dll`), optional `enabled` (default `true`).
- **`mods.json` (v1) catalog index:** Modeled by `WaypointCatalogIndex` and `WaypointCatalogModEntry` (`FromManifest`), optionally including a `WaypointCatalogClientSummary` (`required`, `sdkVersionRange`, `rawAccess`, `replacesCount`, `hasClientAssembly`).
- **Safety limits (`DualModManifest`):** `MaxManifestBytes = 128 KB`, `MaxPackageBytes = 64 MB`, `MaxPackageFiles = 2000`, no symlinks/reparse points, zip-slip rejection.
- **No stock archive mutation:** Waypoint **never** writes to `Client/Game.exe`, `Client/Content.ggpk`, or `Client/Bundles2/`.
- **Backward compatibility:** A `mod.json` without a `nativeClient` block behaves identically to a standard server-only LocalExile mod.

---

## 2. Dual-Side `mod.json` Manifest (`nativeClient` Block)

Actual example from `examples/DualMod.HarvestGarden/mod.json`:

```json
{
  "id": "harvest-garden",
  "name": "Harvest Garden",
  "description": "Functional 3.11-inspired Sacred Grove seed stockpile, custom GrowthGauge UI, GEAL plot ripening, and server-authoritative lifeforce.",
  "author": "LocalExile Community",
  "version": "1.0.0",
  "compatibleClientVersions": ["0.5.2-beta"],
  "kind": "feature",
  "depends": ["Game"],
  "assembly": "harvest-garden.dll",
  "enabled": true,
  "nativeClient": {
    "required": false,
    "sdkVersionRange": ">=0.1.0-poc <2.0.0",
    "supportedBuilds": ["3.29.3d", "3.29.3c"],
    "assembly": "harvest-garden.Client.dll",
    "payloadDir": "client",
    "overlays": [
      "Metadata/UI/Mods/Garden/Stockpile.ui",
      "Metadata/MiscellaneousObjects/Mods/Garden/Plot.ot"
    ],
    "replaces": [],
    "rawAccess": false,
    "customOpcodes": [
      { "id": 1001, "name": "GardenPlantSeed", "direction": "ClientToServer" },
      { "id": 1002, "name": "GardenHarvestPlot", "direction": "ClientToServer" },
      { "id": 1003, "name": "GardenSyncState", "direction": "ServerToClient" },
      { "id": 1004, "name": "GardenOpenWindow", "direction": "ServerToClient" }
    ],
    "gealBuiltins": ["GardenRipen"],
    "customControls": ["GrowthGauge"],
    "contentRegistries": [
      { "table": "BaseItemTypes", "entryId": "Metadata/Items/Mods/Garden/WildSeed", "mode": "append" },
      { "table": "MiscObjects", "entryId": "Metadata/MiscellaneousObjects/Mods/Garden/Plot", "mode": "append" }
    ],
    "serverHalf": {
      "id": "harvest-garden",
      "minVersion": "1.0.0",
      "supportsGracefulFallback": true,
      "channelName": "harvest-garden"
    }
  }
}
```

### `NativeClientManifest` Field Reference

| Field | C# Type | Default / Notes |
|---|---|---|
| `required` | `bool` | `false` — allows graceful fallback (e.g., chat commands) when client mod is absent. |
| `sdkVersionRange` | `string` | `">=0.1.0-poc <2.0.0"` — parsed by `SemVerRange`. |
| `supportedBuilds` | `IReadOnlyList<string>` | `["3.29.3d", "3.29.3c"]` — restricted to 3.29.3c / 3.29.3d. |
| `assembly` / `assemblySha256` | `string?` | Single `.dll` filename (no path separators) and optional 64-hex SHA-256. |
| `payloadDir` | `string` | `"client"` — relative folder containing loose overlays. |
| `bundleFile` / `bundleSha256` | `string?` | Optional prebuilt `.bundle.bin` filename and SHA-256. |
| `overlays` | `IReadOnlyList<string>` | Declared namespaced paths (`Mods/<id>/` or hyphen suffix, e.g., `Mods/Garden/`). |
| `datPatches` | `IReadOnlyList<string>` | Relative paths under `payloadDir` to declarative `.datpatch.json` files (`DAT001`–`DAT032`, `NC022`–`NC023`, `PAY007`, cross-mod `CNF007`–`CNF010`). Merged atomically into `Client/Mods/.merged-cache/` + `content-row-map.json` on install/uninstall, with `DeploymentLedger.MergedCacheDigest` persisted. |
| `spritePatches` / `textPatches` | `IReadOnlyList<string>` | Optional `1.6.0` declarative multi-mod sprite-sheet merges (`.merged-cache/art/uiimages1.txt`, `CNF011`) and structural `.ui`/`.ot`/`.ao` text patches (`TXT003` traversal guards, balance checks). |
| `uiFonts` | `IReadOnlyList<UiFontDeclaration>` | Custom UI font files (`Art/2DArt/Fonts/Mods/<id>/...ttf`) and named `Fonts.<id>` references merged into `.merged-cache/Metadata/UI/UISettings.xml` (UTF-16LE BOM CRLF), with `FNT001`–`FNT005` validation and cross-mod `CNF012` duplicate detection. |
| `replaces` | `IReadOnlyList<string>` | Stock game paths explicitly overridden by this mod. Any payload file outside `Mods/<namespace>/` (other than declared `datPatches`) **must** appear here (`PAY003`). |
| `rawAccess` / `rawAccessJustification` | `bool` / `string?` | If `rawAccess` is `true`, `rawAccessJustification` is mandatory (`NC008`) and surfaced as a warning (`NC009`) + audit disclosure. |
| `customOpcodes` | `IReadOnlyList<CustomOpcodeDeclaration>` | `{ id: ushort, name: string, direction: OpcodeDirection }` (`ClientToServer`, `ServerToClient`, `Bidirectional`). ID `0` is rejected (`NC012`); cross-mod duplicates trigger `CNF003`. |
| `gealBuiltins` | `IReadOnlyList<string>` | Custom GEAL built-in names (`CNF004` on cross-mod collision). |
| `customControls` | `IReadOnlyList<string>` | Custom `.ui` control type names (`CNF005` on cross-mod collision; whitelisted during `.ui` linting). |
| `contentRegistries` | `IReadOnlyList<ContentRegistryDeclaration>` | `{ table, entryId, mode = "append" }`. Accepts **37 appendable tables**. [Offline node tables](../guides/content-and-assets.md#node-tables) fail with `NC028` (`DAT033` in a DAT patch); closed tables (`ItemClasses` and `Stats` — fixed `23,362` / `0x5b42` rows) fail with `NC016`; non-`"append"` fails with `NC019`. |
| `serverHalf` | `ServerHalfMetadata?` | `{ id, minVersion, supportsGracefulFallback, channelName }`. |
| `integrity` | `PackageIntegrity?` | `{ packageSha256, files: Dictionary<string, string> }` verified on package validation (`INT001`–`INT005`). |

---

## 3. `LocalExile.Client.Waypoint` API

| Type | Key Members | Responsibility |
|---|---|---|
| `DualModManifest` | `Parse`, `LoadFromFile`, `ToJson`, `IsValidId`, `IsCanonicalCatalogId`, `IsValidSha256`, `IsSafeAssemblyFileName` | Strongly typed `mod.json` + `NativeClientManifest` model. |
| `SemVer` / `SemVerRange` | `TryParse`, `IsSatisfiedBy` | Semantic version parsing and range matching (`>=`, `<`, `^`, `~`, etc.). |
| `UiLayoutLinter` | `KnownControlTypes` (47 verified 3.29.3d controls, qualified & short names), `KnownProperties` (exact case-sensitive `Ordinal` 79-keyword 3.29.3d scanner table, `PR #18`), `Lint(...)`, `LintBytes(...)` | Static `.ui` linter emitting `ValidationDiagnostic` (`UI001`–`UI025`, `ENC002`–`ENC003`). |
| `DualModPackageValidator` | `ValidateManifest`, `ValidatePackageDirectory`, `DetectConflicts`, `AppendableRegistryTables`, `ClosedRegistryTables`, `PackageValidationOptions`, `IsModNamespacedPath`, `ComputeFileSha256` | Full manifest, package, integrity, namespace, `.ui`, `.datpatch.json`, `spritePatches`/`textPatches`/`uiFonts`, and cross-mod conflict validation (`MAN*`, `NC*`, `PKG*`, `INT*`, `PAY*`, `DAT*`, `TXT*`, `FNT001`–`FNT005`, `CNF001`–`CNF012`). |
| `ModBundlePacker` | `Pack`, `Verify`, `ReadEntry`, `Unpack`, `LoadManifest`, `EncodeClientText`, `IsClientTextExtension`, `BundleCompressionMode` (`Stored`/`Deflate`/`Brotli`) | Deterministic `NMB1` `.bundle.bin` writer/verifier/reader supporting `Stored`, `Deflate`, and `Brotli` compression. |
| `WaypointModInstaller` | `AuditPackage`, `Install`, `InstallFromZip`, `Uninstall`, `MergeUserSettingsOnUpgrade`, static `ReadLedger`, static `ReadModStateChoices` | Atomic staging install/upgrade/uninstall across `Mods/Binaries/<id>/` and `Client/Mods/<id>/`, non-destructively preserving user `settings.json`/`settings.user.json` on upgrade (writing `settings.defaults.json`) and updating `mod-state.txt` + `.nativemods-ledger.json`. `InstallOptions.AllowRawAccess` defaults to `false` (explicit opt-in). |
| `InstallAuditReport` | `Succeeded`, `IsUpgrade`, `RawAccessRequested`, `ReplacedStockPaths`, `Conflicts`, `Validation`, `DeployedFiles`, `ToHumanReadableSummary()` | Pre- and post-install security & conflict summary for Waypoint UI. |
| `WaypointExtenderManager` | `GetStatusAsync`, `InstallAsync`, `RemoveAsync`, static `ReadState` over `IPePatcherBridge` | Manages `Client/LocalExile.ClientHost.dll`, `Client/nativemods-host/`, optional `Client/version.dll`, `Client/Mods/.extender-state.json`, and PE patching (`ExtenderInstallMode.ImportTable` or `ExtenderInstallMode.ProxyVersionDll`). |
| `ClientPatcherBridge` | Concrete `IPePatcherBridge` implementation (`CheckAsync`, `PatchAsync`, `UnpatchAsync`, `VerifyAsync`) | Adapts `LocalExile.Client.Patcher.ClientPatcher` directly for `WaypointExtenderManager`. |

### `.ui` Linter Rules (`UiLayoutLinter`)

Prevents known 3.29.3d crashes and infinite layout loops discovered in [`07-spike-results.md`](../archive/initial-design/07-spike-results.md):

| Code | Rule |
|---|---|
| `UI002` | Rejects files starting directly with `<DEFINITIONS>` without leading whitespace, comment, or blank line. |
| `UI006` | Rejects unknown control types (accepts the 47 verified 3.29.3d controls plus `nativeClient.customControls`). |
| `UI007` | Rejects unbalanced `begin` / `end` blocks. |
| `UI008` | **Rejects `Picture` with `margin` directly inside a `StackLayout`** (known 100% CPU hang; use a spacer `Frame`). |
| `UI010` / `UI013` | Rejects invalid property assignments and unknown properties on stock controls using the exact case-sensitive (`Ordinal`) 79-keyword 3.29.3d scanner table (`sub_14187F110`, `PR #18`; rejects invalid `checked`/`max_length`/`multiline`/`tooltip`/`border_colour`). |
| `UI016` | **Rejects duplicate sibling control IDs** (throws uncaught MSVC `0xE06D7363` parser exception and closes the client). |
| `UI017` | Warns if a `mods/` image path referenced by `source`/`image` is missing from the mod payload. |
| `UI018` / `UI020`–`UI025` / `ENC002`–`ENC003` | Rejects quoted control IDs (`id = "foo";`), invalid `$const` references/definitions, invalid `rgba(...)` color calls (use `argb(a, r, g, b)`), and wrong UTF-16LE BOM/CRLF byte encodings (`LintBytes`); `UI025` warns on unknown custom `Fonts.*` references when `knownFontIds` is supplied. |

---

## 4. Security & Trust Model

| Component | Installed By | Trust Level & Safeguards |
|---|---|---|
| **Script Extender (`LocalExile.ClientHost.dll`)** | Player (opt-in via Waypoint) | First-party LocalExile code; build-verified against 3.29.3c/d SHA-256. |
| **Client Mod Assembly (`<id>.Client.dll`)** | Player (explicit click in Waypoint) | Native trust (same as a server mod). **Servers NEVER push executable code to clients.** Verified by SHA-256 (missing files with declared `assemblySha256`/`bundleSha256` fail with `INT001`/`INT002`); `rawAccess` requires `rawAccessJustification` (`NC008`) and is blocked by default (`InstallOptions.AllowRawAccess = false`) until explicitly approved by the player. |
| **Data Payloads & GEAL Scripts** | Player / Server-verified hash | Data-only (`.ui`, `.ot`, art, append-only rows). Linted before load; GEAL is capability-closed (no file/memory/network opcodes). |
| **Server-Driven UI Commands** | None required beyond extender | Closed, versioned operation set (`ServerUiCommand`); no arbitrary code execution. |

---

## 5. Bundle Format & Installation Layout

### Packed Release Bundle (`ModBundlePacker`)

- **Binary container (`<modId>-<shortHash12>.bundle.bin`):**
  - 16-byte header: `Magic` (`"NMB1"`), `FormatVersion` (`int32 = 1`), `EntryCount` (`int32`), `StoredBlockSize` (`int32 = 0x40000`).
  - Per-file payload split into `0x40000`-byte (256 KiB) chunks, each written as `[u32 chunkRawLen][0xCC 0x06][raw bytes...]` — compatible with Path of Exile's `OodleLZ_Decompress` (`0x142c9d520`) stored-block marker without requiring an Oodle compressor.
  - Client text extensions are encoded according to the verified **12 BOM+CRLF vs. 3 + 1 No-BOM** contract: `.ui`, `.ot`, `.otc`, `.it`, `.itc`, `.ao`, `.aoc`, `.act`, `.epk`, `.ddt`, `.pet`, `.trl` use **UTF-16LE with BOM (`FF FE`) + CRLF** (`ModBundlePacker.EncodeClientText`); `.sm`, `.mat`, `.amd`, and `art/uiimages1.txt` (case-insensitive) use **UTF-16LE without BOM + CRLF** (`ModBundlePacker.EncodeClientTextNoBom`; stray BOMs in loose `.sm`/`.mat`/`.amd` fail validation with `ENC001`).
- **Companion `manifest.json` (`ModBundleManifest`):** Records `formatVersion`, `modId`, `modVersion`, `bundleFile`, `bundleSha256`, `blockSize`, and `files[]` (`virtualPath`, `offset`, `uncompressedSize`, `storedSize`, `blockCount`, `sha256`, `encoding`).

---

## 6. Native Waypoint Opt-In Integration (`LocalExile-Repos/Waypoint`)

Waypoint (`feat/nativemods-integration`, commits `9f2668c` & `1a346cb`, WPF `src/Waypoint` + Avalonia `src/Waypoint.Linux` with EN/RU/ZH-CN translations) ships native, **opt-in (off by default)** NativeMods integration with zero external repository path dependencies:

- **Default Install Mode Policy:**
  - **`ExtenderInstallMode.ProxyVersionDll`** is the **default** on release installs and Linux/Proton (`NativeModsPreference(Enabled: false, Mode: "ProxyVersionDll")`), keeping `Game.patched.exe` untouched (preserving LocalExile release size checks) and non-destructively appending/stripping `WINEDLLOVERRIDES=version=n,b` on Linux/Proton.
  - **`ExtenderInstallMode.ImportTable`** (reversible `.nmimp` + `NMUNPAT1`) is supported on source checkouts (`live.ps1`), with running-game and linked-client guards and byte-exact uninstall restoring `Game.patched.exe`.
- **Self-Contained Extender Acquisition:** Downloads verified GitHub releases from `LocalExile/LocalExile-ClientExtender` (SHA-256 checked) or imports a local `.zip` / `dist/win-x64/` folder into `Client/LocalExile.ClientHost.dll`, optional `Client/version.dll`, and `Client/nativemods-host/` (private self-contained `win-x64` `.NET 10` runtime + `addresses/`).
- **Launcher Environment Injection:** Sets `NATIVEMODS_HOST_DIR`, `NATIVEMODS_ADDRESSES_DIR`, `NATIVEMODS_MODS_DIR`, and `NATIVEMODS_LOG_PATH` (LECE also accepts `LECE_*` aliases for all environment variables; automatically translated to `Z:\...` Wine paths on Linux/Proton) across both source `live.ps1` and release `LocalExile.exe` launches.
- **Dual-Side Mod & `.merged-cache/` Lifecycle:** Installs server halves into `Mods/Binaries/<id>/` and client halves into `Client/Mods/<id>/` (keeping `Client/` completely self-contained and portable for multiplayer), archives uninstalled mods to `Mods/.replaced/`, surfaces `RawAccess` / `replaces` / conflict confirmation gates before deployment, and deterministically rebuilds `Client/Mods/.merged-cache/` (`Data/*.datc64` + `content-row-map.json`) on every install, toggle, or uninstall.

### On-Disk Installation Layout

```text
<LocalExileRoot>/
├─ Client/                             # Self-contained patched client (portable for multiplayer!)
│  ├─ Game.exe                         # NEVER modified
│  ├─ Game.patched.exe                 # Optional +1 import for LocalExile.ClientHost.dll
│  ├─ LocalExile.ClientHost.dll        # Native shim (deployed by WaypointExtenderManager)
│  ├─ version.dll                      # Only present in ExtenderInstallMode.ProxyVersionDll
│  ├─ nativemods-host/                 # Private self-contained win-x64 .NET 10 runtime + Host
│  │  └─ addresses/                    # Optional copied Address Library JSONs
│  └─ Mods/                            # Client mods mounted directly beside the client
│     ├─ .extender-state.json          # ExtenderStateRecord (WaypointExtenderManager)
│     ├─ .nativemods-ledger.json       # DeploymentLedger (WaypointModInstaller)
│     ├─ .merged-cache/                # Deterministic merged .datc64 + content-row-map.json (t=0 mount)
│     ├─ keybinds.json                 # Player-remapped client keybinds
│     └─ <id>/
│        ├─ mod.json
│        ├─ <id>.Client.dll            # Client half (shadow-copied into collectible ALC)
│        ├─ <id>-<hash12>.bundle.bin   # Packed NMB1 stored-block bundle (PackClientBundle)
│        ├─ manifest.json              # ModBundleManifest
│        └─ files/                     # Loose dev overlays (UTF-16LE BOM CRLF for text)
│           └─ metadata/ui/mods/<id>/...
└─ Mods/
   └─ Binaries/
      ├─ mod-state.txt                 # Existing Waypoint enable state (`<id> on|off`)
      └─ <id>/
         ├─ mod.json
         ├─ settings.json              # Preserved across upgrades
         └─ <id>.dll                   # Server half
```
