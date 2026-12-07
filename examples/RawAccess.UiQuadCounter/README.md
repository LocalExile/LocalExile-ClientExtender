# UI Quad Counter

Counts calls to the client's 2D textured-quad draw function (RVA `0x18504B0` in 3.29.3d). Press Alt+Q to show a toast with the number of quads drawn in the last frame and the peak since the mod loaded. The same line is written to the mod log.

## APIs shown

- `IRawMemory.FindPattern(pattern, maxResults: 2)`: checks that the prologue pattern matches exactly once before relying on it. If it matches zero or several times, the mod logs a warning and stays inactive instead of failing.
- `IRawMemory.DeclareSymbolByPattern(name, pattern)`: names the function by its prologue bytes instead of a fixed RVA, so it is found again if a later build moves the function without changing its code.
- `IRawMemory.InstallHookChain(symbolName, HookPhase.Pre, callback)` on the declared symbol. The callback only increments a counter; `Game.Frame` takes the count each frame and tracks the peak.

## Hotkey

Alt+Q by default (keybind id `uiquadcounter.show`). It can be rebound in Options > Input.

## Build

```
dotnet build examples/RawAccess.UiQuadCounter/Client/RawAccess.UiQuadCounter.Client.csproj -c Release
```

The output is `examples/RawAccess.UiQuadCounter/Client/bin/Release/net10.0/uiquadcounter.Client.dll`. To install, copy it with this folder's `mod.json` into `<client>/Mods/uiquadcounter/`.

## Limitations

- The pattern was taken from client 3.29.3d and is only tested there. The manifest lists 3.29.3d as the only supported build.
- If another mod has already inline-hooked the same function, its first bytes are now a jump (`FF 25 ...`), so `FindPattern` no longer matches and the counter stays off.
- It counts calls to this one draw function. 2D drawing that goes through other paths is not counted.
