# UI Quad Counter

Counts calls to the client's 2D textured-quad draw function (RVA `0x18504B0` in 3.29.3d). Press Alt+Q to show a toast with the number of quads drawn in the last frame and the peak since the mod loaded. The same line is written to the mod log.

## APIs shown

- `IRawMemory.FindPattern(pattern, maxResults: 2)`: checks that the prologue pattern matches exactly once before relying on it. If it matches zero or several times, the mod logs a warning and stays inactive instead of failing.
- `IRawMemory.DeclareSymbolByPattern(name, pattern)`: names the function by its prologue bytes instead of a fixed RVA, so the lookup survives the function moving within a build family as long as its code stays the same. `supportedBuilds` still pins 3.29.3d: a new build has to be tested and added there. `DeclareSymbolByPattern` throws by itself if the pattern is not unique; the `FindPattern` check is what turns that into staying off.
- `IRawMemory.InstallHookChain(symbolName, HookPhase.Pre, callback)` on the declared symbol. The callback only increments a counter; `Game.Frame` takes the count each frame and tracks the peak.

## Hotkey

Alt+Q by default (keybind id `uiquadcounter.show`). It can be rebound in Options > Input.

## Build

```
dotnet build examples/RawAccess.UiQuadCounter/Client/RawAccess.UiQuadCounter.Client.csproj -c Release
```

The output is `examples/RawAccess.UiQuadCounter/Client/bin/Release/net10.0/uiquadcounter.Client.dll`. To install, copy it with this folder's `mod.json` into `<client>/Mods/uiquadcounter/`.

The manifest asks for SDK `>=1.6.0 <2.0.0`, the first release with these raw-access APIs. It has no `payloadDir` or `serverHalf` because the mod is client-only: no loose files and no server half.

## Limitations

- The pattern was taken from client 3.29.3d and is only tested there. The manifest lists 3.29.3d as the only supported build.
- Pattern and byte checks read the function's original code, so they still match when another mod has already hooked it (with a shim that exports `nm_read_original_code`; older shims read the live, patched bytes). The hook chain is shared, so other mods' hooks on this function keep running.
- It counts calls to this one draw function. 2D drawing that goes through other paths is not counted.
