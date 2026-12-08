# LECE Release Procedure

Standard release checklist for **LECE (LocalExile Client Extender)** (`LocalExile/LocalExile-ClientExtender`):

## 1. Release Notes Format (Mandatory)
- **Always lead every GitHub Release with a `## Summary` section at the very top**, written in plain, accessible language (non-technical / player- and modder-friendly) explaining what changed, why it mattered, and what users or mod authors need to do (if anything).
- Follow `## Summary` with the detailed technical sections (`### Added`, `### Fixed`, `### Verification`) for developers and contributors.

## 2. Version Bump Checklist
Update the version consistently across:
- `Directory.Build.props` (`<VersionPrefix>`)
- `src/LocalExile.Client.Sdk/Core.cs` (`SdkVersion.Current`, `SdkVersion.Parsed`)
- `src/LocalExile.Client.Cli/ModScaffolder.cs` (`DefaultSdkPackageVersion`)
- `src/LocalExile.Client.ServerBridge/Lite/ServerBridgeLite.cs` (`BridgeVersion`)
- `CHANGELOG.md` (promote any `## [Unreleased]` items into `## [<ver>] - YYYY-MM-DD`)
- `README.md`, `docs/README.md`, `docs/_Sidebar.md`, `docs/guides/getting-started.md`, `.codexmind/index.md`
- `SdkVersion` assertions in:
  - `tests/LocalExile.Client.Phase0E2E/Tests/Phase0E2EIntegrationTests.cs`
  - `tests/LocalExile.Client.Tests/AdditionalCoverageTests.cs`
  - `tests/LocalExile.Client.Tests/Phase1SdkAndHost030Tests.cs`
  - `tests/LocalExile.Client.Tests/Phase2SdkAndHost040Tests.cs`
  - `tests/LocalExile.Client.Tests/Phase3ContentAndRowMap100Tests.cs`
  - `tests/LocalExile.Client.Tests/Phase4RichUiAndExtend110Tests.cs`
  - `tests/LocalExile.Client.Tests/Phase5AndLeagueGaps120Tests.cs`
  - `tests/LocalExile.Client.Tests/Phase6ProtocolEndpoints130Tests.cs`

## 3. Generators & Automated Verification
- `python3 scripts/generate-address-table.py --check`
- `python3 scripts/generate-api-docs.py && python3 scripts/generate-api-docs.py --check`
- Linux Release C++20 shim build & `./build/native-shim/nativemods_shim_tests` (`-Wall -Wextra -Wpedantic -Werror`)
- Win64 MinGW-w64 cross-compile (`./scripts/build-win64.sh`, auditing zero MinGW runtime DLL imports) & `WINEDEBUG=-all wine build/native-shim-win64/nativemods_shim_tests.exe`
- `dotnet test NativeMods.slnx --configuration Release` (`0` warnings, `0` errors)

## 4. Release Assets (Exact 6-Asset Layout)
1. `LECE-win-x64-v<ver>.zip` — Waypoint-compatible layout:
   - `version.txt` (`<ver>\n`)
   - `version.dll` (from `build/native-shim-win64/version.dll`)
   - `LocalExile.ClientHost.dll` (from `build/native-shim-win64/LocalExile.ClientHost.dll`)
   - `nativemods-host/` (self-contained `dotnet publish -c Release -r win-x64 --self-contained true` of `LocalExile.Client.Host.csproj` + `addresses/{3.29.3d,3.29.3c,3.29.3c-328126}.json` + `notices/` third-party licenses)
2. `LECE-win-x64-v<ver>.zip.sha256` (`sha256sum LECE-win-x64-v<ver>.zip`)
3. `LocalExile.Client.Sdk.<ver>.nupkg` + `.snupkg` (via `./scripts/pack-sdk-nuget.sh`)
4. `LocalExile.Client.ServerBridge.<ver>.nupkg` + `.snupkg` (via `./scripts/pack-sdk-nuget.sh`)

## 5. Git Tag & GitHub Release
- Commit on `main`, create annotated tag `git tag -a <ver> -m "LECE <ver>"`, push `main` and `<ver>`.
- Publish with `gh release create <ver> --title "LECE <ver> (LocalExile Client Extender)" --latest` uploading all 6 assets and leading with `## Summary`.
